using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sundried
{
  public unsafe class InventoryHighlightService : IDisposable
  {
    [StructLayout(LayoutKind.Explicit, Size = 849)]
    private struct InventoryGridAddon
    {
      [FieldOffset(848)] public byte CurrentTab;
    }

    [StructLayout(LayoutKind.Explicit, Size = 825)]
    private struct InventoryLargeAddon
    {
      [FieldOffset(824)] public byte CurrentTab;
    }

    private readonly ConfigurationMKI configuration;
    private bool isDisposed;
    private bool itemOrderHooksInitialized;
    private readonly object sortOrderLock = new();
    private List<(int slotIndex, int containerIndex)>? playerInventorySort;
    private DateTime lastSortSnapshotAttemptUtc = DateTime.MinValue;

    private Hook<UserFileManager.UserFileEvent.Delegates.ReadFile>? itemOrderReadHook;
    private Hook<UserFileManager.UserFileEvent.Delegates.WriteFile>? itemOrderWriteHook;

    private const byte OdrXor8 = 0x73;
    private const ushort OdrXor16 = 0x7373;
    private const uint OdrXor32 = 0x73737373;
    private const float HighlightPulseCyclesPerSecond = 0.35f;
    private const float HighlightPulseMinFactor = 0.35f;
    private const float HighlightPulseMaxFactor = 1.0f;
    private const float HighlightPulseBaseAlpha = 1.0f;

    public InventoryHighlightService(ConfigurationMKI configuration)
    {
      this.configuration = configuration;
      InitializeItemOrderHooks();
    }

    public void Dispose()
    {
      isDisposed = true;
      itemOrderReadHook?.Dispose();
      itemOrderWriteHook?.Dispose();
      itemOrderReadHook = null;
      itemOrderWriteHook = null;
    }

    public void DrawInventoryHighlights()
    {
      try
      {
        if (isDisposed)
        {
          return;
        }

        if (!itemOrderHooksInitialized)
        {
          InitializeItemOrderHooks();
        }

        if (!configuration.Enabled || !configuration.HighlightVendorItemsInInventory)
        {
          ClearInventoryHighlights();
          return;
        }

        RefreshSortOrderFromItemOrderModule();

        if (configuration.VendorReminderItemIds.Count == 0)
        {
          ClearInventoryHighlights();
          return;
        }

        var reminderItemIds = new HashSet<uint>(configuration.VendorReminderItemIds);
        var highlightColor = GetEffectiveHighlightColor(configuration.InventoryHighlightColor, configuration.PulseInventoryHighlightAlpha);

        HighlightInventoryGrid(reminderItemIds, highlightColor);
        HighlightInventoryLarge(reminderItemIds, highlightColor);
        HighlightInventoryExpansion(reminderItemIds, highlightColor);
      }
      catch (Exception e)
      {
        Service.PluginLog.Error(e, "Exception while drawing vendor reminder inventory highlights.");
      }
    }

    public void ClearInventoryHighlightsNow()
    {
      if (isDisposed)
      {
        return;
      }

      try
      {
        ClearInventoryHighlights();
      }
      catch (Exception e)
      {
        Service.PluginLog.Error(e, "Exception while clearing vendor reminder inventory highlights.");
      }
    }

    private static Vector4 GetEffectiveHighlightColor(Vector4 baseColor, bool pulseAlpha)
    {
      if (!pulseAlpha)
      {
        return new Vector4(baseColor.X, baseColor.Y, baseColor.Z, Math.Clamp(baseColor.W, 0f, 1f));
      }

      return GetPulsedHighlightColor(new Vector4(baseColor.X, baseColor.Y, baseColor.Z, HighlightPulseBaseAlpha));
    }

    private static Vector4 GetPulsedHighlightColor(Vector4 baseColor)
    {
      var nowSeconds = DateTime.UtcNow.TimeOfDay.TotalSeconds;
      var phase = (float)(nowSeconds * HighlightPulseCyclesPerSecond * MathF.PI * 2f);
      var normalized = (MathF.Sin(phase) + 1f) * 0.5f;
      var pulseFactor = HighlightPulseMinFactor + ((HighlightPulseMaxFactor - HighlightPulseMinFactor) * normalized);

      var alpha = Math.Clamp(baseColor.W, 0f, 1f) * pulseFactor;
      return new Vector4(baseColor.X, baseColor.Y, baseColor.Z, alpha);
    }

    private static uint NormalizeItemId(uint itemId)
    {
      return itemId % 500_000;
    }

    private static void ApplyNodeHighlight(AtkResNode* node, Vector4? color)
    {
      if (node == null || (ushort)node->Type < 1000)
      {
        return;
      }

      if (color.HasValue)
      {
        var c = color.Value;

        // Keep slot opacity untouched; alpha only scales tint strength.
        var intensity = Math.Clamp(c.W, 0f, 1f);
        node->Color.A = 255;
        node->AddRed = (short)(Math.Clamp(c.X, 0f, 1f) * intensity * 255f);
        node->AddGreen = (short)(Math.Clamp(c.Y, 0f, 1f) * intensity * 255f);
        node->AddBlue = (short)(Math.Clamp(c.Z, 0f, 1f) * intensity * 255f);
      }
      else
      {
        node->Color.A = 255;
        node->AddRed = 0;
        node->AddGreen = 0;
        node->AddBlue = 0;
      }
    }

    private static InventoryContainer* GetBagContainer(int bagIndex)
    {
      var inventoryManager = InventoryManager.Instance();
      if (inventoryManager == null)
      {
        return null;
      }

      InventoryType? inventoryType = bagIndex switch
      {
        0 => InventoryType.Inventory1,
        1 => InventoryType.Inventory2,
        2 => InventoryType.Inventory3,
        3 => InventoryType.Inventory4,
        _ => null,
      };

      if (!inventoryType.HasValue)
      {
        return null;
      }

      return inventoryManager->GetInventoryContainer(inventoryType.Value);
    }

    private static uint GetNodeIdForSlot(int slotIndex)
    {
      var x = slotIndex % 5;
      var y = slotIndex / 5;
      return (uint)(x + (y * 5) + 3);
    }

    private unsafe void InitializeItemOrderHooks()
    {
      if (itemOrderHooksInitialized)
      {
        return;
      }

      var itemOrderModule = ItemOrderModule.Instance();
      if (itemOrderModule == null)
      {
        return;
      }

      itemOrderReadHook = Service.GameInteropProvider.HookFromAddress<UserFileManager.UserFileEvent.Delegates.ReadFile>(
        itemOrderModule->UserFileEvent.VirtualTable->ReadFile,
        OnItemOrderReadFile);
      itemOrderReadHook.Enable();

      itemOrderWriteHook = Service.GameInteropProvider.HookFromAddress<UserFileManager.UserFileEvent.Delegates.WriteFile>(
        itemOrderModule->UserFileEvent.VirtualTable->WriteFile,
        OnItemOrderWriteFile);
      itemOrderWriteHook.Enable();

      itemOrderHooksInitialized = true;
      RefreshSortOrderFromItemOrderModule();
    }

    private unsafe bool OnItemOrderReadFile(UserFileManager.UserFileEvent* thisPtr, bool decrypt, byte* ptr, ushort version, uint length)
    {
      if (itemOrderReadHook == null)
      {
        return false;
      }

      var result = itemOrderReadHook.Original(thisPtr, decrypt, ptr, version, length);
      TryUpdatePlayerInventorySort(ptr, length, true);
      return result;
    }

    private unsafe uint OnItemOrderWriteFile(UserFileManager.UserFileEvent* thisPtr, byte* ptr, uint length)
    {
      if (itemOrderWriteHook == null)
      {
        return 0;
      }

      var result = itemOrderWriteHook.Original(thisPtr, ptr, length);
      TryUpdatePlayerInventorySort(ptr, length, false);
      return result;
    }

    private unsafe void RefreshSortOrderFromItemOrderModule()
    {
      var itemOrderModule = ItemOrderModule.Instance();
      if (itemOrderModule == null)
      {
        return;
      }

      if (itemOrderModule->TempDataPtr != IntPtr.Zero && itemOrderModule->TempDataBytesWritten > 0)
      {
        TryUpdatePlayerInventorySort((byte*)itemOrderModule->TempDataPtr, itemOrderModule->TempDataBytesWritten, true);
      }

      var hasSort = false;
      lock (sortOrderLock)
      {
        hasSort = playerInventorySort != null;
      }

      if (hasSort)
      {
        return;
      }

      var now = DateTime.UtcNow;
      if ((now - lastSortSnapshotAttemptUtc).TotalSeconds < 2)
      {
        return;
      }

      lastSortSnapshotAttemptUtc = now;
      TryUpdatePlayerInventorySortFromSnapshot(itemOrderModule);
    }

    private unsafe bool TryUpdatePlayerInventorySort(byte* ptr, uint length, bool read)
    {
      if (ptr == null || length == 0)
      {
        return false;
      }

      try
      {
        var buffer = new byte[length];
        Marshal.Copy((IntPtr)ptr, buffer, 0, (int)length);

        var parsed = ParsePlayerInventorySort(buffer, read);
        if (parsed == null || parsed.Count < 140)
        {
          parsed = ParsePlayerInventorySort(buffer, !read);
        }

        if (parsed != null && parsed.Count >= 140)
        {
          lock (sortOrderLock)
          {
            playerInventorySort = parsed;
          }

          return true;
        }
      }
      catch
      {
        // Best-effort parser; ignore malformed snapshots.
      }

      return false;
    }

    private unsafe void TryUpdatePlayerInventorySortFromSnapshot(ItemOrderModule* itemOrderModule)
    {
      if (itemOrderModule == null)
      {
        return;
      }

      try
      {
        var dataSize = itemOrderModule->GetDataSize();
        var fileSize = itemOrderModule->GetFileSize();
        var bufferSize = dataSize != 0 ? dataSize : fileSize;
        if (bufferSize == 0 || bufferSize > 256 * 1024)
        {
          return;
        }

        var ptr = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
          var written = itemOrderModule->WriteFile((byte*)ptr, bufferSize);
          if (written == 0)
          {
            return;
          }

          TryUpdatePlayerInventorySort((byte*)ptr, written, false);
        }
        finally
        {
          Marshal.FreeHGlobal(ptr);
        }
      }
      catch
      {
        // Best-effort snapshot; ignore errors.
      }
    }

    private static byte ReadOdrUInt8(MemoryStream reader)
    {
      return (byte)reader.ReadByte();
    }

    private static ushort ReadOdrUInt16(MemoryStream reader)
    {
      return BitConverter.ToUInt16(new byte[] { (byte)reader.ReadByte(), (byte)reader.ReadByte() }, 0);
    }

    private static uint ReadOdrUInt32(MemoryStream reader)
    {
      return BitConverter.ToUInt32(new byte[]
      {
        (byte)reader.ReadByte(), (byte)reader.ReadByte(), (byte)reader.ReadByte(), (byte)reader.ReadByte()
      }, 0);
    }

    private static (int slotIndex, int containerIndex) ReadOdrSlot(MemoryStream reader, bool read)
    {
      var size = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
      if (size != 4)
      {
        throw new InvalidDataException("Unexpected ODR slot size.");
      }

      var slot = read ? ReadOdrUInt16(reader) : (ushort)(ReadOdrUInt16(reader) ^ OdrXor16);
      var container = read ? ReadOdrUInt16(reader) : (ushort)(ReadOdrUInt16(reader) ^ OdrXor16);
      return (slot, container);
    }

    private static List<(int slotIndex, int containerIndex)> ReadOdrInventory(MemoryStream reader, bool read)
    {
      var size = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
      if (size != 4)
      {
        throw new InvalidDataException("Unexpected ODR inventory block size.");
      }

      var count = read ? ReadOdrUInt32(reader) : (ReadOdrUInt32(reader) ^ OdrXor32);
      var inventory = new List<(int slotIndex, int containerIndex)>((int)count);
      for (var i = 0; i < count; i++)
      {
        var marker = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
        if (marker != 0x69)
        {
          throw new InvalidDataException("Unexpected ODR slot marker.");
        }

        inventory.Add(ReadOdrSlot(reader, read));
      }

      return inventory;
    }

    private static void ReadOdrRetainers(MemoryStream reader, bool read)
    {
      var size = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
      if (size != 4)
      {
        throw new InvalidDataException("Unexpected ODR retainer size.");
      }

      var retainerCount = read ? ReadOdrUInt32(reader) : (ReadOdrUInt32(reader) ^ OdrXor32);
      for (var i = 0; i < retainerCount; i++)
      {
        var marker = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
        if (marker != 0x52)
        {
          throw new InvalidDataException("Unexpected ODR retainer marker.");
        }

        var retainerIdSize = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
        if (retainerIdSize != 8)
        {
          throw new InvalidDataException("Unexpected ODR retainer id size.");
        }

        for (var j = 0; j < 8; j++)
        {
          _ = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
        }

        var inventoryMarker = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
        if (inventoryMarker != 0x6E)
        {
          throw new InvalidDataException("Unexpected ODR retainer inventory marker.");
        }

        _ = ReadOdrInventory(reader, read);
      }
    }

    private static List<(int slotIndex, int containerIndex)>? ParsePlayerInventorySort(byte[] buffer, bool read)
    {
      using var reader = new MemoryStream(buffer);
      if (!read)
      {
        reader.Position += 1;
      }

      while (reader.Position < reader.Length)
      {
        var identifier = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
        switch (identifier)
        {
          case 0x56:
          {
            var advance = read ? ReadOdrUInt8(reader) : (byte)(ReadOdrUInt8(reader) ^ OdrXor8);
            reader.Position += advance;
            break;
          }
          case 0x6E:
          {
            // The first inventory block is the player's normal inventory sort order.
            return ReadOdrInventory(reader, read);
          }
          case 0x4E:
          {
            ReadOdrRetainers(reader, read);
            break;
          }
          case 0x73:
            return null;
          default:
            return null;
        }
      }

      return null;
    }

    private uint GetDisplayedSlotItemId(int displayedBagIndex, int displayedSlotIndex)
    {
      var sourceBagIndex = displayedBagIndex;
      var sourceSlotIndex = displayedSlotIndex;

      lock (sortOrderLock)
      {
        if (playerInventorySort != null)
        {
          var sortIndex = (displayedBagIndex * 35) + displayedSlotIndex;
          if (sortIndex >= 0 && sortIndex < playerInventorySort.Count)
          {
            var sortSlot = playerInventorySort[sortIndex];
            sourceBagIndex = sortSlot.containerIndex;
            sourceSlotIndex = sortSlot.slotIndex;
          }
        }
      }

      var container = GetBagContainer(sourceBagIndex);
      if (container == null || sourceSlotIndex < 0 || sourceSlotIndex >= container->Size)
      {
        return 0;
      }

      var item = container->GetInventorySlot(sourceSlotIndex);
      return item == null ? 0 : NormalizeItemId(item->ItemId);
    }

    private void HighlightBagOnGrid(AtkUnitBase* gridAddon, int bagIndex, HashSet<uint> reminderItemIds, Vector4 highlightColor)
    {
      if (gridAddon == null)
      {
        return;
      }

      for (var slot = 0; slot < 35; slot++)
      {
        var componentNode = (AtkComponentNode*)gridAddon->GetNodeById(GetNodeIdForSlot(slot));
        if (componentNode == null || (ushort)componentNode->AtkResNode.Type < 1000)
        {
          continue;
        }

        var node = (AtkResNode*)componentNode;
        var itemId = GetDisplayedSlotItemId(bagIndex, slot);
        var shouldHighlight = itemId != 0 && reminderItemIds.Contains(itemId);
        ApplyNodeHighlight(node, shouldHighlight ? highlightColor : null);
      }
    }

    private static bool IsAddonValid(AtkUnitBase* addon)
    {
      return addon != null && addon->UldManager.NodeList != null && addon->UldManager.NodeListCount > 0;
    }

    private AtkUnitBase* GetAddonOrNull(string addonName)
    {
      var addon = Service.GameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
      return IsAddonValid(addon) ? addon : null;
    }

    private void HighlightInventoryGrid(HashSet<uint> reminderItemIds, Vector4 highlightColor)
    {
      var gridAddon = GetAddonOrNull("InventoryGrid");
      if (gridAddon == null)
      {
        return;
      }

      var currentTab = ((InventoryGridAddon*)gridAddon)->CurrentTab;
      if (currentTab <= 3)
      {
        HighlightBagOnGrid(gridAddon, currentTab, reminderItemIds, highlightColor);
      }
    }

    private void HighlightInventoryLarge(HashSet<uint> reminderItemIds, Vector4 highlightColor)
    {
      var largeAddon = GetAddonOrNull("InventoryLarge");
      if (largeAddon == null)
      {
        return;
      }

      var currentTab = ((InventoryLargeAddon*)largeAddon)->CurrentTab;
      var grid0 = GetAddonOrNull("InventoryGrid0");
      var grid1 = GetAddonOrNull("InventoryGrid1");

      if (currentTab == 0)
      {
        HighlightBagOnGrid(grid0, 0, reminderItemIds, highlightColor);
        HighlightBagOnGrid(grid1, 1, reminderItemIds, highlightColor);
      }
      else if (currentTab == 1)
      {
        HighlightBagOnGrid(grid0, 2, reminderItemIds, highlightColor);
        HighlightBagOnGrid(grid1, 3, reminderItemIds, highlightColor);
      }
    }

    private void HighlightInventoryExpansion(HashSet<uint> reminderItemIds, Vector4 highlightColor)
    {
      var expansionAddon = GetAddonOrNull("InventoryExpansion");
      if (expansionAddon == null)
      {
        return;
      }

      HighlightBagOnGrid(GetAddonOrNull("InventoryGrid0E"), 0, reminderItemIds, highlightColor);
      HighlightBagOnGrid(GetAddonOrNull("InventoryGrid1E"), 1, reminderItemIds, highlightColor);
      HighlightBagOnGrid(GetAddonOrNull("InventoryGrid2E"), 2, reminderItemIds, highlightColor);
      HighlightBagOnGrid(GetAddonOrNull("InventoryGrid3E"), 3, reminderItemIds, highlightColor);
    }

    private void ClearInventoryHighlights()
    {
      var noHighlights = new HashSet<uint>();
      var clearColor = new Vector4(0, 0, 0, 0);

      HighlightInventoryGrid(noHighlights, clearColor);
      HighlightInventoryLarge(noHighlights, clearColor);
      HighlightInventoryExpansion(noHighlights, clearColor);
    }
  }
}
