using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Layout;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// A sub-window that lives in a separate class library ("GTA.App.*.dll", for example GTA.App.Teams.dll)
/// and is opened by a button in the main window.
/// The library references GTA.App (never the other way round, so there is no circular reference).
/// Implement this interface with a public class that has a public parameterless constructor.
/// </summary>
public interface IAppSubWindowPlugin
{
    /// <summary>Stable id, for example "teams".</summary>
    string Id { get; }

    /// <summary>Text of the button in the main window, for example "💬 Teams".</summary>
    string ButtonText { get; }

    /// <summary>Tooltip of the button.</summary>
    string ToolTipText { get; }

    /// <summary>Creates the sub-window. Called again only after the previous window was closed.</summary>
    Window CreateWindow();
}

/// <summary>
/// Finds plug-ins (GTA.App.*.dll next to the exe), keeps one open window per plug-in and builds the toolbar buttons.
/// A broken or missing plug-in never stops the main app: it is logged and skipped.
/// </summary>
internal static class AppPluginHost
{
    private static List<IAppSubWindowPlugin>? _plugins;
    private static readonly Dictionary<string, Window> _open = new();

    public static IReadOnlyList<IAppSubWindowPlugin> Plugins => _plugins ??= Discover();

    private static List<IAppSubWindowPlugin> Discover()
    {
        var result = new List<IAppSubWindowPlugin>();
        string self = typeof(AppPluginHost).Assembly.GetName().Name ?? "GTA.App";

        string[] files;
        try { files = Directory.GetFiles(AppContext.BaseDirectory, "GTA.App.*.dll"); }
        catch (Exception ex) { SessionFileLogger.LogException("Plugin scan failed", ex); return result; }

        foreach (string file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(name, self, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                Assembly asm = Assembly.LoadFrom(file);
                foreach (Type t in asm.GetExportedTypes())
                {
                    if (t.IsAbstract || t.IsInterface || !typeof(IAppSubWindowPlugin).IsAssignableFrom(t)) continue;
                    if (Activator.CreateInstance(t) is IAppSubWindowPlugin plugin)
                    {
                        result.Add(plugin);
                        SessionFileLogger.Log($"Plugin loaded: {plugin.Id} ({name})");
                    }
                }
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogException($"Plugin '{name}' could not be loaded (skipped)", ex);
            }
        }

        return result;
    }

    /// <summary>One button per plug-in. Empty when no plug-in dll is present.</summary>
    public static IEnumerable<Button> BuildButtons(Window owner)
    {
        foreach (IAppSubWindowPlugin plugin in Plugins)
        {
            var btn = new Button
            {
                Content           = plugin.ButtonText,
                FontSize          = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Avalonia.Thickness(8, 0, 0, 0),
                Padding           = new Avalonia.Thickness(10, 6, 10, 6),
            };
            UiTheme.StyleButton(btn, LlmChatWindow.BgAiBubble, LlmChatWindow.ColText,
                hoverBackground: LlmChatWindow.BgHoverItem, pressedBackground: LlmChatWindow.BgActiveItem,
                borderBrush: LlmChatWindow.ColDivider);
            ToolTip.SetTip(btn, plugin.ToolTipText);
            IAppSubWindowPlugin p = plugin;
            btn.Click += (_, _) => Open(p, owner);
            yield return btn;
        }
    }

    /// <summary>Opens the plug-in window, or brings the existing one to the front.</summary>
    public static void Open(IAppSubWindowPlugin plugin, Window owner)
    {
        try
        {
            if (_open.TryGetValue(plugin.Id, out Window? existing))
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            Window w = plugin.CreateWindow();
            _open[plugin.Id] = w;
            w.Closed += (_, _) => _open.Remove(plugin.Id);
            w.Show(); // not owned: the sub-window can be used while the main window is minimized
        }
        catch (Exception ex)
        {
            _open.Remove(plugin.Id);
            SessionFileLogger.LogException($"Plugin '{plugin.Id}' failed to open", ex);
        }
    }
}
