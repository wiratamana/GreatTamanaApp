using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace GTA.App;

/// <summary>What a toast is about. It decides the color and the default icon.</summary>
internal enum ToastKind
{
    /// <summary>A new chat message / notification (blue).</summary>
    Message,
    /// <summary>Something finished OK (green).</summary>
    Success,
    /// <summary>Something finished with an error (red).</summary>
    Error,
    /// <summary>General information (light blue).</summary>
    Info,
}

/// <summary>
/// The look of ALL toast cards of the app (Teams messages, LLM chat / Task finished).
/// Card = round icon badge on the left, small header (app name + time), bold title, up to 3 lines of text, close button.
/// </summary>
internal static class ToastCard
{
    public const double Width = 380;

    private static readonly Color CardBg      = Color.FromRgb(32, 32, 46);
    private static readonly Color CardBgHover = Color.FromRgb(40, 40, 58);
    private static readonly Color CardBorder  = Color.FromRgb(66, 66, 90);

    public static Color AccentOf(ToastKind kind) => kind switch
    {
        ToastKind.Success => Color.FromRgb(100, 218, 152),
        ToastKind.Error   => Color.FromRgb(255, 124, 124),
        ToastKind.Info    => Color.FromRgb(110, 190, 255),
        _                 => Color.FromRgb(132, 144, 255),
    };

    private static string DefaultGlyph(ToastKind kind) => kind switch
    {
        ToastKind.Success => "✓",
        ToastKind.Error   => "!",
        ToastKind.Info    => "i",
        _                 => "💬",
    };

    /// <summary>First visible character of a text (used as the "avatar" letter of a message toast).</summary>
    public static string InitialOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "T";
        string t = text.Trim();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(t);
        return e.MoveNext() ? ((string)e.Current).ToUpperInvariant() : "T";
    }

    /// <summary>Builds one toast card. Never throws for normal input. The caller owns the timer and the hosting.</summary>
    /// <param name="appLabel">Small header text, e.g. "TEAMS" or "LLM CHAT".</param>
    /// <param name="glyph">Text inside the round badge. Null = default icon of the kind.</param>
    public static Border Build(string appLabel, string title, string text, ToastKind kind, string? glyph,
                               Action close, Action click)
    {
        Color accent = AccentOf(kind);
        var accentBrush = new SolidColorBrush(accent);

        // ── Round icon badge ──
        var badge = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(19),
            Background = new SolidColorBrush(Color.FromArgb(48, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 14, 0, 0),
            Child = new TextBlock
            {
                Text = string.IsNullOrEmpty(glyph) ? DefaultGlyph(kind) : glyph,
                FontSize = 17,
                FontWeight = FontWeight.Bold,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji, Segoe UI Symbol"),
            },
        };

        // ── Header: app label · time ──
        var header = new TextBlock { FontSize = 10.5, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        header.Inlines!.Add(new Avalonia.Controls.Documents.Run(string.IsNullOrWhiteSpace(appLabel) ? "" : appLabel.ToUpperInvariant())
        {
            Foreground = accentBrush,
            FontWeight = FontWeight.Bold,
        });
        header.Inlines.Add(new Avalonia.Controls.Documents.Run("   " + DateTime.Now.ToString("HH:mm"))
        {
            Foreground = LlmChatWindow.ColMuted,
        });

        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? appLabel : title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(240, 240, 248)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 192)),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 3,
            LineHeight = 18,
            IsVisible = !string.IsNullOrWhiteSpace(text),
        };
        var textStack = new StackPanel { Spacing = 3, Margin = new Thickness(12, 12, 6, 14) };
        textStack.Children.Add(header);
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(textBlock);

        // ── Close button ──
        var closeBtn = new Button
        {
            Content = "✕",
            FontSize = 11,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = LlmChatWindow.ColMuted,
            CornerRadius = new CornerRadius(13),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(closeBtn, "Dismiss");
        closeBtn.Click += (_, e) => { e.Handled = true; close(); };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(badge, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(closeBtn, 2);
        grid.Children.Add(badge);
        grid.Children.Add(textStack);
        grid.Children.Add(closeBtn);

        var card = new Border
        {
            Width = Width,
            Background = new SolidColorBrush(CardBg),
            BorderBrush = new SolidColorBrush(CardBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 8,
                Blur = 24,
                Color = Color.FromArgb(150, 0, 0, 0),
            }),
            Child = grid,
        };

        // Hover: slightly lighter card, border takes the accent color.
        card.PointerEntered += (_, _) =>
        {
            card.Background = new SolidColorBrush(CardBgHover);
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(200, accent.R, accent.G, accent.B));
        };
        card.PointerExited += (_, _) =>
        {
            card.Background = new SolidColorBrush(CardBg);
            card.BorderBrush = new SolidColorBrush(CardBorder);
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
}

/// <summary>
/// Always-on-top toast windows at the bottom-right of the primary screen. ONE shared stack for the whole app
/// (Teams window and LLM chat window), so toasts never cover each other. Call on the UI thread. Never throws.
/// </summary>
internal static class DesktopToastStack
{
    private const double Margin = 12;     // transparent space around the card (room for the shadow)
    private const double ScreenGap = 16;  // gap to the screen border
    private const double Spacing = 2;

    private static readonly List<ToastWindow> Windows = new();

    /// <summary>Shows one toast. Returns an action that closes it again (safe to call twice).</summary>
    public static Action Show(string appLabel, string title, string text, ToastKind kind, string? glyph, int seconds, Action? onClick)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Action? inner = null;
            Dispatcher.UIThread.Post(() => inner = Show(appLabel, title, text, kind, glyph, seconds, onClick));
            return () => Dispatcher.UIThread.Post(() => inner?.Invoke());
        }

        try
        {
            ToastWindow? win = null;
            DispatcherTimer? timer = null;
            bool done = false;

            void Dismiss()
            {
                if (done) return;
                done = true;
                timer?.Stop();
                if (win != null)
                {
                    Windows.Remove(win);
                    try { win.Close(); } catch { }
                }
                Layout();
            }

            void Click()
            {
                Dismiss();
                try { onClick?.Invoke(); } catch { }
            }

            Border card = ToastCard.Build(appLabel, title, text, kind, glyph, Dismiss, Click);
            card.Opacity = 0;
            card.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(220) },
            };

            win = new ToastWindow(card, Margin, ToastCard.Width);
            Windows.Add(win);
            win.Opened += (_, _) =>
            {
                Layout();
                Dispatcher.UIThread.Post(() => card.Opacity = 1, DispatcherPriority.Background);
            };
            win.Resized += (_, _) => Layout();
            win.Closed += (_, _) =>
            {
                if (done) return;
                done = true;
                timer?.Stop();
                Windows.Remove(win);
                Layout();
            };

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 2, 120)) };
            timer.Tick += (_, _) => Dismiss();

            // Mouse over the card: keep it open. Mouse leaves: it closes after the normal time again.
            card.PointerEntered += (_, _) => timer.Stop();
            card.PointerExited += (_, _) => { if (!done) { timer.Stop(); timer.Start(); } };

            Layout(); // first guess before the window is shown (avoids a jump)
            win.Show();
            timer.Start();

            return Dismiss;
        }
        catch
        {
            return () => { };
        }
    }

    /// <summary>Closes every toast window (app exit).</summary>
    public static void CloseAll()
    {
        foreach (ToastWindow w in Windows.ToList())
        {
            try { w.Close(); } catch { }
        }
        Windows.Clear();
    }

    /// <summary>Oldest toast at the bottom, newer ones above it.</summary>
    private static void Layout()
    {
        try
        {
            Screen? screen = null;
            if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
                screen = d.MainWindow?.Screens?.Primary;
            screen ??= Windows.FirstOrDefault()?.Screens?.Primary;
            if (screen == null) return;

            double scale = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
            PixelRect wa = screen.WorkingArea;
            double bottom = wa.Bottom - ScreenGap * scale;
            double widthDip = ToastCard.Width + Margin * 2;

            foreach (ToastWindow t in Windows)
            {
                double heightDip = t.Bounds.Height > 1 ? t.Bounds.Height : 110;
                int x = (int)Math.Round(wa.Right - ScreenGap * scale - widthDip * scale);
                int y = (int)Math.Round(bottom - heightDip * scale);
                t.Position = new PixelPoint(x, y);
                bottom = y - Spacing * scale;
            }
        }
        catch
        {
            // positioning is best effort
        }
    }

    /// <summary>Borderless, topmost, non-focus-stealing window that only shows one card.</summary>
    private sealed class ToastWindow : Window
    {
        public ToastWindow(Border card, double margin, double cardWidth)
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
            Title = "GTA notification";
            Content = new Border { Margin = new Thickness(margin), Background = Brushes.Transparent, Child = card };
        }
    }
}
