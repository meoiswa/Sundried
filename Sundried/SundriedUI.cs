using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Numerics;

namespace Sundried
{
  public class SundriedUI : Window, IDisposable
  {
    private readonly ConfigurationMKI configuration;
    private bool selectVendorRemindersTabNextFrame;
    private bool suppressVisibilityPersistenceOnClose;

    public SundriedUI(ConfigurationMKI configuration)
      : base(
        "Sundried##ConfigWindow",
        ImGuiWindowFlags.NoCollapse
      )
    {
      this.configuration = configuration;

      SizeConstraints = new WindowSizeConstraints()
      {
        MinimumSize = new Vector2(420, 260),
        MaximumSize = new Vector2(800, 1000)
      };
    }

    public void Dispose()
    {
      GC.SuppressFinalize(this);
    }

    public override void OnClose()
    {
      base.OnClose();

      if (suppressVisibilityPersistenceOnClose)
      {
        suppressVisibilityPersistenceOnClose = false;
        return;
      }

      configuration.IsVisible = false;
      configuration.Save();
    }

    public void OpenOnVendorRemindersTab()
    {
      IsOpen = true;
      selectVendorRemindersTabNextFrame = true;
    }

    public void OpenOnVendorRemindersTabTemporarily()
    {
      suppressVisibilityPersistenceOnClose = true;
      IsOpen = true;
      selectVendorRemindersTabNextFrame = true;
    }

    public void CloseTemporarily()
    {
      suppressVisibilityPersistenceOnClose = true;
      IsOpen = false;
    }

    private string ResolveItemName(uint itemId)
    {
      var itemSheet = Service.Data.GetExcelSheet<Item>();
      if (itemSheet == null)
      {
        return $"Item #{itemId}";
      }

      var item = itemSheet.GetRow(itemId);
      if (item.RowId == 0)
      {
        return $"Item #{itemId}";
      }

      var name = item.Name.ToString();
      return string.IsNullOrWhiteSpace(name) ? $"Item #{itemId}" : name;
    }

    private void DrawVendorReminderTab()
    {
      var itemIds = configuration.VendorReminderItemIds;
      if (itemIds.Count == 0)
      {
        ImGui.TextWrapped("No items are currently marked for NPC sale.");
        return;
      }

      ImGui.Text($"Marked items: {itemIds.Count}");
      ImGui.Separator();

      var toRemove = new uint?();
      var sortedIds = itemIds
        .Distinct()
        .OrderBy(ResolveItemName)
        .ToList();

      using (var table = ImRaii.Table("VendorItems", 2, ImGuiTableFlags.SizingStretchProp))
      {
        if (!table.Success)
        {
          return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 80f);

        foreach (var itemId in sortedIds)
        {
          ImGui.PushID((int)itemId);

          ImGui.TableNextColumn();
          ImGui.TextUnformatted(ResolveItemName(itemId));

          ImGui.TableNextColumn();
          if (ImGui.SmallButton("Clear"))
          {
            toRemove = itemId;
          }

          ImGui.PopID();
        }
      }

      if (toRemove.HasValue && itemIds.Remove(toRemove.Value))
      {
        configuration.Save();
      }

      ImGui.Spacing();
      if (ImGui.Button("Clear All"))
      {
        itemIds.Clear();
        configuration.Save();
      }
    }

    private void DrawSettingsTab()
    {
      var enabled = configuration.Enabled;
      if (ImGui.Checkbox("Enable Plugin", ref enabled))
      {
        configuration.Enabled = enabled;
        configuration.Save();
      }

      var showOnVendor = configuration.ShowOnVendor;
      if (ImGui.Checkbox("Show list at NPC shops", ref showOnVendor))
      {
        configuration.ShowOnVendor = showOnVendor;
        configuration.Save();
      }

      ImGui.Separator();
      ImGui.TextUnformatted("Inventory Highlighting");

      var highlightInInventory = configuration.HighlightVendorItemsInInventory;
      if (ImGui.Checkbox("Highlight items marked for NPC sale", ref highlightInInventory))
      {
        configuration.HighlightVendorItemsInInventory = highlightInInventory;
        configuration.Save();
      }

      var highlightOnlyOnShops = configuration.HighlightOnlyOnShops;
      if (ImGui.Checkbox("Only highlight while shop is open", ref highlightOnlyOnShops))
      {
        configuration.HighlightOnlyOnShops = highlightOnlyOnShops;
        configuration.Save();
      }

      var pulseHighlightAlpha = configuration.PulseInventoryHighlightAlpha;
      if (ImGui.Checkbox("Pulse highlight alpha", ref pulseHighlightAlpha))
      {
        configuration.PulseInventoryHighlightAlpha = pulseHighlightAlpha;
        if (pulseHighlightAlpha)
        {
          var c = configuration.InventoryHighlightColor;
          configuration.InventoryHighlightColor = new Vector4(c.X, c.Y, c.Z, 1f);
        }

        configuration.Save();
      }

      var highlightColor = configuration.InventoryHighlightColor;
      var colorFlags = configuration.PulseInventoryHighlightAlpha
        ? ImGuiColorEditFlags.NoAlpha
        : ImGuiColorEditFlags.AlphaBar;
      if (ImGui.ColorEdit4("Highlight color", ref highlightColor, colorFlags))
      {
        if (configuration.PulseInventoryHighlightAlpha)
        {
          highlightColor.W = 1f;
        }

        configuration.InventoryHighlightColor = highlightColor;
        configuration.Save();
      }

      if (configuration.PulseInventoryHighlightAlpha)
      {
        ImGui.TextDisabled("Alpha is controlled by pulse while enabled.");
      }

      ImGui.Separator();
      if (ImGui.CollapsingHeader("Debug", ImGuiTreeNodeFlags.DefaultOpen))
      {
        var logNpcInteract = configuration.LogNpcInteractEvent;
        if (ImGui.Checkbox("Log NPC Interact event", ref logNpcInteract))
        {
          configuration.LogNpcInteractEvent = logNpcInteract;
          configuration.Save();
        }
      }
    }

    public override void Draw()
    {
      if (!ImGui.BeginTabBar("SundriedTabs"))
      {
        return;
      }

      var remindersFlags = selectVendorRemindersTabNextFrame
        ? ImGuiTabItemFlags.SetSelected
        : ImGuiTabItemFlags.None;

      if (ImGui.BeginTabItem("Items marked", remindersFlags))
      {
        DrawVendorReminderTab();
        ImGui.EndTabItem();
      }

      if (ImGui.BeginTabItem("Settings"))
      {
        DrawSettingsTab();
        ImGui.EndTabItem();
      }

      ImGui.EndTabBar();

      if (selectVendorRemindersTabNextFrame)
      {
        selectVendorRemindersTabNextFrame = false;
      }
    }
  }
}
