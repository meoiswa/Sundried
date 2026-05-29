using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sundried
{
  [Serializable]
  public class ConfigurationMKI : ConfigurationBase
  {
    public override int Version { get; set; } = 0;

    public bool IsVisible { get; set; } = true;

    public bool Enabled { get; set; } = true;

    public bool ShowOnVendor { get; set; } = false;

    public bool LogNpcInteractEvent { get; set; } = false;

    public bool HighlightVendorItemsInInventory { get; set; } = true;

    public bool HighlightOnlyOnShops { get; set; } = false;

    public bool PulseInventoryHighlightAlpha { get; set; } = true;

    public Vector4 InventoryHighlightColor { get; set; } = new(1f, 0f, 0f, 1f);

    public List<uint> VendorReminderItemIds { get; set; } = new();
  }
}
