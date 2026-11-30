using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// Modal dialog to add rooms to the local list: pick from "My chats" (all rooms of Teams) or find a person
/// (opens the existing 1:1 chat with that person).
/// </summary>
internal sealed class AddRoomDialog : Window
{
    private const int MaxRowsShown = 150;

    private readonly TeamsHub _hub;
    private readonly Action<TeamsRoom> _onOpen;

    // tabs
    private readonly Button _tabRooms;
    private readonly Button _tabPerson;
    private readonly Control _roomsPage;
    private readonly Control _personPage;

    // "My chats"
    private readonly TextBox _filter;
    private readonly TextBlock _roomsStatus;
    private readonly Button _roomsRetry;
    private readonly StackPanel _roomList = new() { Spacing = 2 };
    private List<TeamsRoom>? _allRooms;
    private bool _loading;

    // "Find a person"
    private readonly UserSearchBox _userSearch;
    private readonly StackPanel _personResult = new() { Spacing = 8 };
    private int _pickVersion;

    public AddRoomDialog(TeamsHub hub, Action<TeamsRoom> onOpen)
    {
        _hub = hub;
        _onOpen = onOpen;

        Title = "Add a room";
        Width = 560;
        Height = 640;
        MinWidth = 440;
        MinHeight = 480;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = TeamsTheme.BgWindow;
        RequestedThemeVariant = ThemeVariant.Dark;

        // ── Title + segmented tabs ────────────────────────────────────────
        TextBlock heading = TeamsTheme.Label("Add a room", 18, TeamsTheme.Text, FontWeight.Bold);
        TextBlock sub = TeamsTheme.Label("Rooms are saved in a list on this PC only. Nothing changes in Teams.", 12, TeamsTheme.Muted, wrap: true);

        _tabRooms = new Button { Content = "My chats", FontSize = 13, Padding = new Thickness(18, 7), CornerRadius = TeamsTheme.RadiusSmall };
        _tabPerson = new Button { Content = "Find a person", FontSize = 13, Padding = new Thickness(18, 7), CornerRadius = TeamsTheme.RadiusSmall };
        _tabRooms.Click += (_, _) => SetTab(0);
        _tabPerson.Click += (_, _) => SetTab(1);

        var segmented = new Border
        {
            Background = TeamsTheme.BgInput,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _tabRooms, _tabPerson } },
        };

        var top = new StackPanel { Margin = new Thickness(22, 20, 22, 10), Spacing = 4 };
        top.Children.Add(heading);
        top.Children.Add(sub);
        top.Children.Add(segmented);

        // ── Page 1: my chats ──────────────────────────────────────────────
        _filter = TeamsTheme.Input("Filter by name…");
        _filter.Margin = new Thickness(0, 0, 0, 8);
        _filter.TextChanged += (_, _) => RenderRooms();

        _roomsStatus = TeamsTheme.Label("", 12.5, TeamsTheme.Muted, wrap: true);
        _roomsRetry = TeamsTheme.SecondaryButton("Retry", 12);
        _roomsRetry.IsVisible = false;
        _roomsRetry.Click += (_, _) => _ = LoadRoomsAsync();
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(2, 0, 0, 6) };
        statusRow.Children.Add(_roomsStatus);
        statusRow.Children.Add(_roomsRetry);

        var roomsScroll = new ScrollViewer
        {
            Content = _roomList,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var roomsGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        Grid.SetRow(_filter, 0);
        Grid.SetRow(statusRow, 1);
        Grid.SetRow(roomsScroll, 2);
        roomsGrid.Children.Add(_filter);
        roomsGrid.Children.Add(statusRow);
        roomsGrid.Children.Add(roomsScroll);
        _roomsPage = roomsGrid;

        // ── Page 2: find a person ─────────────────────────────────────────
        _userSearch = new UserSearchBox(hub, "Search people by name or e-mail…");
        _userSearch.UserPicked += u => _ = OnUserPickedAsync(u);

        var hint = TeamsTheme.Label(
            "Pick a person to open your existing 1:1 chat with them. A brand-new conversation cannot be started from here: " +
            "start it once in Teams, then it appears.", 12, TeamsTheme.Muted, wrap: true);
        hint.Margin = new Thickness(2, 10, 2, 10);

        var personStack = new StackPanel();
        personStack.Children.Add(_userSearch);
        personStack.Children.Add(hint);
        personStack.Children.Add(_personResult);
        _personPage = new ScrollViewer { Content = personStack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _personPage.IsVisible = false;

        var pages = new Grid { Margin = new Thickness(22, 4, 22, 0) };
        pages.Children.Add(_roomsPage);
        pages.Children.Add(_personPage);

        // ── Footer ────────────────────────────────────────────────────────
        Button done = TeamsTheme.PrimaryButton("Done");
        done.MinWidth = 90;
        done.Click += (_, _) => Close();
        var footer = new Border
        {
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(22, 12),
            Child = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { done } },
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(top, 0);
        Grid.SetRow(pages, 1);
        Grid.SetRow(footer, 2);
        root.Children.Add(top);
        root.Children.Add(pages);
        root.Children.Add(footer);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };

        SetTab(0);
        Opened += (_, _) =>
        {
            _ = LoadRoomsAsync();
            _filter.Focus();
        };
    }

    private void SetTab(int index)
    {
        _roomsPage.IsVisible = index == 0;
        _personPage.IsVisible = index == 1;

        PaintTab(_tabRooms, index == 0);
        PaintTab(_tabPerson, index == 1);

        if (index == 1) _userSearch.FocusInput();
        else _filter.Focus();

        static void PaintTab(Button b, bool on)
        {
            if (on) UiTheme.StyleButton(b, TeamsTheme.Accent, Brushes.White);
            else UiTheme.StyleLinkButton(b, TeamsTheme.Muted);
        }
    }

    // ── My chats ─────────────────────────────────────────────────────────────

    private async Task LoadRoomsAsync()
    {
        if (_loading) return;
        _loading = true;
        _roomsRetry.IsVisible = false;
        _roomsStatus.Foreground = TeamsTheme.Muted;
        _roomsStatus.Text = "Loading your chats from Teams…";
        try
        {
            _allRooms = await _hub.Service.GetRoomsAsync();
            _roomsStatus.Text = $"{_allRooms.Count} chats found.";
            RenderRooms();
        }
        catch (Exception ex)
        {
            _roomsStatus.Foreground = TeamsTheme.Danger;
            _roomsStatus.Text = "Could not load chats: " + TeamsService.Describe(ex);
            _roomsRetry.IsVisible = true;
        }
        finally
        {
            _loading = false;
        }
    }

    private void RenderRooms()
    {
        _roomList.Children.Clear();
        if (_allRooms == null) return;

        string filter = (_filter.Text ?? "").Trim();
        IEnumerable<TeamsRoom> rooms = _allRooms;
        if (filter.Length > 0)
            rooms = rooms.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                     || RoomVisuals.KindLabel(r.Kind).Contains(filter, StringComparison.OrdinalIgnoreCase));

        List<TeamsRoom> list = rooms.ToList();
        foreach (TeamsRoom r in list.Take(MaxRowsShown))
            _roomList.Children.Add(BuildRoomRow(r));

        if (list.Count == 0)
        {
            _roomList.Children.Add(new TextBlock
            {
                Text = filter.Length > 0 ? "No chat matches your filter." : "No chats found.",
                FontSize = 12.5,
                Foreground = TeamsTheme.Muted,
                Margin = new Thickness(6, 14),
            });
        }
        else if (list.Count > MaxRowsShown)
        {
            _roomList.Children.Add(new TextBlock
            {
                Text = $"Showing the first {MaxRowsShown} of {list.Count}. Type in the filter to narrow down.",
                FontSize = 12,
                Foreground = TeamsTheme.Muted,
                Margin = new Thickness(6, 10),
            });
        }
    }

    private Control BuildRoomRow(TeamsRoom r)
    {
        string name = string.IsNullOrWhiteSpace(r.Name) ? r.Id : r.Name;

        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(TeamsTheme.Label(name, 13.5, TeamsTheme.Text, FontWeight.Medium));
        text.Children.Add(TeamsTheme.Label(RoomVisuals.KindLabel(r.Kind), 11.5, TeamsTheme.Muted));

        var right = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        SetRowState(right, r);

        Control avatar = RoomVisuals.Avatar(r.Kind, name, 38);
        avatar.Margin = new Thickness(0, 0, 12, 0);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(text, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(avatar);
        grid.Children.Add(text);
        grid.Children.Add(right);

        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 7),
            Background = Brushes.Transparent,
            Child = grid,
        };
        row.PointerEntered += (_, _) => row.Background = TeamsTheme.BgHover;
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        return row;
    }

    private void SetRowState(ContentControl host, TeamsRoom r)
    {
        if (_hub.Store.FindRoom(r.Id) != null)
        {
            host.Content = new TextBlock
            {
                Text = "✓ Added",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = TeamsTheme.Success,
                Margin = new Thickness(8, 0),
            };
            return;
        }

        Button add = TeamsTheme.SecondaryButton("Add", 12);
        add.Padding = new Thickness(14, 5);
        add.Click += (_, _) =>
        {
            _hub.Store.AddRoom(r);
            SetRowState(host, r);
        };
        host.Content = add;
    }

    // ── Find a person ────────────────────────────────────────────────────────

    private async Task OnUserPickedAsync(TeamsUser user)
    {
        int version = ++_pickVersion;
        string who = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Mail : user.DisplayName;

        _personResult.Children.Clear();
        _personResult.Children.Add(TeamsTheme.Card(
            TeamsTheme.Label($"Looking for your chat with {who}…", 13, TeamsTheme.Muted, wrap: true)));

        try
        {
            if (_allRooms == null)
            {
                try { _allRooms = await _hub.Service.GetRoomsAsync(); }
                catch { /* FindDirectRoomAsync loads the rooms itself and reports the error */ }
            }

            TeamsRoom? room = await _hub.Service.FindDirectRoomAsync(user, _allRooms);
            if (version != _pickVersion) return;

            _personResult.Children.Clear();
            if (room == null)
            {
                _personResult.Children.Add(BuildNote("💡",
                    $"No 1:1 chat with {who} exists yet.",
                    "Start it once in Teams, then it will show up here."));
                return;
            }

            _hub.Store.AddRoom(room);
            RenderRooms();

            Button open = TeamsTheme.PrimaryButton("Open chat");
            open.Click += (_, _) =>
            {
                _onOpen(room);
                Close();
            };

            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Control avatar = TeamsTheme.Avatar(who, 38);
            avatar.Margin = new Thickness(0, 0, 12, 0);
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            texts.Children.Add(TeamsTheme.Label($"Added chat with {who}", 13.5, TeamsTheme.Text, FontWeight.SemiBold));
            texts.Children.Add(TeamsTheme.Label("It is now in your chat list.", 12, TeamsTheme.Muted));
            Grid.SetColumn(avatar, 0);
            Grid.SetColumn(texts, 1);
            Grid.SetColumn(open, 2);
            line.Children.Add(avatar);
            line.Children.Add(texts);
            line.Children.Add(open);
            _personResult.Children.Add(TeamsTheme.Card(line));
        }
        catch (Exception ex)
        {
            if (version != _pickVersion) return;
            _personResult.Children.Clear();
            TextBlock err = TeamsTheme.ErrorLine();
            err.Text = "Could not look up the chat: " + TeamsService.Describe(ex);
            err.IsVisible = true;
            _personResult.Children.Add(TeamsTheme.Card(err));
        }
    }

    private static Control BuildNote(string glyph, string title, string text)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var g = new TextBlock { Text = glyph, FontSize = 22, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        var texts = new StackPanel { Spacing = 2 };
        texts.Children.Add(TeamsTheme.Label(title, 13.5, TeamsTheme.Text, FontWeight.SemiBold, wrap: true));
        texts.Children.Add(TeamsTheme.Label(text, 12.5, TeamsTheme.Muted, wrap: true));
        Grid.SetColumn(g, 0);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(g);
        grid.Children.Add(texts);
        return TeamsTheme.Card(grid);
    }
}
