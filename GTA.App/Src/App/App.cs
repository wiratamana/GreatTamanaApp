using System;
using System.IO;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using GTA.Core;
using GTA.Tools;

namespace GTA.App;

/// <summary>Avalonia application root, configured entirely in C# (no AXAML).</summary>
public class App : Application
{
    /// <summary>Default SCREENSHOT output dir (project folder, 4 levels above the bin dir).</summary>
    public static string ScreenshotOutputDir { get; set; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

#if !CO_WORKER_USE
    private TcpCommandServer? _tcpServer;
    private HttpApiServer?    _httpServer;
#endif

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ToastNotifier.Register();

            // Global Ctrl + mouse wheel zoom (50% - 300%) for every window. Must be installed before the first window loads.
            UiZoom.Install();

            // ⚙ Settings switches (context_shrink, Workers). Before the window: it reads them while it builds the tool list.
            FeatureFlags.Load();

            // VPN-aware network (⚙ Settings switch): passive GlobalProtect / VPN detection + proxy-or-direct routing for ALL clients.
            SystemProxy.InstallAsProcessDefault();

            var window = new LlmChatWindow();
            desktop.MainWindow = window;

            // toFile:false keeps the long registration list out of the session log file
            ToolRegistry.Initialize(msg => window.AppendLog(msg, toFile: false));
            window.AppendLog($"ToolRegistry ready — {ToolRegistry.Tools.Count} tool(s) registered.");

            // Must run after ToolRegistry.Initialize(), which resets the registry state
            AvaloniaOnlyToolRegistrar.RegisterAll(msg => window.AppendLog(msg, toFile: false));

            // Agents dir: next to the exe first, then the solution root (dev scenario)
            string agentsDir = Path.Combine(AppContext.BaseDirectory, "agents");
            if (!Directory.Exists(agentsDir))
            {
                agentsDir = Path.GetFullPath(
                    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "agents"));
            }
            AgentRegistry.LoadFromDirectory(agentsDir, msg => window.AppendLog(msg));
            window.AppendLog($"AgentRegistry ready — {AgentRegistry.All.Count} agent(s) available.");

            window.RefreshAgentSelector();

            // Keeps the memory footprint small for the whole day (compacting GC, drops finished chats).
            MemoryGovernor.Start();

#if CO_WORKER_USE
            // Both encrypted files were loaded in Program.Main. app_credentials.dat = API keys (needed). my_credentials.dat = user logins (optional).
            window.AppendLog("[Settings] " + SecureCredentialStore.AppStatusMessage, toFile: false);
            window.AppendLog("[Settings] " + SecureCredentialStore.StatusMessage, toFile: false);
            window.Opened += async (_, _) => await window.PromptForCredentialsIfNeededAsync();
#endif

#if !CO_WORKER_USE
            // TCP command server: removed in the co-worker build
            // (the TCP server lets another local process drive the chat; the avalonia_* tools are its only client).
            _tcpServer = new TcpCommandServer(window, ScreenshotOutputDir);
            bool tcpOk = _tcpServer.Start();

            window.AppendLog(tcpOk
                ? $"TcpCommandServer listening on 127.0.0.1:{TcpCommandServer.Port}"
                : $"⚠ TcpCommandServer NOT started: port {TcpCommandServer.Port} is in use (another instance running?). TCP commands are unavailable in this instance.");
            window.AppendLog($"Screenshot dir → {ScreenshotOutputDir}");

            // HTTP + JSON API (tools\gta-cli.ps1). Token protected, 127.0.0.1 only. Off with --no-http or GTA_HTTP=0.
            if (HttpApiServer.IsDisabled())
            {
                window.AppendLog("HttpApiServer disabled (--no-http / GTA_HTTP=0).");
            }
            else
            {
                _httpServer = new HttpApiServer(window);
                window.AppendLog(_httpServer.Start()
                    ? $"HttpApiServer listening on http://127.0.0.1:{_httpServer.Port}/  (token + port in {HttpApiServer.DiscoveryDir})"
                    : "⚠ HttpApiServer NOT started (no free port). The HTTP API is unavailable in this instance.");
            }
#endif

            desktop.ShutdownRequested += async (_, _) =>
            {
                SessionFileLogger.Log("ShutdownRequested — disposing servers...");

                window.ShutdownAllSessions();

#if !CO_WORKER_USE
                _tcpServer?.Dispose();
                _httpServer?.Dispose();   // also deletes its discovery file
#endif
                await System.Threading.Tasks.Task.CompletedTask;
                SessionFileLogger.Log("Servers disposed.");

                ToastNotifier.Unregister();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
