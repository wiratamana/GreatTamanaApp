using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace GTA.App.Teams;

/// <summary>
/// "Settings" tab: account check, notification / chat / calendar options, local data.
/// Every change is written to hub.Store.State.Settings and saved at once (Store.Commit()).
/// </summary>
internal sealed class SettingsView : UserControl
{
    private readonly TeamsHub _hub;

    private readonly TextBlock _accountName = TeamsTheme.Label("", 14, TeamsTheme.Text, FontWeight.SemiBold);
    private readonly TextBlock _accountMail = TeamsTheme.Label("", 12, TeamsTheme.Muted);
    private readonly TextBlock _accountStatus = TeamsTheme.Label("", 12, TeamsTheme.Muted, wrap: true);
    private readonly Border _accountAvatarHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _pollStatus = TeamsTheme.Label("", 12, TeamsTheme.Muted, wrap: true);
    private readonly TextBlock _dataStatus = TeamsTheme.Label("", 12, TeamsTheme.Muted, wrap: true);
    private Button _checkSignInButton = null!;
    private Button _checkNowButton = null!;
    private bool _selfChecked;

    private TeamsSettings S => _hub.Store.State.Settings;

    public SettingsView(TeamsHub hub)
    {
        _hub = hub;

        var page = new StackPanel
        {
            Spacing = 18,
            MaxWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(32, 26, 32, 32),
        };

        page.Children.Add(TeamsTheme.Label("Settings", 24, TeamsTheme.Text, FontWeight.Bold));
        page.Children.Add(BuildAccountCard());
        page.Children.Add(BuildNotificationsCard());
        page.Children.Add(BuildChatCard());
        page.Children.Add(BuildCalendarCard());
        page.Children.Add(BuildDataCard());

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = page,
        };

        AttachedToVisualTree += (_, _) =>
        {
            _hub.Notifications.StatusChanged += OnPollStatusChanged;
            RefreshPollStatus();
            ShowSelf(_hub.Service.Self);
            if (_hub.Service.Self == null && !_selfChecked) CheckSignIn();
        };
        DetachedFromVisualTree += (_, _) => _hub.Notifications.StatusChanged -= OnPollStatusChanged;
    }

    // ── Cards ────────────────────────────────────────────────────────────────

    private Control BuildAccountCard()
    {
        _accountAvatarHost.Child = TeamsTheme.Avatar("?", 44);
        _checkSignInButton = TeamsTheme.SecondaryButton("Check sign-in", 12);
        _checkSignInButton.Click += (_, _) => CheckSignIn();

        var who = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        who.Children.Add(_accountName);
        who.Children.Add(_accountMail);

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(_accountAvatarHost, 0);
        Grid.SetColumn(who, 1);
        Grid.SetColumn(_checkSignInButton, 2);
        head.Children.Add(_accountAvatarHost);
        head.Children.Add(who);
        head.Children.Add(_checkSignInButton);

        return Section("Account", head, _accountStatus);
    }

    private Control BuildNotificationsCard()
    {
        _checkNowButton = TeamsTheme.SecondaryButton("Check now", 12);
        _checkNowButton.Click += (_, _) => CheckNow();

        return Section("Notifications",
            Row("Check for new notifications", "Runs only while the Teams window is open.",
                Toggle(S.NotificationsEnabled, v => S.NotificationsEnabled = v)),
            Row("Show pop-up cards", "A small card appears for each new notification, also when the window is minimized.",
                Toggle(S.ToastsEnabled, v => S.ToastsEnabled = v)),
            Row("Also check my saved chats", "Looks for new messages in the chats of your list (muted chats are skipped).",
                Toggle(S.ScanSavedRooms, v => S.ScanSavedRooms = v)),
            Row("Check every", "How often Teams is asked for news.",
                Choice(new[] { 30, 60, 120, 300, 600 }, SecondsLabel, S.NotificationPollSeconds, v => S.NotificationPollSeconds = Math.Max(15, v))),
            Row("Pop-up stays for", null,
                Choice(new[] { 4, 8, 15 }, v => $"{v} seconds", S.ToastSeconds, v => S.ToastSeconds = v)),
            Row("Check now", null, _checkNowButton),
            _pollStatus);
    }

    private Control BuildChatCard()
        => Section("Chat",
            Row("Refresh the open chat every", "Only the chat you are looking at is refreshed this often.",
                Choice(new[] { 5, 10, 20, 30 }, v => $"{v} seconds", S.ChatPollSeconds, v => S.ChatPollSeconds = Math.Max(3, v))));

    private Control BuildCalendarCard()
        => Section("Calendar",
            Row("Show weekends", null, Toggle(S.ShowWeekends, v => S.ShowWeekends = v)),
            Row("Day starts at", "First hour in the day and week view.",
                Choice(Enumerable.Range(0, 13).ToArray(), h => $"{h:00}:00", S.DayStartHour, v => S.DayStartHour = v)),
            Row("Day ends at", "Last hour in the day and week view.",
                Choice(Enumerable.Range(13, 12).ToArray(), h => $"{h:00}:00", S.DayEndHour, v => S.DayEndHour = v)));

    private Control BuildDataCard()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GreatTamanaApp", "Teams", "teams_state.json");

        var pathText = new SelectableTextBlock
        {
            Text = path,
            FontSize = 12,
            Foreground = TeamsTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
        };

        Button clear = TeamsTheme.SecondaryButton("Remove all chats from my list", 12);
        UiTheme.StyleButton(clear, TeamsTheme.BgCard, TeamsTheme.Danger,
            hoverBackground: TeamsTheme.BgHover, pressedBackground: TeamsTheme.BgActive, borderBrush: TeamsTheme.Divider);
        clear.Click += async (_, _) => await ClearRoomsAsync();

        var note = TeamsTheme.Label(
            "Only your local list is saved here (chats you added, calendar people, settings). " +
            "Messages stay in Teams. Tokens and passwords are never saved in this file. " +
            "Removing chats here does not delete anything in Teams.",
            12, TeamsTheme.Muted, wrap: true);

        return Section("Local data",
            TeamsTheme.Label("Saved in", 13, TeamsTheme.Text),
            pathText,
            Row("Chat list", "Clears the list of chats on the Chats tab.", clear),
            _dataStatus,
            note);
    }

    // ── Layout helpers ───────────────────────────────────────────────────────

    private static Control Section(string title, params Control[] children)
    {
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(TeamsTheme.Label(title, 15, TeamsTheme.Text, FontWeight.SemiBold));
        stack.Children.Add(new Border { Height = 1, Background = TeamsTheme.Divider });
        foreach (Control c in children) stack.Children.Add(c);
        return TeamsTheme.Card(stack, new Thickness(20, 16, 20, 18));
    }

    private static Control Row(string title, string? hint, Control right)
    {
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(TeamsTheme.Label(title, 13, TeamsTheme.Text, wrap: true));
        if (!string.IsNullOrWhiteSpace(hint))
            left.Children.Add(TeamsTheme.Label(hint!, 11.5, TeamsTheme.Muted, wrap: true));

        right.VerticalAlignment = VerticalAlignment.Center;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.Margin = new Thickness(16, 0, 0, 0);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private ToggleSwitch Toggle(bool value, Action<bool> set)
    {
        var t = new ToggleSwitch
        {
            IsChecked = value,
            OnContent = null,
            OffContent = null,
            Foreground = TeamsTheme.Text,
        };
        t.IsCheckedChanged += (_, _) =>
        {
            set(t.IsChecked == true);
            _hub.Store.Commit();
        };
        return t;
    }

    /// <summary>Drop-down with fixed int choices. A stored value that is not in the list is added so nothing is lost.</summary>
    private ComboBox Choice(int[] values, Func<int, string> label, int current, Action<int> set)
    {
        List<int> options = values.ToList();
        if (!options.Contains(current)) { options.Add(current); options.Sort(); }

        var combo = new ComboBox
        {
            ItemsSource = options.Select(label).ToList(),
            SelectedIndex = options.IndexOf(current),
            MinWidth = 150,
            FontSize = 12.5,
            Padding = new Thickness(12, 7),
            CornerRadius = TeamsTheme.RadiusSmall,
        };
        UiTheme.StyleComboBox(combo, TeamsTheme.BgInput, TeamsTheme.Text, borderBrush: TeamsTheme.Divider);
        combo.SelectionChanged += (_, _) =>
        {
            int i = combo.SelectedIndex;
            if (i < 0 || i >= options.Count) return;
            set(options[i]);
            _hub.Store.Commit();
        };
        return combo;
    }

    private static string SecondsLabel(int seconds)
        => seconds < 60 ? $"{seconds} seconds" : seconds == 60 ? "1 minute" : $"{seconds / 60} minutes";

    // ── Actions ──────────────────────────────────────────────────────────────

    private async void CheckSignIn()
    {
        _selfChecked = true;
        _checkSignInButton.IsEnabled = false;
        _accountStatus.Foreground = TeamsTheme.Muted;
        _accountStatus.Text = "Checking sign-in…";
        try
        {
            SelfInfo me = await _hub.Service.GetSelfAsync();
            ShowSelf(me);
            _accountStatus.Foreground = TeamsTheme.Success;
            _accountStatus.Text = "Signed in.";
        }
        catch (Exception ex)
        {
            _accountStatus.Foreground = TeamsTheme.Danger;
            _accountStatus.Text = "Cannot sign in: " + TeamsService.Describe(ex);
        }
        finally
        {
            _checkSignInButton.IsEnabled = true;
        }
    }

    private void ShowSelf(SelfInfo? me)
    {
        if (me == null) return;
        string name = string.IsNullOrWhiteSpace(me.DisplayName) ? me.UserPrincipalName : me.DisplayName;
        string mail = string.IsNullOrWhiteSpace(me.Mail) ? me.UserPrincipalName : me.Mail;
        _accountName.Text = name;
        _accountMail.Text = mail;
        _accountAvatarHost.Child = TeamsTheme.Avatar(name, 44);
    }

    private async void CheckNow()
    {
        _checkNowButton.IsEnabled = false;
        try
        {
            await _hub.Notifications.PollNowAsync();
        }
        catch (Exception ex)
        {
            _pollStatus.Foreground = TeamsTheme.Danger;
            _pollStatus.Text = "Check failed: " + TeamsService.Describe(ex);
            _checkNowButton.IsEnabled = true;
            return;
        }
        _checkNowButton.IsEnabled = true;
        RefreshPollStatus();
    }

    private void OnPollStatusChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) RefreshPollStatus();
        else Dispatcher.UIThread.Post(RefreshPollStatus);
    }

    private void RefreshPollStatus()
    {
        NotificationPoller poller = _hub.Notifications;
        if (poller.LastError != null)
        {
            _pollStatus.Foreground = TeamsTheme.Danger;
            _pollStatus.Text = "Last check failed: " + poller.LastError;
        }
        else if (poller.IsPolling)
        {
            _pollStatus.Foreground = TeamsTheme.Warn;
            _pollStatus.Text = "Checking now…";
        }
        else if (poller.LastPollUtc != null)
        {
            _pollStatus.Foreground = TeamsTheme.Muted;
            _pollStatus.Text = "Last check: " + poller.LastPollUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        else
        {
            _pollStatus.Foreground = TeamsTheme.Muted;
            _pollStatus.Text = "No check has run yet.";
        }
    }

    private async Task ClearRoomsAsync()
    {
        int count = _hub.Store.State.Rooms.Count;
        if (count == 0)
        {
            _dataStatus.Text = "The chat list is already empty.";
            return;
        }

        bool yes = await ConfirmDialog.ShowAsync(_hub.Window, "Remove all chats?",
            $"{count} chat(s) will be removed from your list on this PC. Nothing is deleted in Teams. You can add the chats again at any time.",
            "Remove all");
        if (!yes) return;

        _hub.Store.State.Rooms.Clear();
        _hub.Store.State.Window.LastRoomId = null;
        _hub.Store.Commit();
        _dataStatus.Text = $"Removed {count} chat(s) from the list.";
    }

    // ── Small dark confirm dialog ────────────────────────────────────────────

    private sealed class ConfirmDialog : Window
    {
        private ConfirmDialog(string title, string message, string okLabel)
        {
            Title = title;
            Width = 440;
            SizeToContent = SizeToContent.Height;
            CanResize = false;
            ShowInTaskbar = false;
            RequestedThemeVariant = ThemeVariant.Dark;
            Background = TeamsTheme.BgWindow;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            Button cancel = TeamsTheme.SecondaryButton("Cancel", 12);
            cancel.Click += (_, _) => Close(false);

            Button ok = TeamsTheme.PrimaryButton(okLabel, 12);
            UiTheme.StyleButton(ok, TeamsTheme.Danger, Brushes.White);
            ok.Click += (_, _) => Close(true);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8,
                Margin = new Thickness(0, 10, 0, 0),
            };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);

            var stack = new StackPanel { Margin = new Thickness(24, 22, 24, 20), Spacing = 10 };
            stack.Children.Add(TeamsTheme.Label(title, 17, TeamsTheme.Text, FontWeight.SemiBold));
            stack.Children.Add(TeamsTheme.Label(message, 12.5, TeamsTheme.Muted, wrap: true));
            stack.Children.Add(buttons);
            Content = stack;

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { e.Handled = true; Close(false); }
            };
        }

        public static async Task<bool> ShowAsync(Window owner, string title, string message, string okLabel)
        {
            var dlg = new ConfirmDialog(title, message, okLabel);
            try
            {
                return await dlg.ShowDialog<bool>(owner);
            }
            catch
            {
                return false;
            }
        }
    }
}
