using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using GTA.Core;

namespace GTA.App.Teams;

/// <summary>
/// The Teams sub-window: nav rail on the left (Chats / Activity / Calendar / Settings) and one view on the right.
/// Owns the <see cref="TeamsHub"/>, wires the navigation handlers, starts the notification poller while the window is
/// open and shows toasts. Closing the window stops everything (notifications only run while this window is open).
/// </summary>
internal sealed class TeamsWindow : Window
{
    private const string TabChats = "Chats";
    private const string TabActivity = "Activity";
    private const string TabCalendar = "Calendar";
    private const string TabSettings = "Settings";
    private static readonly string[] TabOrder = { TabChats, TabActivity, TabCalendar, TabSettings };

    private readonly TeamsHub _hub;
    private readonly NavRail _rail = new();
    private readonly Grid _viewHost = new();
    private readonly Dictionary<string, Control> _views = new();

    private StackPanel _toastOverlay = null!;
    private ToastHost _toast = null!;
    private Border _banner = null!;
    private TextBlock _bannerText = null!;

    private string _tab = "";
    private string _activatedTab = "";
    private bool _closed;

    public TeamsWindow()
    {
        _hub = new TeamsHub(this);

        Title = "Teams";
        RequestedThemeVariant = ThemeVariant.Dark;
        Background = TeamsTheme.BgWindow;
        MinWidth = 860;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ApplySavedSize(_hub.Store.State.Window);

        // Wire the hub BEFORE any view exists, so a view can already call hub.OpenChat in its constructor.
        _hub.OpenChatHandler = OnOpenChat;
        _hub.OpenCalendarHandler = OnOpenCalendar;
        _hub.ToastHandler = (title, text, onClick) => _toast.Show(title, text, onClick);

        BuildLayout();
        _toast = new ToastHost(this, _hub, _toastOverlay);

        _rail.TabSelected += tab => SelectTab(tab);
        _rail.Select(NormalizeTab(_hub.Store.State.Window.Tab));

        _hub.Store.Changed += OnStoreChanged;
        _hub.Notifications.ItemsChanged += OnItemsChanged;
        _hub.Notifications.StatusChanged += OnStatusChanged;
        _hub.Notifications.NewItem += OnNewItem;

        Activated += (_, _) => _hub.IsWindowActive = true;
        Deactivated += (_, _) => _hub.IsWindowActive = false;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Opened += OnOpened;

        RefreshBadges();
        RefreshStatus();
    }

    // ── Layout ───────────────────────────────────────────────────────────────

    private void BuildLayout()
    {
        _bannerText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = TeamsTheme.Text,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button retry = TeamsTheme.SecondaryButton("Retry", 12);
        retry.Padding = new Thickness(12, 5);
        retry.Click += (_, _) =>
        {
            HideBanner();
            RunSafe(LoadSelfAsync);
            RunSafe(() => _hub.Notifications.PollNowAsync());
        };
        Button dismiss = TeamsTheme.GhostButton("✕", "Dismiss", 12, new Thickness(8, 4));
        dismiss.Click += (_, _) => HideBanner();

        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        Grid.SetColumn(_bannerText, 0);
        Grid.SetColumn(retry, 1);
        Grid.SetColumn(dismiss, 2);
        retry.Margin = new Thickness(10, 0, 4, 0);
        bannerGrid.Children.Add(_bannerText);
        bannerGrid.Children.Add(retry);
        bannerGrid.Children.Add(dismiss);

        _banner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(46, 224, 96, 96)),
            BorderBrush = TeamsTheme.Danger,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 8),
            Margin = new Thickness(16, 12, 16, 0),
            IsVisible = false,
            Child = bannerGrid,
        };

        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(_banner, 0);
        Grid.SetRow(_viewHost, 1);
        content.Children.Add(_banner);
        content.Children.Add(_viewHost);

        _toastOverlay = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 18, 18),
        };

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions($"{NavRail.RailWidth},*") };
        Grid.SetColumn(_rail, 0);
        Grid.SetColumn(content, 1);
        Grid.SetColumn(_toastOverlay, 0);
        Grid.SetColumnSpan(_toastOverlay, 2);
        root.Children.Add(_rail);
        root.Children.Add(content);
        root.Children.Add(_toastOverlay);
        Content = root;
    }

    private void ApplySavedSize(TeamsWindowState ws)
    {
        double w = Math.Max(860, ws.Width);
        double h = Math.Max(560, ws.Height);
        try
        {
            Screen? primary = Screens?.Primary;
            if (primary != null)
            {
                double scale = primary.Scaling <= 0 ? 1.0 : primary.Scaling;
                w = Math.Min(w, Math.Max(860, primary.WorkingArea.Width / scale));
                h = Math.Min(h, Math.Max(560, primary.WorkingArea.Height / scale));
            }
        }
        catch
        {
            // keep the saved size
        }
        Width = w;
        Height = h;
    }

    // ── Tabs ─────────────────────────────────────────────────────────────────

    private static string NormalizeTab(string? tab)
        => TabOrder.FirstOrDefault(t => string.Equals(t, tab, StringComparison.OrdinalIgnoreCase)) ?? TabChats;

    private Control EnsureView(string tab)
    {
        if (_views.TryGetValue(tab, out Control? existing)) return existing;

        Control view;
        try
        {
            view = tab switch
            {
                TabChats => new ChatsView(_hub),
                TabActivity => new NotificationsView(_hub),
                TabCalendar => new CalendarView(_hub),
                _ => new SettingsView(_hub),
            };
        }
        catch (Exception ex)
        {
            LogError($"Teams view '{tab}' failed to build", ex);
            view = new Border
            {
                Child = TeamsTheme.EmptyState("⚠", $"The {tab} view could not be created", TeamsService.Describe(ex)),
            };
        }

        view.IsVisible = false;
        _views[tab] = view;
        _viewHost.Children.Add(view);
        return view;
    }

    private void SelectTab(string requested)
    {
        if (_closed) return;
        string tab = NormalizeTab(requested);
        bool changed = tab != _tab;

        if (changed && _activatedTab.Length > 0)
        {
            DeactivateView(_activatedTab);
            _activatedTab = "";
        }

        _tab = tab;
        Control view = EnsureView(tab);
        foreach (KeyValuePair<string, Control> kv in _views)
            kv.Value.IsVisible = kv.Key == tab;
        view.IsVisible = true;
        _rail.Select(tab);

        if (_activatedTab != tab)
        {
            _activatedTab = tab;
            ActivateView(tab);
        }

        if (changed && !string.Equals(_hub.Store.State.Window.Tab, tab, StringComparison.Ordinal))
        {
            _hub.Store.State.Window.Tab = tab;
            _hub.Store.Save();
        }
    }

    private void ActivateView(string tab)
    {
        try
        {
            if (!_views.TryGetValue(tab, out Control? view)) return;
            if (view is ChatsView chats) chats.OnActivated();
            else if (view is CalendarView calendar) calendar.OnActivated();
        }
        catch (Exception ex) { LogError($"Activating '{tab}' failed", ex); }
    }

    private void DeactivateView(string tab)
    {
        try
        {
            if (!_views.TryGetValue(tab, out Control? view)) return;
            if (view is ChatsView chats) chats.OnDeactivated();
            else if (view is CalendarView calendar) calendar.OnDeactivated();
        }
        catch (Exception ex) { LogError($"Deactivating '{tab}' failed", ex); }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control) return;
        int index = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0,
            Key.D2 or Key.NumPad2 => 1,
            Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3,
            _ => -1,
        };
        if (index < 0) return;
        e.Handled = true;
        SelectTab(TabOrder[index]);
    }

    // ── Hub handlers ─────────────────────────────────────────────────────────

    private void BringToFront()
    {
        try
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
        catch (Exception ex) { LogError("Bring to front failed", ex); }
    }

    private void OnOpenChat(string roomId, string? name, string? kind, string? messageId)
    {
        if (_closed) return;
        BringToFront();
        SelectTab(TabChats);
        try
        {
            if (EnsureView(TabChats) is ChatsView chats) chats.OpenRoom(roomId, name, kind, messageId);
        }
        catch (Exception ex) { LogError("OpenRoom failed", ex); }
    }

    private void OnOpenCalendar(string? email)
    {
        if (_closed) return;
        BringToFront();
        SelectTab(TabCalendar);
        try
        {
            if (EnsureView(TabCalendar) is CalendarView calendar) calendar.ShowPerson(email);
        }
        catch (Exception ex) { LogError("ShowPerson failed", ex); }
    }

    private void OnNewItem(NotificationItem item)
    {
        OnUi(() =>
        {
            if (_closed) return;
            TeamsSettings settings = _hub.Store.State.Settings;
            if (!settings.NotificationsEnabled || !settings.ToastsEnabled) return;

            // A message of the chat that is open and in front is already visible: no toast.
            if (_hub.IsWindowActive && item.Kind == "message" && !string.IsNullOrEmpty(item.RoomId) &&
                string.Equals(item.RoomId, _hub.ActiveRoomId, StringComparison.OrdinalIgnoreCase))
                return;

            string title = string.IsNullOrWhiteSpace(item.Title) ? "Teams" : item.Title;
            string text = item.Preview ?? "";
            // Put the room name in front of the text, unless the title already says it ("Name in Room").
            if (!string.IsNullOrWhiteSpace(item.RoomName) &&
                title.IndexOf(item.RoomName, StringComparison.OrdinalIgnoreCase) < 0)
                text = string.IsNullOrWhiteSpace(text) ? item.RoomName : $"{item.RoomName}: {text}";

            _toast.Show(title, text, () =>
            {
                BringToFront();
                _hub.Notifications.MarkRead(item);
                if (!string.IsNullOrEmpty(item.RoomId))
                    _hub.OpenChat(item.RoomId, item.RoomName, NotificationPoller.GuessKind(item.RoomId), item.MessageId);
                else
                    _hub.OpenCalendar();
            });
        });
    }

    // ── Open / close ─────────────────────────────────────────────────────────

    private void OnOpened(object? sender, EventArgs e)
    {
        _hub.IsWindowActive = IsActive;
        SelectTab(NormalizeTab(_hub.Store.State.Window.Tab));

        try { _hub.Notifications.Start(); }
        catch (Exception ex) { LogError("Starting the notification poller failed", ex); }

        RunSafe(LoadSelfAsync);
    }

    private async Task LoadSelfAsync()
    {
        try
        {
            SelfInfo me = await _hub.Service.GetSelfAsync();
            if (_closed) return;
            string name = string.IsNullOrWhiteSpace(me.DisplayName) ? me.UserPrincipalName : me.DisplayName;
            string mail = string.IsNullOrWhiteSpace(me.Mail) ? me.UserPrincipalName : me.Mail;
            _rail.SetSelf(name, string.IsNullOrWhiteSpace(mail) ? name : $"{name}\n{mail}");
            HideBanner();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            string msg = TeamsService.Describe(ex);
            _rail.SetSelf(null, "Not signed in: " + msg);
            ShowBanner("Cannot sign in to Teams: " + msg);
        }
    }

    private void ShowBanner(string text)
    {
        _bannerText.Text = text;
        _banner.IsVisible = true;
    }

    private void HideBanner() => _banner.IsVisible = false;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveWindowState();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Cleanup();
        base.OnClosed(e);
    }

    private void SaveWindowState()
    {
        try
        {
            if (WindowState == WindowState.Normal && ClientSize.Width > 100 && ClientSize.Height > 100)
            {
                _hub.Store.State.Window.Width = ClientSize.Width;
                _hub.Store.State.Window.Height = ClientSize.Height;
            }
            _hub.Store.State.Window.Tab = _tab.Length > 0 ? _tab : _hub.Store.State.Window.Tab;
            _hub.Store.Save();
        }
        catch (Exception ex) { LogError("Saving the window state failed", ex); }
    }

    private void Cleanup()
    {
        if (_closed) return;
        _closed = true;

        _hub.Store.Changed -= OnStoreChanged;
        _hub.Notifications.ItemsChanged -= OnItemsChanged;
        _hub.Notifications.StatusChanged -= OnStatusChanged;
        _hub.Notifications.NewItem -= OnNewItem;

        try { _hub.Notifications.Stop(); } catch (Exception ex) { LogError("Stopping the poller failed", ex); }
        if (_activatedTab.Length > 0) DeactivateView(_activatedTab);
        try { _toast.CloseAll(); } catch { }

        _hub.IsWindowActive = false;
        _hub.ActiveRoomId = null;
        _hub.OpenChatHandler = null;
        _hub.OpenCalendarHandler = null;
        _hub.ToastHandler = null;

        try { _hub.Store.Save(); } catch { }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Called during the base constructor too (then _hub is still null).
        if (change.Property == WindowStateProperty && _hub != null && WindowState == WindowState.Minimized)
            _hub.IsWindowActive = false;
    }

    // ── Badges / status ──────────────────────────────────────────────────────

    private void OnStoreChanged() => OnUi(RefreshBadges);
    private void OnItemsChanged() => OnUi(RefreshBadges);
    private void OnStatusChanged() => OnUi(RefreshStatus);

    private void RefreshBadges()
    {
        if (_closed) return;
        int chats = _hub.Store.TotalUnread;
        int activity = _hub.Notifications.UnreadCount;
        _rail.SetBadge(TabChats, chats);
        _rail.SetBadge(TabActivity, activity);
        int total = chats + activity;
        Title = total > 0 ? $"Teams ({total})" : "Teams";
    }

    private void RefreshStatus()
    {
        if (_closed) return;
        NotificationPoller poller = _hub.Notifications;
        if (!_hub.Store.State.Settings.NotificationsEnabled)
            _rail.SetStatus(TeamsTheme.Muted, "Notifications are turned off (Settings)");
        else if (poller.LastError != null)
            _rail.SetStatus(TeamsTheme.Danger, "Last check failed: " + poller.LastError);
        else if (poller.IsPolling)
            _rail.SetStatus(TeamsTheme.Warn, "Checking for new messages…");
        else if (poller.LastPollUtc != null)
            _rail.SetStatus(TeamsTheme.Success, "Connected. Last check: " + poller.LastPollUtc.Value.ToLocalTime().ToString("HH:mm:ss"));
        else
            _rail.SetStatus(TeamsTheme.Muted, "Waiting for the first check");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    /// <summary>Runs an async job and swallows its exception (the job must show its own errors).</summary>
    private static async void RunSafe(Func<Task> job)
    {
        try { await job(); }
        catch (Exception ex) { LogError("Background job failed", ex); }
    }

    private static void LogError(string what, Exception ex)
    {
        try { SessionFileLogger.LogException("[Teams] " + what, ex); }
        catch { }
    }
}
