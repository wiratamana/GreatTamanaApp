using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;
using GTA.Core;
using GTA.Tools.Impl.Teams;
using Microsoft.Web.WebView2.Core;

namespace GTA.App.Teams;

/// <summary>
/// A Teams meeting inside the app. The Teams web client runs in an embedded WebView2, so video, sound, chat, screen share
/// and the mute / camera buttons are the normal Teams web page. Nothing is opened in the browser or the Teams desktop app.
/// One meeting at a time.
/// </summary>
internal sealed partial class MeetingWindow : Window
{
    private static MeetingWindow? _current;

    private readonly string _joinUrl;
    private readonly WebView2Host _host;
    private readonly TextBlock _status;
    private int _page; // 0 = Teams web client (new), 1 = the original link as it is

    private MeetingWindow(string subject, string joinUrl)
    {
        _joinUrl = joinUrl;

        Title = "Meeting – " + (string.IsNullOrWhiteSpace(subject) ? "Teams" : subject);
        Width = 1280;
        Height = 820;
        MinWidth = 640;
        MinHeight = 420;
        Background = TeamsTheme.BgWindow;
        RequestedThemeVariant = ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _host = new WebView2Host
        {
            UserDataFolder = DataDir,
            ExtraBrowserArguments = MeetingAutoJoin.BrowserArguments,
            Configure = OnWebReady,
        };
        _host.WebInitialized += OnInitialized;

        // top bar
        var title = TeamsTheme.Label(string.IsNullOrWhiteSpace(subject) ? "Teams meeting" : subject, 14, TeamsTheme.Text, Avalonia.Media.FontWeight.SemiBold);
        _status = TeamsTheme.Label("Starting…", 12, TeamsTheme.Muted);
        _status.Margin = new Thickness(14, 0, 0, 0);

        var reload = TeamsTheme.SecondaryButton("Reload", 12);
        reload.Click += (_, _) => Navigate();
        var other = TeamsTheme.SecondaryButton("Other join page", 12);
        other.Click += (_, _) =>
        {
            _page = _page == 0 ? 1 : 0;
            Navigate();
        };
        ToolTip.SetTip(other, "If the meeting page does not load, try the other kind of join page.");
        var leave = TeamsTheme.PrimaryButton("Leave", 12);
        leave.Background = TeamsTheme.Danger;
        leave.Click += (_, _) => Close();

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(title);
        left.Children.Add(_status);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        right.Children.Add(BuildDiagControls());
        right.Children.Add(reload);
        right.Children.Add(other);
        right.Children.Add(leave);

        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(14, 8) };
        bar.Children.Add(left);
        Grid.SetColumn(right, 1);
        bar.Children.Add(right);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_host);
        Content = root;

        Closing += (_, _) => _host.Shutdown();
        Closed += (_, _) =>
        {
            _loginTimer?.Stop();
            _settleTimer?.Stop();
            if (ReferenceEquals(_current, this)) _current = null;
        };
    }

    /// <summary>Opens the meeting in the app. Brings the window to the front if a meeting is already open. Never throws.</summary>
    public static void Join(string subject, string joinUrl)
    {
        try
        {
            if (_current != null)
            {
                if (_current.WindowState == WindowState.Minimized) _current.WindowState = WindowState.Normal;
                _current.Activate();
                return;
            }
            SessionFileLogger.Log($"[MEETING] opening meeting window for \"{subject}\"");
            var w = new MeetingWindow(subject, joinUrl);
            _current = w;
            w.Show();
        }
        catch (Exception ex)
        {
            _current = null;
            SessionFileLogger.LogException("[MEETING] could not open the meeting window", ex);
        }
    }

    private void OnInitialized(string? error)
    {
        if (error != null)
        {
            SessionFileLogger.Log("[MEETING] web view failed: " + error);
            _status.Text = error;
            _status.Foreground = TeamsTheme.Danger;
            return;
        }
        SessionFileLogger.Log("[MEETING] web view is ready");
        _status.Text = "Loading Teams…";
        StartFlow();
        if (MeetingAutoJoin.DebugRequested) StartDebugLoop();
    }

    private void OnWebReady(CoreWebView2 web)
    {
        if (DiagnosticsEnabled) StartDiagnostics(web);

        // Camera / microphone / speaker: allowed for Microsoft sites only (they are asked for once by Teams itself).
        web.PermissionRequested += (_, e) =>
        {
            bool ms = IsMicrosoftHost(e.Uri);
            SessionFileLogger.Log($"[MEETING] permission {e.PermissionKind} asked by {e.Uri} -> {(ms ? "allow" : "default")}");
            if (!ms) return;
            if (e.PermissionKind is CoreWebView2PermissionKind.Microphone or CoreWebView2PermissionKind.Camera
                or CoreWebView2PermissionKind.ClipboardRead or CoreWebView2PermissionKind.Notifications
                or CoreWebView2PermissionKind.MultipleAutomaticDownloads)
                e.State = CoreWebView2PermissionState.Allow;
        };

        // The Teams page may try to start the Teams desktop app (msteams:). We stay in this window.
        web.LaunchingExternalUriScheme += (_, e) =>
        {
            SessionFileLogger.Log($"[MEETING] blocked external app start: {e.Uri}");
            e.Cancel = true;
        };

        web.NavigationStarting += (_, e) => SessionFileLogger.Log($"[MEETING] navigate -> {Shorten(e.Uri)}");
        web.NavigationCompleted += (_, e) =>
        {
            SessionFileLogger.Log($"[MEETING] navigation done: success={e.IsSuccess} status={e.WebErrorStatus} http={e.HttpStatusCode} url={Shorten(web.Source)}");
            if (e.IsSuccess)
            {
                OnPageLoaded(web);
            }
            else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.ConnectionAborted) // redirects often abort the first load
            {
                _status.Foreground = TeamsTheme.Danger;
                _status.Text = $"Page did not load ({e.WebErrorStatus}). Try \"Other join page\".";
            }
        };
        web.ProcessFailed += (_, e) => SessionFileLogger.Log($"[MEETING] web process failed: {e.ProcessFailedKind} {e.Reason}");
        web.DocumentTitleChanged += (_, _) =>
        {
            try { if (!string.IsNullOrWhiteSpace(web.DocumentTitle)) Title = web.DocumentTitle; } catch { }
        };
    }

    private static string Shorten(string? s) => s == null ? "" : s.Length > 220 ? s[..220] + "…" : s;

    /// <summary>Debug only (--meeting-debug): every 6 s a PNG of the page and the visible page text go to logs\meeting_debug\.</summary>
    private void StartDebugLoop()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "logs", "meeting_debug");
        Directory.CreateDirectory(dir);
        int n = 0;
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += async (_, _) =>
        {
            CoreWebView2? web = _host.Web;
            if (web == null) { timer.Stop(); return; }
            n++;
            try
            {
                string png = Path.Combine(dir, $"shot_{n:000}.png");
                using (var fs = File.Create(png))
                    await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                string text = await web.ExecuteScriptAsync("document.body ? document.body.innerText.substring(0, 1200) : ''");
                SessionFileLogger.Log($"[MEETING] debug #{n}: title=\"{web.DocumentTitle}\" url={Shorten(web.Source)} text={text}");
            }
            catch (Exception ex)
            {
                SessionFileLogger.Log("[MEETING] debug capture failed: " + ex.Message);
            }
        };
        Closed += (_, _) => timer.Stop();
        timer.Start();

#if !CO_WORKER_USE
        // (compiled out of the co-worker build: it can run script in the page from a file)
        // Remote control for testing: write ONE command into logs\meeting_cmd.txt, the answer appears in logs\meeting_cmd_result.txt.
        //   js <javascript>     run script in the page, the result is written
        //   click <x> <y>       real mouse click at page coordinates (CSS pixels)
        //   shot                screenshot now -> logs\meeting_debug\shot_cmd.png
        string cmdFile = Path.Combine(AppContext.BaseDirectory, "logs", "meeting_cmd.txt");
        string resFile = Path.Combine(AppContext.BaseDirectory, "logs", "meeting_cmd_result.txt");
        var cmdTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        cmdTimer.Tick += async (_, _) =>
        {
            CoreWebView2? web = _host.Web;
            if (web == null || !File.Exists(cmdFile)) return;
            string cmd;
            try { cmd = File.ReadAllText(cmdFile).Trim(); File.Delete(cmdFile); } catch { return; }
            string result;
            try
            {
                if (cmd.StartsWith("js ", StringComparison.OrdinalIgnoreCase))
                {
                    result = await web.ExecuteScriptAsync(cmd[3..]);
                }
                else if (cmd.StartsWith("click ", StringComparison.OrdinalIgnoreCase))
                {
                    string[] p = cmd[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string x = p[0], y = p[1];
                    foreach (string type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
                        await web.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                            $"{{\"type\":\"{type}\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"clickCount\":1}}");
                    result = "clicked " + x + "," + y;
                }
                else if (cmd.Equals("shot", StringComparison.OrdinalIgnoreCase))
                {
                    string png = Path.Combine(dir, "shot_cmd.png");
                    using (var fs = File.Create(png))
                        await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                    result = "shot saved";
                }
                else result = "unknown command";
            }
            catch (Exception ex)
            {
                result = "error: " + ex.Message;
            }
            try { File.WriteAllText(resFile, result); } catch { /* ignore */ }
        };
        Closed += (_, _) => cmdTimer.Stop();
        cmdTimer.Start();
#endif
    }

    private void Navigate()
    {
        CoreWebView2? web = _host.Web;
        if (web == null) return;
        try
        {
            web.Navigate(BuildUrl(_joinUrl, _page));
        }
        catch (Exception ex)
        {
            _status.Text = "Could not open the meeting page: " + ex.Message;
            _status.Foreground = TeamsTheme.Danger;
        }
    }

    private static bool IsMicrosoftHost(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? u)) return false;
        string h = u.Host;
        return h.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase) || h.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase) ||
               h.EndsWith(".cloud.microsoft", StringComparison.OrdinalIgnoreCase) || h.Equals("cloud.microsoft", StringComparison.OrdinalIgnoreCase) ||
               h.EndsWith(".live.com", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".office.com", StringComparison.OrdinalIgnoreCase) ||
               h.EndsWith(".skype.com", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".microsoftonline.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Page 0: "https://teams.microsoft.com/v2/?meetingjoin=true#/l/meetup-join/..." = the Teams web client, goes to the pre-join screen
    /// in the browser engine (no "open the app?" question). Page 1, or any link that is not a normal Teams meeting link: the link as it is.
    /// </summary>
    internal static string BuildUrl(string joinUrl, int page)
    {
        if (page == 0 &&
            Uri.TryCreate(joinUrl, UriKind.Absolute, out Uri? u) &&
            u.Host.Equals("teams.microsoft.com", StringComparison.OrdinalIgnoreCase) &&
            u.AbsolutePath.StartsWith("/l/meetup-join/", StringComparison.OrdinalIgnoreCase))
        {
            // the part after the host: /l/meetup-join/19:meeting_xxx@thread.v2/0?context=...
            string rest = Uri.UnescapeDataString(u.AbsolutePath) + u.Query;
            return "https://teams.microsoft.com/v2/?meetingjoin=true#" + rest;
        }
        return joinUrl;
    }
}
