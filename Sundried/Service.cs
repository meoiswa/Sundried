using Dalamud.IoC;
using Dalamud.Plugin.Services;

namespace Sundried
{
  public class Service
  {
#pragma warning disable CS8618
    [PluginService] public static IDataManager Data { get; private set; }
    [PluginService] public static IChatGui ChatGui { get; private set; }
    [PluginService] public static IContextMenu ContextMenu { get; private set; }
    [PluginService] public static ICommandManager Commands { get; private set; }
    [PluginService] public static IGameInteropProvider GameInteropProvider { get; private set; }
    [PluginService] public static IGameGui GameGui { get; private set; }
    [PluginService] public static IPluginLog PluginLog { get; private set; }
    [PluginService] public static ICondition Condition { get; private set; }
    [PluginService] public static IGameConfig GameConfig { get; private set; }
#pragma warning restore CS8618
  }
}
