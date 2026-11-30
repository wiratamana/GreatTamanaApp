using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// Search box for people (directory search). Used for the calendar and for finding a 1:1 chat.
/// Types ≥ 2 letters → waits 350 ms → searches → shows a drop-down. Pick with mouse or Down/Up + Enter, Esc closes.
/// After a pick the box is cleared and <see cref="UserPicked"/> is raised.
/// </summary>
internal sealed class UserSearchBox : UserControl
{
    private readonly TeamsHub _hub;
    private readonly TextBox _input;
    private readonly Popup _popup;
    private readonly Border _popupCard;
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly DispatcherTimer _debounce;
    private readonly List<(Border Row, TeamsUser User)> _items = new();

    private int _request;
    private int _selected = -1;
    private bool _quiet;

    public event Action<TeamsUser>? UserPicked;

    public UserSearchBox(TeamsHub hub, string watermark = "Search people...")
    {
        _hub = hub;

        _input = TeamsTheme.Input(watermark);
        _input.Padding = new Thickness(36, 9, 12, 9);
        _input.MinWidth = 200;

        var glyph = new TextBlock
        {
            Text = "🔍",
            FontSize = 13,
            Foreground = TeamsTheme.Muted,
            Margin = new Thickness(13, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        _popupCard = new Border
        {
            Background = TeamsTheme.BgCard,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusCard,
            Padding = new Thickness(6),
            Margin = new Thickness(0, 4, 0, 0),
            Child = new ScrollViewer
            {
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _rows,
            },
        };

        _popup = new Popup
        {
            PlacementTarget = _input,
            Placement = PlacementMode.Bottom,
            IsLightDismissEnabled = true,
            Child = _popupCard,
        };

        var host = new Grid();
        host.Children.Add(_input);
        host.Children.Add(glyph);
        host.Children.Add(_popup);
        Content = host;

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = SearchAsync((_input.Text ?? "").Trim());
        };

        _input.TextChanged += (_, _) => OnTextChanged();
        _input.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) =>
        {
            _debounce.Stop();
            _request++;
            _popup.IsOpen = false;
        };
    }

    public void Clear()
    {
        _debounce.Stop();
        _request++;
        _quiet = true;
        try { _input.Text = ""; }
        finally { _quiet = false; }
        _popup.IsOpen = false;
        _items.Clear();
        _rows.Children.Clear();
        _selected = -1;
    }

    public void FocusInput() => _input.Focus();

    private void OnTextChanged()
    {
        if (_quiet) return;

        _request++; // any running search is now stale
        _debounce.Stop();
        string text = (_input.Text ?? "").Trim();
        if (text.Length < 2)
        {
            _popup.IsOpen = false;
            return;
        }
        _debounce.Start();
    }

    private async Task SearchAsync(string text)
    {
        if (text.Length < 2) return;
        int id = ++_request;
        ShowStatus("Searching…", error: false);

        try
        {
            List<TeamsUser> users = await _hub.Service.SearchUsersAsync(text, 10);
            if (id != _request) return;
            ShowResults(users);
        }
        catch (Exception ex)
        {
            if (id != _request) return;
            ShowStatus(TeamsService.Describe(ex), error: true);
        }
    }

    private void OpenPopup()
    {
        _popupCard.Width = Math.Max(300, _input.Bounds.Width);
        _popup.IsOpen = true;
    }

    private void ShowStatus(string text, bool error)
    {
        _items.Clear();
        _rows.Children.Clear();
        _selected = -1;
        _rows.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = error ? TeamsTheme.Danger : TeamsTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(10, 8),
        });
        OpenPopup();
    }

    private void ShowResults(List<TeamsUser> users)
    {
        _items.Clear();
        _rows.Children.Clear();
        _selected = -1;

        if (users.Count == 0)
        {
            ShowStatus("No people found", error: false);
            return;
        }

        for (int i = 0; i < users.Count; i++)
        {
            Border row = BuildRow(users[i], i);
            _items.Add((row, users[i]));
            _rows.Children.Add(row);
        }
        Select(0);
        OpenPopup();
    }

    private Border BuildRow(TeamsUser u, int index)
    {
        string mail = !string.IsNullOrWhiteSpace(u.Mail) ? u.Mail : u.UserPrincipalName;
        string name = !string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName : mail;
        string sub = string.Join(" · ", new[] { u.JobTitle, u.Department }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(TeamsTheme.Label(name, 13, TeamsTheme.Text, FontWeight.SemiBold));
        if (sub.Length > 0) text.Children.Add(TeamsTheme.Label(sub, 11, TeamsTheme.Muted));
        if (mail.Length > 0) text.Children.Add(TeamsTheme.Label(mail, 11, TeamsTheme.Muted));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Control avatar = TeamsTheme.Avatar(name, 34, u.Id.Length > 0 ? u.Id : name);
        avatar.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(avatar);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var row = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(8, 6),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid,
        };
        row.PointerEntered += (_, _) => Select(index);
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Pick(u);
        };
        return row;
    }

    private void Select(int index)
    {
        if (_items.Count == 0) { _selected = -1; return; }
        index = Math.Clamp(index, 0, _items.Count - 1);
        _selected = index;
        for (int i = 0; i < _items.Count; i++)
            _items[i].Row.Background = i == index ? TeamsTheme.BgHover : Brushes.Transparent;
    }

    private void Pick(TeamsUser user)
    {
        Action<TeamsUser>? handler = UserPicked;
        Clear();
        handler?.Invoke(user);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                if (_popup.IsOpen && _items.Count > 0)
                {
                    Select(_selected + 1);
                    _items[_selected].Row.BringIntoView();
                    e.Handled = true;
                }
                break;
            case Key.Up:
                if (_popup.IsOpen && _items.Count > 0)
                {
                    Select(Math.Max(0, _selected - 1));
                    _items[_selected].Row.BringIntoView();
                    e.Handled = true;
                }
                break;
            case Key.Enter:
                if (_popup.IsOpen && _selected >= 0 && _selected < _items.Count)
                {
                    Pick(_items[_selected].User);
                    e.Handled = true;
                }
                break;
            case Key.Escape:
                if (_popup.IsOpen)
                {
                    _popup.IsOpen = false;
                    e.Handled = true;
                }
                break;
        }
    }
}
