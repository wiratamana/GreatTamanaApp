using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace GTA.App.Teams;

/// <summary>
/// Pop-up cards for new notifications.
/// - Teams window visible and active: a card slides in at the bottom-right INSIDE the window.
/// - Otherwise (minimized, behind other windows): a small borderless always-on-top window at the bottom-right of the screen.
/// Nothing here may throw: a toast problem must never crash the app.
/// </summary>
internal sealed class ToastHost
{
    private const int MaxInWindow = 3;
    private const double CardWidth = 360;
    private const double DesktopMargin = 12;   // transparent space around the card (room for the shadow)
    private const double ScreenGap = 16;       // gap to the screen border

    private readonly Window _owner;
    private readonly TeamsHub _hub;
    private readonly Panel _overlay;

    private readonly List<Border> _inWindow = new();
    private readonly List<DesktopToast> _desktop = new();
    private readonly List<Action> _closers = new();
    private bool _closed;

    public ToastHost(Window owner, TeamsHub hub, Panel overlay)
    {
        _owner = owner;
        _hub = hub;
        _overlay = overlay;
    }

    /// <summary>Shows one toast. onClick runs when the user clicks the card (the toast closes first).</summary>
    public void Show(string title, string text, Action? onClick)
    {
        if (_closed) return;
        try
        {
            bool visibleAndActive = _owner.IsVisible && _owner.WindowState != WindowState.Minimized && _hub.IsWindowActive;
            if (visibleAndActive) ShowInWindow(title, text, onClick);
            else ShowOnDesktop(title, text, onClick);
        }
        catch
        {
            // ignore: a toast is only a hint
        }
    }

    /// <summary>Closes every open toast (call when the Teams window closes).</summary>
    public void CloseAll()
    {
        _closed = true;
        foreach (Action close in _closers.ToList())
        {
            try { close(); } catch { }
        }
        _closers.Clear();
    }

    private int DurationSeconds => Math.Clamp(_hub.Store.State.Settings.ToastSeconds, 2, 60);

    // ── In-window card ───────────────────────────────────────────────────────

    private void ShowInWindow(string title, string text, Action? onClick)
    {
        while (_inWindow.Count >= MaxInWindow)
        {
            Border oldest = _inWindow[0];
            _inWindow.RemoveAt(0);
            _overlay.Children.Remove(oldest);
        }

        Border? card = null;
        DispatcherTimer? timer = null;
        Action? closer = null;
        bool done = false;

        void Dismiss()
        {
            if (done) return;
            done = true;
            timer?.Stop();
            if (closer != null) _closers.Remove(closer);
            if (card == null) return;
            Border c = card;
            c.Opacity = 0; // fade out (see Transitions below), then remove
            var remove = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            remove.Tick += (_, _) =>
            {
                remove.Stop();
                _inWindow.Remove(c);
                _overlay.Children.Remove(c);
            };
            remove.Start();
        }

        void Click()
        {
            Dismiss();
            try { onClick?.Invoke(); } catch { }
        }

        card = BuildCard(title, text, Dismiss, Click);
        card.Opacity = 0;
        card.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(220) },
        };

        _inWindow.Add(card);
        _overlay.Children.Add(card);
        Dispatcher.UIThread.Post(() => { if (!done) card.Opacity = 1; }, DispatcherPriority.Background);

        closer = () => { done = true; timer?.Stop(); _inWindow.Remove(card); _overlay.Children.Remove(card); };
        _closers.Add(closer);

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(DurationSeconds) };
        timer.Tick += (_, _) => Dismiss();
        timer.Start();
    }

    // ── Desktop toast window ─────────────────────────────────────────────────

    private void ShowOnDesktop(string title, string text, Action? onClick)
    {
        DesktopToast? toast = null;
        DispatcherTimer? timer = null;
        Action? closer = null;
        bool done = false;

        void Dismiss()
        {
            if (done) return;
            done = true;
            timer?.Stop();
            if (closer != null) _closers.Remove(closer);
            if (toast == null) return;
            _desktop.Remove(toast);
            try { toast.Close(); } catch { }
            LayoutDesktop();
        }

        void Click()
        {
            Dismiss();
            try { onClick?.Invoke(); } catch { }
        }

        Border card = BuildCard(title, text, Dismiss, Click);
        toast = new DesktopToast(card, DesktopMargin, CardWidth);
        _desktop.Add(toast);
        toast.Opened += (_, _) => LayoutDesktop();
        toast.Closed += (_, _) =>
        {
            if (done) return;
            done = true;
            timer?.Stop();
            if (closer != null) _closers.Remove(closer);
            _desktop.Remove(toast);
            LayoutDesktop();
        };

        closer = () => { done = true; timer?.Stop(); _desktop.Remove(toast); try { toast.Close(); } catch { } };
        _closers.Add(closer);

        LayoutDesktop(); // first guess before the window is shown (avoids a jump)
        toast.Show();

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(DurationSeconds) };
        timer.Tick += (_, _) => Dismiss();
        timer.Start();
    }

    /// <summary>Stacks all toast windows upward from the bottom-right corner of the primary screen's work area.</summary>
    private void LayoutDesktop()
    {
        try
        {
            Screen? screen = _owner.Screens?.Primary;
            if (screen == null) return;

            double scale = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
            PixelRect wa = screen.WorkingArea;
            double bottom = wa.Bottom - ScreenGap * scale;

            // Oldest toast at the bottom, newer ones above it.
            foreach (DesktopToast t in _desktop)
            {
                double heightDip = t.Bounds.Height > 1 ? t.Bounds.Height : 108;
                double widthDip = CardWidth + DesktopMargin * 2;
                int x = (int)Math.Round(wa.Right - ScreenGap * scale - widthDip * scale);
                int y = (int)Math.Round(bottom - heightDip * scale);
                t.Position = new PixelPoint(x, y);
                bottom = y - 4 * scale;
            }
        }
        catch
        {
            // positioning is best effort
        }
    }

    // ── Card ─────────────────────────────────────────────────────────────────

    private static Border BuildCard(string title, string text, Action close, Action click)
    {
        Button closeBtn = TeamsTheme.GhostButton("✕", "Dismiss", 11, new Thickness(7, 3));
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        closeBtn.Click += (_, e) => { e.Handled = true; close(); };

        var bar = new Border
        {
            Width = 4,
            Background = TeamsTheme.Accent,
            CornerRadius = new CornerRadius(12, 0, 0, 12),
        };

        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "Teams" : title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = TeamsTheme.Text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = TeamsTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            IsVisible = !string.IsNullOrWhiteSpace(text),
        };
        var textStack = new StackPanel { Spacing = 3, Margin = new Thickness(12, 10, 4, 10) };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(textBlock);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(closeBtn, 2);
        closeBtn.Margin = new Thickness(0, 6, 6, 0);
        grid.Children.Add(bar);
        grid.Children.Add(textStack);
        grid.Children.Add(closeBtn);

        var card = new Border
        {
            Width = CardWidth,
            Background = TeamsTheme.BgCard,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusCard,
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 6,
                Blur = 18,
                Color = Color.FromArgb(120, 0, 0, 0),
            }),
            Child = grid,
        };

        card.PointerPressed += (_, e) =>
        {
            if (closeBtn.IsPointerOver) return;
            if (e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                click();
            }
        };
        return card;
    }

    /// <summary>Borderless, topmost, non-focus-stealing window that only shows one card.</summary>
    private sealed class DesktopToast : Window
    {
        public DesktopToast(Border card, double margin, double cardWidth)
        {
            SystemDecorations = SystemDecorations.None;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;
            Focusable = false;
            Width = cardWidth + margin * 2;
            SizeToContent = SizeToContent.Height;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            WindowStartupLocation = WindowStartupLocation.Manual;
            Title = "Teams notification";
            Content = new Border { Margin = new Thickness(margin), Background = Brushes.Transparent, Child = card };
        }
    }
}
