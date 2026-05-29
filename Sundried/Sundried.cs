using Dalamud.Hooking;
using Dalamud.Game.Gui.ContextMenu;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;

namespace Sundried
{
  public unsafe class Sundried : IDisposable
  {
    private readonly ConfigurationMKI configuration;
    private readonly SundriedUI window;
    private readonly InventoryHighlightService inventoryHighlightService;
    private bool windowOpenedByNpcInteraction;
    private bool vendorInteractionActive;

    private Hook<EventFramework.Delegates.ProcessEventPlay>? frameworkEventHook;

    public Sundried(ConfigurationMKI configuration, SundriedUI window)
    {
      this.configuration = configuration;
      this.window = window;
      inventoryHighlightService = new InventoryHighlightService(configuration);

      try
      {
        frameworkEventHook = Service.GameInteropProvider.HookFromAddress<EventFramework.Delegates.ProcessEventPlay>(
          EventFramework.MemberFunctionPointers.ProcessEventPlay,
          OnFrameworkEvent);
        frameworkEventHook.Enable();
        Service.ContextMenu.OnMenuOpened += OnMenuOpened;
        Service.PluginLog.Information("Successfully hooked EventFramework.ProcessEventPlay");
      }
      catch (Exception e)
      {
        Service.PluginLog.Warning(e, "Failed to initialize EventFramework NPC interaction hook.");
      }
    }

    public void Dispose()
    {
      inventoryHighlightService.Dispose();
      Service.ContextMenu.OnMenuOpened -= OnMenuOpened;
      frameworkEventHook?.Dispose();
    }

    public void DrawInventoryHighlights()
    {
      if (configuration.HighlightOnlyOnShops && !vendorInteractionActive)
      {
        inventoryHighlightService.ClearInventoryHighlightsNow();
        return;
      }

      inventoryHighlightService.DrawInventoryHighlights();
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
      try
      {
        if (!configuration.Enabled)
        {
          return;
        }

        if (args.MenuType != ContextMenuType.Inventory)
        {
          return;
        }

        if (args.Target is not MenuTargetInventory inventoryTarget)
        {
          return;
        }

        if (inventoryTarget.TargetItem == null)
        {
          return;
        }

        var itemId = NormalizeItemId(inventoryTarget.TargetItem.Value.ItemId);
        if (itemId == 0)
        {
          return;
        }

        if (!IsItemSellableToNpc(itemId))
        {
          return;
        }

        var alreadyTracked = configuration.VendorReminderItemIds.Contains(itemId);
        var menuItem = new MenuItem
        {
          Name = alreadyTracked ? "Remove NPC Sale Mark" : "Mark for NPC Sale",
          PrefixChar = 'S',
          PrefixColor = IMenuItem.DalamudDefaultPrefixColor,
          UseDefaultPrefix = false,
          IsEnabled = true,
        };

        menuItem.OnClicked += _ =>
        {
          if (configuration.VendorReminderItemIds.Contains(itemId))
          {
            configuration.VendorReminderItemIds.Remove(itemId);
            configuration.Save();

            Service.PluginLog.Information($"Removed item {itemId} from NPC sale marks.");
            return;
          }

          configuration.VendorReminderItemIds.Add(itemId);
          configuration.Save();

          Service.PluginLog.Information($"Added item {itemId} to NPC sale marks.");
        };

        args.AddMenuItem(menuItem);
      }
      catch (Exception e)
      {
        Service.PluginLog.Error(e, "Exception processing inventory context menu item insertion.");
      }
    }

    private static uint NormalizeItemId(uint itemId)
    {
      return itemId % 500_000;
    }

    private static bool IsItemSellableToNpc(uint itemId)
    {
      var itemSheet = Service.Data.GetExcelSheet<Item>();
      if (itemSheet == null)
      {
        return false;
      }

      var item = itemSheet.GetRow(itemId);
      if (item.RowId == 0)
      {
        return false;
      }

      // PriceLow is the sell-to-shop price shown as "Sells for X gil" in tooltip.
      return item.PriceLow > 0;
    }

    private static HashSet<uint> GetCurrentPlayerInventoryItemIds()
    {
      var result = new HashSet<uint>();
      var inventoryManager = InventoryManager.Instance();
      if (inventoryManager == null)
      {
        return result;
      }

      var inventoryTypes = new[]
      {
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
      };

      foreach (var inventoryType in inventoryTypes)
      {
        var container = inventoryManager->GetInventoryContainer(inventoryType);
        if (container == null)
        {
          continue;
        }

        for (var slot = 0; slot < container->Size; slot++)
        {
          var item = container->GetInventorySlot(slot);
          if (item == null || item->ItemId == 0)
          {
            continue;
          }

          result.Add(NormalizeItemId(item->ItemId));
        }
      }

      return result;
    }

    private void RemoveSoldReminderItems()
    {
      if (configuration.VendorReminderItemIds.Count == 0)
      {
        return;
      }

      var presentItems = GetCurrentPlayerInventoryItemIds();
      var before = configuration.VendorReminderItemIds.Count;

      configuration.VendorReminderItemIds.RemoveAll(itemId => !presentItems.Contains(itemId));

      var removed = before - configuration.VendorReminderItemIds.Count;
      if (removed > 0)
      {
        configuration.Save();
        Service.PluginLog.Information($"Removed {removed} sold item mark(s) after NPC shop interaction.");
      }
    }

    private void OnFrameworkEvent(
      EventFramework* thisPtr,
      GameObject* gameObject,
      EventId eventId,
      short scene,
      ulong sceneFlags,
      uint* sceneData,
      byte sceneDataCount)
    {
      if (configuration.LogNpcInteractEvent)
      {
        Service.PluginLog.Debug($"[FrameworkEvent] EventId: {eventId.ContentId}-{eventId.EntryId}-{eventId.Id} Scene: {scene} Flags: {sceneFlags} DataCount: {sceneDataCount}");
      }

      if (frameworkEventHook == null)
      {
        return;
      }

      frameworkEventHook.Original(thisPtr, gameObject, eventId, scene, sceneFlags, sceneData, sceneDataCount);

      try
      {
        if (!configuration.Enabled)
        {
          return;
        }

        var isShopInteraction = string.Equals(eventId.ContentId.ToString(), "Shop", StringComparison.OrdinalIgnoreCase);
        if (isShopInteraction)
        {
          vendorInteractionActive = true;
        }

        if (scene == 255 && vendorInteractionActive)
        {
          vendorInteractionActive = false;
          RemoveSoldReminderItems();
        }

        if (scene == 255 && windowOpenedByNpcInteraction)
        {
          window.CloseTemporarily();
          windowOpenedByNpcInteraction = false;

          if (configuration.LogNpcInteractEvent)
          {
            Service.PluginLog.Debug("Interaction scene ended (255); closing temporary NPC sale marks window.");
          }
        }

        if (!configuration.ShowOnVendor)
        {
          return;
        }

        if (configuration.VendorReminderItemIds.Count == 0)
        {
          return;
        }

        if (!isShopInteraction)
        {
          return;
        }

        window.OpenOnVendorRemindersTabTemporarily();
        windowOpenedByNpcInteraction = true;

        if (configuration.LogNpcInteractEvent)
        {
          Service.PluginLog.Debug("Detected Shop interaction; opening Sundried window on NPC Sale Marks tab.");
        }

      }
      catch (Exception e)
      {
        Service.PluginLog.Error(e, "Exception processing EventFramework.ProcessEventPlay");
      }
    }

  }
}
