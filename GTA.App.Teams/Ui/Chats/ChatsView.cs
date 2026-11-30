using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>Avatars and labels for rooms (shared by the room list, the chat header and the add-room dialog).</summary>
internal static class RoomVisuals
{
    public static Control Avatar(string kind, string name, double size = 40)
    {
        string? glyph = kind switch
        {
            "group" => "👥",
            "channel" => "#",
            "meeting" => "🗓",
            "self" => "📝",
            _ => null,
        };
        if (glyph == null) return TeamsTheme.Avatar(name, size);

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.3),
            Background = kind == "self" ? TeamsTheme.Accent : new SolidColorBrush(TeamsTheme.ColorFor(name)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = size * 0.45,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    public static string KindLabel(string kind) => kind switch
    {
        "self" => "Notes to self",
        "oneOnOne" => "Direct chat",
        "group" => "Group chat",
        "meeting" => "Meeting chat",
        "channel" => "Channel",
        _ => "Chat",
    };
}

/// <summary>The menu of one room (list row and chat header use the same one).</summary>
internal static class RoomActions
{
    public static ContextMenu BuildMenu(TeamsHub hub, SavedRoom room, Action<SavedRoom> onRemove)
    {
        var menu = new ContextMenu { Background = TeamsTheme.BgCard, BorderBrush = TeamsTheme.Divider };

        var pin = new MenuItem { Header = room.Pinned ? "📌  Unpin" : "📌  Pin to top" };
        pin.Click += (_, _) =>
        {
            room.Pinned = !room.Pinned;
            hub.Store.Commit();
        };

        var mute = new MenuItem { Header = room.Muted ? "🔔  Unmute" : "🔕  Mute" };
        mute.Click += (_, _) =>
        {
            room.Muted = !room.Muted;
            hub.Store.Commit();
        };

        var read = new MenuItem { Header = "✓  Mark as read" };
        read.Click += (_, _) => hub.Store.MarkRoomRead(room.Id);

        var copy = new MenuItem { Header = "📋  Copy room id" };
        copy.Click += async (_, _) =>
        {
            try
            {
                var clipboard = hub.Window.Clipboard;
                if (clipboard != null) await clipboard.SetTextAsync(room.Id);
            }
            catch
            {
                // clipboard busy
            }
        };

        var remove = new MenuItem { Header = "🗑  Remove from list" };
        remove.Click += (_, _) => onRemove(room);

        menu.Items.Add(pin);
        menu.Items.Add(mute);
        menu.Items.Add(read);
        menu.Items.Add(copy);
        menu.Items.Add(new Separator());
        menu.Items.Add(remove);
        return menu;
    }
}

/// <summary>Chats tab: the local room list on the left, the open chat on the right.</summary>
internal sealed class ChatsView : UserControl
{
    private readonly TeamsHub _hub;
    private readonly ChatPane _pane;
    private readonly StackPanel _list = new();
    private readonly TextBox _search;

    private string? _selectedId;
    private bool _active;
    private bool _restored;
    private string _signature = "";
    private static Cursor? _handCursor;

    public ChatsView(TeamsHub hub)
    {
        _hub = hub;
        _pane = new ChatPane(hub, room => _ = RemoveRoomAsync(room));

        // ── Left panel ────────────────────────────────────────────────────
        var title = TeamsTheme.Label("Chats", 20, TeamsTheme.Text, FontWeight.Bold);
        Button addBtn = TeamsTheme.IconButton("＋", "Add a room or find a person", 36);
        addBtn.Click += (_, _) => OpenAddDialog();

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(18, 16, 12, 10),
        };
        Grid.SetColumn(title, 0);
        Grid.SetColumn(addBtn, 1);
        headerGrid.Children.Add(title);
        headerGrid.Children.Add(addBtn);

        _search = TeamsTheme.Input("Filter chats…");
        _search.Margin = new Thickness(14, 0, 14, 10);
        _search.TextChanged += (_, _) => RenderList(false);

        var scroll = new ScrollViewer
        {
            Content = _list,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };

        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        Grid.SetRow(headerGrid, 0);
        Grid.SetRow(_search, 1);
        Grid.SetRow(scroll, 2);
        left.Children.Add(headerGrid);
        left.Children.Add(_search);
        left.Children.Add(scroll);

        var leftHost = new Border
        {
            Width = 310,
            Background = TeamsTheme.BgPanel,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = left,
        };

        // ── Whole view ────────────────────────────────────────────────────
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Background = TeamsTheme.BgWindow };
        Grid.SetColumn(leftHost, 0);
        Grid.SetColumn(_pane, 1);
        root.Children.Add(leftHost);
        root.Children.Add(_pane);
        Content = root;

        hub.Store.Changed += OnStoreChanged;
        AttachedToVisualTree += (_, _) =>
        {
            _hub.Store.Changed -= OnStoreChanged;
            _hub.Store.Changed += OnStoreChanged;
            RenderList(true);
        };
        DetachedFromVisualTree += (_, _) => _hub.Store.Changed -= OnStoreChanged;

        _pane.ShowRoom(null, null);
        RenderList(true);
    }

    // ── Called by the shell ──────────────────────────────────────────────────

    public void OnActivated()
    {
        _active = true;

        if (!_restored)
        {
            _restored = true;
            string? last = _hub.Store.State.Window.LastRoomId;
            if (_selectedId == null && !string.IsNullOrEmpty(last))
            {
                SavedRoom? r = _hub.Store.FindRoom(last);
                if (r != null) Select(r, null);
            }
        }

        _hub.ActiveRoomId = _selectedId;
        _pane.SetActive(true);
        RenderList(false);
    }

    public void OnDeactivated()
    {
        _active = false;
        _hub.ActiveRoomId = null;
        _pane.SetActive(false);
    }

    /// <summary>Shows the room. A room that is not in the local list yet is added first.</summary>
    public void OpenRoom(string roomId, string? name, string? kind, string? focusMessageId)
    {
        if (string.IsNullOrWhiteSpace(roomId)) return;

        SavedRoom? saved = _hub.Store.FindRoom(roomId);
        if (saved == null)
        {
            bool nameKnown = !string.IsNullOrWhiteSpace(name);
            string realKind = string.IsNullOrWhiteSpace(kind) || kind == "unknown" ? NotificationPoller.GuessKind(roomId) : kind!;
            saved = _hub.Store.AddRoom(new TeamsRoom { Id = roomId, Name = nameKnown ? name!.Trim() : "Chat", Kind = realKind });
            if (!nameKnown) _ = ResolveNameAsync(saved.Id);
        }

        Select(saved, focusMessageId);
    }

    // ── Room list ────────────────────────────────────────────────────────────

    private void Select(SavedRoom room, string? focusMessageId)
    {
        _selectedId = room.Id;
        _hub.Store.State.Window.LastRoomId = room.Id;
        _hub.Store.Save();
        if (_active) _hub.ActiveRoomId = room.Id;
        RenderList(true);
        _pane.ShowRoom(room, focusMessageId);
    }

    private void OnStoreChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnStoreChanged);
            return;
        }

        if (_selectedId != null && _hub.Store.FindRoom(_selectedId) == null)
        {
            _selectedId = null;
            _hub.ActiveRoomId = null;
            _pane.ShowRoom(null, null);
        }

        _pane.RefreshHeader();
        RenderList(false);
    }

    private void RenderList(bool force)
    {
        List<SavedRoom> all = _hub.Store.State.Rooms;
        string filter = (_search.Text ?? "").Trim();

        var sig = new StringBuilder();
        sig.Append(_selectedId).Append('#').Append(filter).Append('#').Append(all.Count);
        foreach (SavedRoom r in all)
            sig.Append('|').Append(r.Id).Append(';').Append(r.Name).Append(';').Append(r.Kind).Append(';')
               .Append(r.Pinned ? 'P' : '-').Append(r.Muted ? 'M' : '-').Append(';').Append(r.UnreadCount).Append(';')
               .Append(r.LastMessageUtc?.UtcTicks ?? 0).Append(';').Append(r.LastPreview);
        string signature = sig.ToString();
        if (!force && signature == _signature) return;
        _signature = signature;

        _list.Children.Clear();

        if (all.Count == 0)
        {
            _list.Children.Add(BuildEmptyList());
            return;
        }

        IEnumerable<SavedRoom> rooms = all;
        if (filter.Length > 0)
            rooms = rooms.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        var sorted = rooms
            .OrderByDescending(r => r.Pinned)
            .ThenByDescending(r => r.LastMessageUtc ?? DateTimeOffset.MinValue)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (sorted.Count == 0)
        {
            _list.Children.Add(new TextBlock
            {
                Text = "No chat matches your filter.",
                FontSize = 12,
                Foreground = TeamsTheme.Muted,
                Margin = new Thickness(20, 16),
            });
            return;
        }

        foreach (SavedRoom r in sorted)
            _list.Children.Add(BuildRow(r, string.Equals(r.Id, _selectedId, StringComparison.OrdinalIgnoreCase)));
    }

    private Control BuildEmptyList()
    {
        Button add = TeamsTheme.PrimaryButton("＋  Add a room");
        add.HorizontalAlignment = HorizontalAlignment.Center;
        add.Margin = new Thickness(0, 10, 0, 0);
        add.Click += (_, _) => OpenAddDialog();

        var panel = new StackPanel { Margin = new Thickness(16, 50, 16, 0), Spacing = 4 };
        panel.Children.Add(TeamsTheme.EmptyState("💬", "No rooms yet", "Add the chats you want to follow. They are saved on this PC only."));
        panel.Children.Add(add);
        return panel;
    }

    private Control BuildRow(SavedRoom r, bool selected)
    {
        bool unread = r.UnreadCount > 0 && !r.Muted;

        // Name line: name + small status glyphs
        var nameLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        TextBlock name = TeamsTheme.Label(r.Name, 13.5, TeamsTheme.Text, unread ? FontWeight.Bold : FontWeight.Medium);
        Grid.SetColumn(name, 0);
        nameLine.Children.Add(name);
        string glyphs = (r.Pinned ? "📌" : "") + (r.Muted ? "🔕" : "");
        if (glyphs.Length > 0)
        {
            TextBlock g = TeamsTheme.Label(glyphs, 10, TeamsTheme.Muted);
            g.Margin = new Thickness(4, 0, 0, 0);
            Grid.SetColumn(g, 1);
            nameLine.Children.Add(g);
        }

        string previewText = string.IsNullOrWhiteSpace(r.LastPreview)
            ? RoomVisuals.KindLabel(r.Kind)
            : r.LastPreview.Replace('\r', ' ').Replace('\n', ' ');
        TextBlock preview = TeamsTheme.Label(previewText, 12, unread ? LlmChatWindow.ColSideChild : TeamsTheme.Muted);

        var middle = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        middle.Children.Add(nameLine);
        middle.Children.Add(preview);

        var right = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, MinWidth = 36 };
        right.Children.Add(new TextBlock
        {
            Text = r.LastMessageUtc.HasValue ? TeamsTheme.RelativeTime(r.LastMessageUtc.Value) : "",
            FontSize = 11,
            Foreground = unread ? TeamsTheme.Accent : TeamsTheme.Muted,
            HorizontalAlignment = HorizontalAlignment.Right,
        });
        if (r.UnreadCount > 0)
        {
            Border badge = TeamsTheme.Badge(r.UnreadCount > 99 ? "99+" : r.UnreadCount.ToString(),
                r.Muted ? TeamsTheme.BgActive : TeamsTheme.Accent);
            badge.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(badge);
        }

        Control avatar = RoomVisuals.Avatar(r.Kind, r.Name, 40);
        avatar.Margin = new Thickness(0, 0, 10, 0);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(avatar);
        grid.Children.Add(middle);
        grid.Children.Add(right);

        var rowBorder = new Border
        {
            Background = selected ? TeamsTheme.BgActive : Brushes.Transparent,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8),
            Child = grid,
            Cursor = _handCursor ??= new Cursor(StandardCursorType.Hand),
        };

        SavedRoom room = r;
        rowBorder.PointerEntered += (_, _) =>
        {
            if (!string.Equals(room.Id, _selectedId, StringComparison.OrdinalIgnoreCase)) rowBorder.Background = TeamsTheme.BgHover;
        };
        rowBorder.PointerExited += (_, _) =>
        {
            if (!string.Equals(room.Id, _selectedId, StringComparison.OrdinalIgnoreCase)) rowBorder.Background = Brushes.Transparent;
        };
        rowBorder.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed) Select(room, null);
        };
        rowBorder.ContextMenu = RoomActions.BuildMenu(_hub, room, rm => _ = RemoveRoomAsync(rm));

        // Accent bar on the left of the selected row.
        var bar = new Border
        {
            Width = 3,
            Height = 24,
            CornerRadius = new CornerRadius(2),
            Background = selected ? TeamsTheme.Accent : Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var outer = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*"), Margin = new Thickness(4, 1, 8, 1) };
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(rowBorder, 1);
        outer.Children.Add(bar);
        outer.Children.Add(rowBorder);
        return outer;
    }

    // ── Actions ──────────────────────────────────────────────────────────────

    private void OpenAddDialog()
    {
        var dlg = new AddRoomDialog(_hub, room => OpenRoom(room.Id, room.Name, room.Kind, null));
        _ = dlg.ShowDialog(_hub.Window);
    }

    private async Task RemoveRoomAsync(SavedRoom room)
    {
        try
        {
            bool ok = await SimpleDialog.ConfirmAsync(_hub.Window, "Remove chat from list",
                $"Remove \"{room.Name}\" from your list?\n\nThis only removes it here, on this PC. " +
                "Nothing is deleted in Teams, and you can add it again later.",
                "Remove", danger: true);
            if (ok) _hub.Store.RemoveRoom(room.Id);
        }
        catch
        {
            // dialog could not be shown: do nothing, never remove without asking
        }
    }

    /// <summary>The real room name comes from the room list of Teams (a notification does not always carry it).</summary>
    private async Task ResolveNameAsync(string roomId)
    {
        try
        {
            List<TeamsRoom> rooms = await _hub.Service.GetRoomsAsync();
            TeamsRoom? match = rooms.FirstOrDefault(x => string.Equals(x.Id, roomId, StringComparison.OrdinalIgnoreCase));
            SavedRoom? saved = _hub.Store.FindRoom(roomId);
            if (match == null || saved == null) return;

            bool changed = false;
            if (!string.IsNullOrWhiteSpace(match.Name) && match.Name != saved.Name)
            {
                saved.Name = match.Name;
                changed = true;
            }
            if (match.Kind != "unknown" && match.Kind != saved.Kind)
            {
                saved.Kind = match.Kind;
                changed = true;
            }
            if (changed) _hub.Store.Commit();
        }
        catch
        {
            // keep the temporary name
        }
    }
}
