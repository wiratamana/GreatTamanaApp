using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace GTA.App.Teams;

/// <summary>
/// Slim vertical navigation bar on the far left of the Teams window:
/// user avatar, Chats / Activity / Calendar, and at the bottom a connection dot + Settings.
/// Tabs are identified by their name: "Chats", "Activity", "Calendar", "Settings".
/// </summary>
internal sealed class NavRail : Border
{
    public const double RailWidth = 72;

    private readonly Dictionary<string, NavItem> _items = new();
    private readonly Border _selfHost;
    private readonly Border _statusDot;

    /// <summary>Raised when the user clicks a tab (also when it is already selected).</summary>
    public event Action<string>? TabSelected;

    public NavRail()
    {
        Width = RailWidth;
        Background = TeamsTheme.BgRail;
        BorderBrush = TeamsTheme.Divider;
        BorderThickness = new Thickness(0, 0, 1, 0);

        _selfHost = new Border
        {
            Margin = new Thickness(0, 16, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = TeamsTheme.Avatar("?", 40),
        };
        ToolTip.SetTip(_selfHost, "Signing in…");

        var top = new StackPanel();
        foreach ((string tab, string glyph, string label) in new[]
                 {
                     ("Chats", "💬", "Chats"),
                     ("Activity", "🔔", "Activity"),
                     ("Calendar", "📅", "Calendar"),
                 })
            top.Children.Add(AddItem(tab, glyph, label));

        _statusDot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 8),
            Background = TeamsTheme.Muted,
        };
        ToolTip.SetTip(_statusDot, "Waiting for the first check");

        var bottom = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        bottom.Children.Add(_statusDot);
        bottom.Children.Add(AddItem("Settings", "⚙", "Settings"));

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(_selfHost, 0);
        Grid.SetRow(top, 1);
        Grid.SetRow(bottom, 2);
        grid.Children.Add(_selfHost);
        grid.Children.Add(top);
        grid.Children.Add(bottom);
        Child = grid;
    }

    private Control AddItem(string tab, string glyph, string label)
    {
        var item = new NavItem(tab, glyph, label, t => TabSelected?.Invoke(t));
        _items[tab] = item;
        return item.Root;
    }

    /// <summary>Highlights one tab.</summary>
    public void Select(string tab)
    {
        foreach (NavItem item in _items.Values)
            item.SetSelected(item.Tab == tab);
    }

    /// <summary>Unread counter on a tab (0 hides it, more than 99 shows "99+").</summary>
    public void SetBadge(string tab, int count)
    {
        if (_items.TryGetValue(tab, out NavItem? item)) item.SetBadge(count);
    }

    /// <summary>Colour + tooltip of the small connection dot.</summary>
    public void SetStatus(IBrush brush, string tip)
    {
        _statusDot.Background = brush;
        ToolTip.SetTip(_statusDot, tip);
    }

    /// <summary>Shows the user's initials (name = null keeps a "?" avatar) and the tooltip text.</summary>
    public void SetSelf(string? name, string tip)
    {
        _selfHost.Child = TeamsTheme.Avatar(string.IsNullOrWhiteSpace(name) ? "?" : name, 40);
        ToolTip.SetTip(_selfHost, tip);
    }

    /// <summary>One clickable rail entry: glyph + small label + optional badge + accent bar when selected.</summary>
    private sealed class NavItem
    {
        private readonly Border _bar;
        private readonly Border _badge;
        private readonly TextBlock _badgeText;
        private readonly TextBlock _label;
        private bool _selected;
        private bool _hover;

        public string Tab { get; }
        public Border Root { get; }

        public NavItem(string tab, string glyph, string label, Action<string> onClick)
        {
            Tab = tab;

            _bar = new Border
            {
                Width = 3,
                Height = 26,
                CornerRadius = new CornerRadius(2),
                Background = TeamsTheme.Accent,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
            };

            var glyphBlock = new TextBlock
            {
                Text = glyph,
                FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = TeamsTheme.Text,
            };

            _label = new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = TeamsTheme.Muted,
            };

            var stack = new StackPanel
            {
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            stack.Children.Add(glyphBlock);
            stack.Children.Add(_label);

            _badge = TeamsTheme.Badge("0");
            _badgeText = (TextBlock)_badge.Child!;
            _badge.IsVisible = false;
            _badge.HorizontalAlignment = HorizontalAlignment.Right;
            _badge.VerticalAlignment = VerticalAlignment.Top;
            _badge.Margin = new Thickness(0, 3, 5, 0);
            _badge.IsHitTestVisible = false;

            var grid = new Grid();
            grid.Children.Add(_bar);
            grid.Children.Add(stack);
            grid.Children.Add(_badge);

            Root = new Border
            {
                Height = 58,
                Margin = new Thickness(8, 3),
                CornerRadius = new CornerRadius(12),
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = grid,
            };
            ToolTip.SetTip(Root, label);

            Root.PointerEntered += (_, _) => { _hover = true; Refresh(); };
            Root.PointerExited += (_, _) => { _hover = false; Refresh(); };
            Root.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed)
                {
                    e.Handled = true;
                    onClick(Tab);
                }
            };
        }

        public void SetSelected(bool selected)
        {
            _selected = selected;
            Refresh();
        }

        public void SetBadge(int count)
        {
            _badge.IsVisible = count > 0;
            _badgeText.Text = count > 99 ? "99+" : count.ToString();
        }

        private void Refresh()
        {
            Root.Background = _selected ? TeamsTheme.AccentSoft : _hover ? TeamsTheme.BgHover : Brushes.Transparent;
            _bar.IsVisible = _selected;
            _label.Foreground = _selected ? TeamsTheme.Text : TeamsTheme.Muted;
        }
    }
}
