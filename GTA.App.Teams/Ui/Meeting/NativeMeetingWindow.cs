using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using GTA.Core;
using GTA.Tools.Impl.Teams;
using GTA.Tools.Impl.Teams.Native;

namespace GTA.App.Teams;

/// <summary>
/// "Join without web view". NO web view, so it uses almost no memory - but it can NOT carry sound or video yet
/// (the native media stack is not built, see NATIVE.md). So this window does NOT join the call and says so, loudly:
/// a client without media is invisible to the other people (tested: the roster stays empty) and would only start the meeting for nothing.
/// What it does today: follow and answer the MEETING CHAT live (same chat service as the Chats tab), and offer one click to open the real meeting with the web view.
/// </summary>
internal sealed class NativeMeetingWindow : Window
{
    private static NativeMeetingWindow? _current;

    private readonly string _subject;
    private readonly string _joinUrl;
    private readonly string _threadId;
    private readonly TeamsService _service = new();
    private readonly TextBlock _status;
    private readonly StackPanel _messages = new() { Spacing = 8 };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _input;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(5) };
    private string _lastKey = "";
    private bool _busy;

    private NativeMeetingWindow(string subject, string joinUrl, string threadId)
    {
        _subject = subject;
        _joinUrl = joinUrl;
        _threadId = threadId;

        Title = "Meeting chat – " + (string.IsNullOrWhiteSpace(subject) ? "Teams" : subject);
        Width = 520;
        Height = 700;
        MinWidth = 360;
        MinHeight = 400;
        Background = TeamsTheme.BgWindow;
        RequestedThemeVariant = ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // warning banner: be honest about what this is
        var banner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(60, 230, 190, 80)),
            BorderBrush = TeamsTheme.Warn,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10),
            Child = TeamsTheme.Label(
                "Text only. This window does NOT join the call: there is no sound and no video, and other people do not see you in the meeting. " +
                "It follows the meeting chat without a web view (very low memory). To attend, use “Open meeting with web view”.",
                12, TeamsTheme.Text, wrap: true),
        };

        var title = TeamsTheme.Label(string.IsNullOrWhiteSpace(subject) ? "Teams meeting" : subject, 15, TeamsTheme.Text, FontWeight.SemiBold, wrap: true);
        _status = TeamsTheme.Label("Loading chat…", 12, TeamsTheme.Muted);

        var openWeb = TeamsTheme.PrimaryButton("Open meeting with web view", 12);
        openWeb.Click += (_, _) =>
        {
            MeetingWindow.Join(_subject, _joinUrl);
            Close();
        };
        var close = TeamsTheme.SecondaryButton("Close", 12);
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(openWeb);
        buttons.Children.Add(close);

        var head = new StackPanel { Spacing = 6, Margin = new Thickness(14, 12, 14, 8) };
        head.Children.Add(title);
        head.Children.Add(_status);
        head.Children.Add(buttons);

        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border { Padding = new Thickness(14, 6), Child = _messages },
        };

        _input = new TextBox
        {
            Watermark = "Message to the meeting chat (Enter = send)",
            AcceptsReturn = false,
            Background = TeamsTheme.BgInput,
            Foreground = TeamsTheme.Text,
            BorderBrush = TeamsTheme.Divider,
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(10, 8),
            FontSize = 13,
        };
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                _ = SendAsync();
            }
        };
        var send = TeamsTheme.PrimaryButton("Send", 12);
        send.Click += (_, _) => _ = SendAsync();
        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(14, 8, 14, 12) };
        inputRow.Children.Add(_input);
        Grid.SetColumn(send, 1);
        send.Margin = new Thickness(8, 0, 0, 0);
        inputRow.Children.Add(send);

        var root = new DockPanel();
        DockPanel.SetDock(banner, Dock.Top);
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(inputRow, Dock.Bottom);
        root.Children.Add(banner);
        root.Children.Add(head);
        root.Children.Add(inputRow);
        root.Children.Add(_scroll);
        Content = root;

        _poll.Tick += (_, _) => _ = RefreshAsync();
        Opened += (_, _) =>
        {
            _ = RefreshAsync();
            _poll.Start();
        };
        Closed += (_, _) =>
        {
            _poll.Stop();
            if (ReferenceEquals(_current, this)) _current = null;
        };
    }

    /// <summary>True when the join link has a meeting chat we can follow.</summary>
    public static bool CanOpen(string? joinUrl) => NativeMeeting.FromJoinLink(joinUrl) != null;

    /// <summary>Opens the text-only window. Never throws.</summary>
    public static void Open(string subject, string joinUrl)
    {
        try
        {
            NativeMeeting? m = NativeMeeting.FromJoinLink(joinUrl);
            if (m == null) return;
            if (_current != null)
            {
                if (_current.WindowState == WindowState.Minimized) _current.WindowState = WindowState.Normal;
                _current.Activate();
                return;
            }
            SessionFileLogger.Log($"[MEETING] text-only window (no web view) for \"{subject}\"");
            var w = new NativeMeetingWindow(subject, joinUrl, m.ThreadId);
            _current = w;
            w.Show();
        }
        catch (Exception ex)
        {
            _current = null;
            SessionFileLogger.LogException("[MEETING] could not open the text-only window", ex);
        }
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            List<TeamsMessage> list = await _service.GetMessagesAsync(_threadId, null, null, 60);
            string key = list.Count + "|" + (list.Count > 0 ? list[^1].Id : "");
            if (key != _lastKey)
            {
                bool atBottom = _scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - 24;
                _lastKey = key;
                Render(list);
                if (atBottom || _messages.Children.Count == list.Count) Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
            }
            SetStatus(list.Count == 0 ? "No messages yet. This chat is checked every 5 s." : $"{list.Count} messages. Checked every 5 s.", false);
        }
        catch (Exception ex)
        {
            SetStatus("Chat could not be read: " + TeamsService.Describe(ex), true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Render(List<TeamsMessage> list)
    {
        _messages.Children.Clear();
        foreach (TeamsMessage m in list)
        {
            var box = new StackPanel { Spacing = 2 };
            var who = TeamsTheme.Label($"{m.TimeUtc.ToLocalTime():HH:mm}  {(string.IsNullOrWhiteSpace(m.SenderName) ? "(system)" : m.SenderName)}", 11, TeamsTheme.Muted);
            box.Children.Add(who);
            string text = string.IsNullOrWhiteSpace(m.Text) ? "(no text)" : m.Text;
            box.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = TeamsTheme.Text });
            _messages.Children.Add(TeamsTheme.Card(box, new Thickness(10, 8), TeamsTheme.BgCard));
        }
    }

    private async Task SendAsync()
    {
        string text = _input.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        _input.IsEnabled = false;
        try
        {
            await _service.SendAsync(_threadId, text);
            _input.Text = "";
            _lastKey = "";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Message was not sent: " + TeamsService.Describe(ex), true);
        }
        finally
        {
            _input.IsEnabled = true;
            _input.Focus();
        }
    }

    private void SetStatus(string text, bool warn)
    {
        _status.Text = text;
        _status.Foreground = warn ? TeamsTheme.Danger : TeamsTheme.Muted;
    }
}
