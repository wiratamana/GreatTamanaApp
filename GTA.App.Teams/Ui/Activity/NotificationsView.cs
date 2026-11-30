using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace GTA.App.Teams;

/// <summary>
/// "Activity" tab: the list of notifications collected by <see cref="NotificationPoller"/>.
/// Clicking an entry opens (or creates) the chat it is about.
/// </summary>
internal sealed class NotificationsView : UserControl
{
    private enum Filter { All, Unread, Mentions, Messages }

    private readonly TeamsHub _hub;
    private readonly NotificationPoller _poller;

    private readonly TextBlock _subtitle;
    private readonly Button _markAllButton;
    private readonly Button _refreshButton;
    private readonly Border _errorBanner;
    private readonly TextBlock _errorText;
    private readonly StackPanel _list;
    private readonly List<(Button Button, Filter Filter)> _chips = new();

    private Filter _filter = Filter.All;
    private bool _subscribed;
    private bool _rebuildPending;

    public NotificationsView(TeamsHub hub)
    {
        _hub = hub;
        _poller = hub.Notifications;

        // ── Header ───────────────────────────────────────────────────────────
        var title = TeamsTheme.Label("Activity", 22, TeamsTheme.Text, FontWeight.Bold);
        _subtitle = TeamsTheme.Label("", 12, TeamsTheme.Muted);

        _markAllButton = TeamsTheme.SecondaryButton("Mark all read", 12);
        _markAllButton.Click += (_, _) => _poller.MarkAllRead();

        _refreshButton = TeamsTheme.IconButton("⟳", "Check now");
        _refreshButton.Click += (_, _) => _ = RefreshAsync();

        var titleBlock = new StackPanel { Spacing = 2, Children = { title, _subtitle } };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _markAllButton, _refreshButton },
        };

        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        headerRow.Children.Add(titleBlock);
        Grid.SetColumn(actions, 1);
        headerRow.Children.Add(actions);

        // Error banner (hidden when there is no error).
        _errorText = new TextBlock
        {
            FontSize = 12,
            Foreground = TeamsTheme.Text,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button retry = TeamsTheme.SecondaryButton("Retry", 12);
        retry.Click += (_, _) => _ = RefreshAsync();
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        bannerGrid.Children.Add(_errorText);
        Grid.SetColumn(retry, 1);
        retry.Margin = new Thickness(12, 0, 0, 0);
        bannerGrid.Children.Add(retry);
        _errorBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(40, 224, 96, 96)),
            BorderBrush = TeamsTheme.Danger,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10),
            IsVisible = false,
            Child = bannerGrid,
        };

        // Filter chips.
        var chipRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        AddChip(chipRow, "All", Filter.All);
        AddChip(chipRow, "Unread", Filter.Unread);
        AddChip(chipRow, "Mentions", Filter.Mentions);
        AddChip(chipRow, "Messages", Filter.Messages);
        RestyleChips();

        var header = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(0, 0, 0, 8),
            Children = { headerRow, _errorBanner, chipRow },
        };

        // ── List ─────────────────────────────────────────────────────────────
        _list = new StackPanel { Spacing = 4 };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border { Padding = new Thickness(0, 0, 8, 24), Child = _list },
        };

        var headerHost = new Border
        {
            Padding = new Thickness(28, 22, 28, 6),
            Child = new Border { MaxWidth = 900, Child = header },
        };

        var listHost = new Border
        {
            Padding = new Thickness(20, 0, 12, 0),
            Child = new Border { MaxWidth = 900, Child = scroll },
        };

        var root = new Grid { Background = TeamsTheme.BgWindow, RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(headerHost);
        Grid.SetRow(listHost, 1);
        root.Children.Add(listHost);
        Content = root;

        AttachedToVisualTree += (_, _) => Subscribe();
        DetachedFromVisualTree += (_, _) => Unsubscribe();

        UpdateHeader();
        RebuildList();
    }

    // ── Events ───────────────────────────────────────────────────────────────

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        _poller.ItemsChanged += OnItemsChanged;
        _poller.StatusChanged += OnStatusChanged;
        UpdateHeader();
        RebuildList();
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _poller.ItemsChanged -= OnItemsChanged;
        _poller.StatusChanged -= OnStatusChanged;
    }

    private void OnStatusChanged() => UpdateHeader();

    /// <summary>Several changes in a row (for example mark-all-read) rebuild the list only once.</summary>
    private void OnItemsChanged()
    {
        UpdateHeader();
        if (_rebuildPending) return;
        _rebuildPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildPending = false;
            if (_subscribed) RebuildList();
        }, DispatcherPriority.Background);
    }

    private async Task RefreshAsync()
    {
        try
        {
            await _poller.PollNowAsync();
        }
        catch (Exception ex)
        {
            _errorText.Text = TeamsService.Describe(ex);
            _errorBanner.IsVisible = true;
        }
    }

    // ── Header ───────────────────────────────────────────────────────────────

    private void UpdateHeader()
    {
        string text;
        if (_poller.IsPolling) text = "Checking…";
        else if (_poller.LastPollUtc is DateTimeOffset last) text = $"Last checked {last.ToLocalTime():HH:mm}";
        else text = "Not checked yet";

        int unread = _poller.UnreadCount;
        if (unread > 0) text += $"  ·  {unread} unread";
        _subtitle.Text = text;

        _refreshButton.IsEnabled = !_poller.IsPolling;
        _markAllButton.IsEnabled = unread > 0;

        string? error = _poller.LastError;
        _errorBanner.IsVisible = error != null;
        if (error != null) _errorText.Text = "Could not check Teams: " + error;
    }

    private void AddChip(Panel parent, string text, Filter filter)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(14, 6),
            CornerRadius = TeamsTheme.RadiusPill,
        };
        b.Click += (_, _) =>
        {
            _filter = filter;
            RestyleChips();
            RebuildList();
        };
        _chips.Add((b, filter));
        parent.Children.Add(b);
    }

    private void RestyleChips()
    {
        foreach ((Button button, Filter filter) in _chips)
        {
            if (filter == _filter)
                UiTheme.StyleButton(button, TeamsTheme.Accent, Brushes.White);
            else
                UiTheme.StyleButton(button, TeamsTheme.BgCard, TeamsTheme.Text,
                    hoverBackground: TeamsTheme.BgHover, pressedBackground: TeamsTheme.BgActive, borderBrush: TeamsTheme.Divider);
        }
    }

    // ── List ─────────────────────────────────────────────────────────────────

    private bool Passes(NotificationItem item) => _filter switch
    {
        Filter.Unread => !item.IsRead,
        Filter.Mentions => item.Kind == "mention",
        Filter.Messages => item.Kind == "message",
        _ => true,
    };

    private void RebuildList()
    {
        _list.Children.Clear();

        List<NotificationItem> items = _poller.Items.Where(Passes).ToList();
        if (items.Count == 0)
        {
            string hint = _filter == Filter.All
                ? "New mentions, replies and messages of your saved rooms show up here while this window is open."
                : "Nothing matches this filter.";
            var empty = TeamsTheme.EmptyState("🔔", "You're all caught up", hint);
            empty.Margin = new Thickness(0, 80, 0, 0);
            _list.Children.Add(empty);
            return;
        }

        DateTime? currentDay = null;
        foreach (NotificationItem item in items)
        {
            DateTime day = item.TimeUtc.ToLocalTime().Date;
            if (currentDay != day)
            {
                currentDay = day;
                var dayLabel = TeamsTheme.Label(TeamsTheme.DayLabel(day).ToUpperInvariant(), 11, TeamsTheme.Muted, FontWeight.SemiBold);
                dayLabel.Margin = new Thickness(6, _list.Children.Count == 0 ? 6 : 16, 0, 4);
                _list.Children.Add(dayLabel);
            }
            _list.Children.Add(BuildRow(item));
        }
    }

    private static (string Glyph, Color Color) KindStyle(string kind) => kind switch
    {
        "mention" => ("@", Color.FromRgb(88, 101, 242)),
        "reply" => ("↩", Color.FromRgb(59, 167, 217)),
        "reaction" => ("♥", Color.FromRgb(224, 96, 126)),
        "message" => ("💬", Color.FromRgb(67, 181, 129)),
        "meeting" => ("📅", Color.FromRgb(229, 162, 60)),
        _ => ("●", Color.FromRgb(130, 130, 155)),
    };

    private Control BuildRow(NotificationItem item)
    {
        (string glyph, Color kindColor) = KindStyle(item.Kind);

        // Avatar with a small kind badge in the corner.
        string avatarName = item.SenderName.Length > 0 ? item.SenderName : item.RoomName;
        var avatarHost = new Grid { Width = 44, Height = 44, VerticalAlignment = VerticalAlignment.Top };
        Control avatar = TeamsTheme.Avatar(avatarName, 40, item.SenderId.Length > 0 ? item.SenderId : avatarName);
        avatar.HorizontalAlignment = HorizontalAlignment.Left;
        avatar.VerticalAlignment = VerticalAlignment.Top;
        avatarHost.Children.Add(avatar);
        avatarHost.Children.Add(new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(kindColor),
            BorderBrush = TeamsTheme.BgWindow,
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = 9,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });

        // Text column.
        var titleText = TeamsTheme.Label(item.Title, 13.5, item.IsRead ? TeamsTheme.Muted : TeamsTheme.Text,
            item.IsRead ? FontWeight.Normal : FontWeight.SemiBold);
        var roomText = TeamsTheme.Label(item.RoomName, 11.5, TeamsTheme.Muted);
        var textColumn = new StackPanel { Spacing = 2, Margin = new Thickness(12, 0, 12, 0), Children = { titleText, roomText } };
        if (item.Preview.Length > 0)
        {
            textColumn.Children.Add(new TextBlock
            {
                Text = item.Preview,
                FontSize = 12.5,
                Foreground = item.IsRead ? TeamsTheme.Muted : TeamsTheme.Text,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 2,
                Margin = new Thickness(0, 3, 0, 0),
            });
        }

        // Time + unread dot.
        var timeColumn = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Children = { TeamsTheme.Label(TeamsTheme.RelativeTime(item.TimeUtc), 11, TeamsTheme.Muted) },
        };
        if (!item.IsRead)
        {
            timeColumn.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Background = TeamsTheme.Accent,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(avatarHost);
        Grid.SetColumn(textColumn, 1);
        grid.Children.Add(textColumn);
        Grid.SetColumn(timeColumn, 2);
        grid.Children.Add(timeColumn);

        IBrush restBackground = item.IsRead
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb(22, 88, 101, 242));

        var row = new Border
        {
            Background = restBackground,
            CornerRadius = TeamsTheme.RadiusCard,
            Padding = new Thickness(12, 10),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid,
        };
        row.PointerEntered += (_, _) => row.Background = TeamsTheme.BgHover;
        row.PointerExited += (_, _) => row.Background = restBackground;
        row.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            e.Handled = true;
            OpenItem(item);
        };
        row.ContextMenu = BuildMenu(item);
        return row;
    }

    private ContextMenu BuildMenu(NotificationItem item)
    {
        var menu = new ContextMenu { Background = TeamsTheme.BgCard, Foreground = TeamsTheme.Text };

        var markRead = new MenuItem { Header = "Mark as read", IsEnabled = !item.IsRead };
        markRead.Click += (_, _) => _poller.MarkRead(item);
        menu.Items.Add(markRead);

        var open = new MenuItem { Header = item.RoomId.Length > 0 ? "Open chat" : "Open calendar" };
        open.Click += (_, _) => OpenItem(item);
        menu.Items.Add(open);

        var copy = new MenuItem { Header = "Copy text" };
        copy.Click += async (_, _) => await CopyAsync(item.Preview.Length > 0 ? item.Preview : item.Title);
        menu.Items.Add(copy);

        return menu;
    }

    private async Task CopyAsync(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
#pragma warning disable CS0618 // SetTextAsync is the simple text API of Avalonia 11
                await clipboard.SetTextAsync(text);
#pragma warning restore CS0618
            }
        }
        catch
        {
            // Clipboard can be locked by another app; nothing useful to show.
        }
    }

    /// <summary>Marks the item read and opens the chat (new entry or existing one); meeting updates open the calendar.</summary>
    private void OpenItem(NotificationItem item)
    {
        _poller.MarkRead(item);
        if (item.RoomId.Length > 0)
            _hub.OpenChat(item.RoomId, item.RoomName, NotificationPoller.GuessKind(item.RoomId), item.MessageId);
        else
            _hub.OpenCalendar();
    }
}
