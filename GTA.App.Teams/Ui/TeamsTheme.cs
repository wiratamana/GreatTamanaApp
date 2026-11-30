using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace GTA.App.Teams;

/// <summary>
/// Look of the Teams window: reuses the dark palette of the main window (LlmChatWindow) and adds a few
/// "modern" building blocks (rounded cards, avatars, pill buttons). All views should build controls through this class
/// so the whole window looks the same.
/// </summary>
internal static class TeamsTheme
{
    // ── Palette (shared with the main window) ────────────────────────────────
    public static readonly IBrush BgWindow  = LlmChatWindow.BgMain;       // page background
    public static readonly IBrush BgRail    = new SolidColorBrush(Color.FromRgb(18, 18, 26));  // far-left nav rail
    public static readonly IBrush BgPanel   = LlmChatWindow.BgSidebar;    // side panels (room list)
    public static readonly IBrush BgCard    = LlmChatWindow.BgAiBubble;   // cards, incoming bubbles
    public static readonly IBrush BgHover   = LlmChatWindow.BgHoverItem;
    public static readonly IBrush BgActive  = LlmChatWindow.BgActiveItem;
    public static readonly IBrush BgInput   = LlmChatWindow.BgInput;
    public static readonly IBrush Divider   = LlmChatWindow.ColDivider;
    public static readonly IBrush Text      = LlmChatWindow.ColText;
    public static readonly IBrush Muted     = LlmChatWindow.ColMuted;
    public static readonly IBrush Accent    = LlmChatWindow.ColAccent;    // 5865F2
    public static readonly IBrush AccentSoft = new SolidColorBrush(Color.FromArgb(60, 88, 101, 242));
    public static readonly IBrush OwnBubble = LlmChatWindow.BgUserBubble; // my messages
    public static readonly IBrush Danger    = new SolidColorBrush(Color.FromRgb(224, 96, 96));
    public static readonly IBrush Success   = new SolidColorBrush(Color.FromRgb(67, 181, 129));
    public static readonly IBrush Warn      = new SolidColorBrush(Color.FromRgb(230, 190, 80));

    public static readonly CornerRadius RadiusSmall = new(8);
    public static readonly CornerRadius RadiusCard  = new(12);
    public static readonly CornerRadius RadiusPill  = new(999);

    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets, Segoe UI Emoji");

    // ── Colours ──────────────────────────────────────────────────────────────

    public static Color ParseColor(string? hex, Color fallback)
        => !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out Color c) ? c : fallback;

    public static SolidColorBrush Brush(string? hex) => new(ParseColor(hex, Color.FromRgb(88, 101, 242)));

    private static readonly Color[] AvatarColors =
    {
        Color.FromRgb(88, 101, 242), Color.FromRgb(67, 181, 129), Color.FromRgb(229, 162, 60), Color.FromRgb(224, 96, 126),
        Color.FromRgb(59, 167, 217), Color.FromRgb(167, 120, 224), Color.FromRgb(226, 120, 75), Color.FromRgb(111, 191, 115),
    };

    /// <summary>Same text always gives the same colour (stable avatar colours).</summary>
    public static Color ColorFor(string? key)
    {
        int h = 17;
        foreach (char ch in key ?? "") h = unchecked(h * 31 + ch);
        return AvatarColors[(h & 0x7fffffff) % AvatarColors.Length];
    }

    // ── Text helpers ─────────────────────────────────────────────────────────

    public static string Initials(string? name)
    {
        string[] parts = (name ?? "").Split(new[] { ' ', '\u3000', ',', '.', '-', '_', '@' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        if (parts.Length == 1) return parts[0][..1].ToUpperInvariant();
        return (parts[0][..1] + parts[^1][..1]).ToUpperInvariant();
    }

    /// <summary>"now", "5 min", "14:32", "Yesterday", "Mon", "12 Nov", "12 Nov 2025".</summary>
    public static string RelativeTime(DateTimeOffset utc)
    {
        DateTime local = utc.ToLocalTime().DateTime;
        DateTime now = DateTime.Now;
        TimeSpan age = now - local;
        if (age < TimeSpan.FromSeconds(45) && age > TimeSpan.FromSeconds(-45)) return "now";
        if (local.Date == now.Date) return age < TimeSpan.FromMinutes(60) && age > TimeSpan.Zero ? $"{(int)age.TotalMinutes} min" : local.ToString("HH:mm");
        if (local.Date == now.Date.AddDays(-1)) return "Yesterday";
        if ((now.Date - local.Date).TotalDays < 7) return local.ToString("ddd");
        return local.Year == now.Year ? local.ToString("d MMM") : local.ToString("d MMM yyyy");
    }

    /// <summary>"Today", "Yesterday" or "Thu, 12 Nov" (separator lines between days in a chat).</summary>
    public static string DayLabel(DateTime localDate)
    {
        DateTime today = DateTime.Today;
        if (localDate.Date == today) return "Today";
        if (localDate.Date == today.AddDays(-1)) return "Yesterday";
        return localDate.Year == today.Year ? localDate.ToString("ddd, d MMM") : localDate.ToString("ddd, d MMM yyyy");
    }

    // ── Controls ─────────────────────────────────────────────────────────────

    public static TextBlock Label(string text, double size = 13, IBrush? brush = null, FontWeight weight = FontWeight.Normal, bool wrap = false)
        => new()
        {
            Text = text,
            FontSize = size,
            Foreground = brush ?? Text,
            FontWeight = weight,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

    /// <summary>Round avatar with initials (no photo, no network).</summary>
    public static Control Avatar(string? name, double size = 36, string? colorKey = null)
    {
        Color c = ColorFor(colorKey ?? name);
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(c),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = Initials(name),
                FontSize = Math.Max(9, size * 0.38),
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    /// <summary>Rounded card with a soft border.</summary>
    public static Border Card(Control child, Thickness? padding = null, IBrush? background = null)
        => new()
        {
            Background = background ?? BgCard,
            BorderBrush = Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = RadiusCard,
            Padding = padding ?? new Thickness(14),
            Child = child,
        };

    /// <summary>Filled accent button (main action).</summary>
    public static Button PrimaryButton(string text, double fontSize = 13)
    {
        var b = new Button
        {
            Content = text,
            FontSize = fontSize,
            Padding = new Thickness(16, 8),
            CornerRadius = RadiusSmall,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiTheme.StyleButton(b, Accent, Brushes.White);
        return b;
    }

    /// <summary>Quiet button with a card background (secondary action).</summary>
    public static Button SecondaryButton(string text, double fontSize = 13)
    {
        var b = new Button
        {
            Content = text,
            FontSize = fontSize,
            Padding = new Thickness(14, 8),
            CornerRadius = RadiusSmall,
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiTheme.StyleButton(b, BgCard, Text, hoverBackground: BgHover, pressedBackground: BgActive, borderBrush: Divider);
        return b;
    }

    /// <summary>Flat transparent button; shows a background only on hover. Good for list rows and toolbars.</summary>
    public static Button GhostButton(object content, string? tip = null, double fontSize = 13, Thickness? padding = null)
    {
        var b = new Button
        {
            Content = content,
            FontSize = fontSize,
            Padding = padding ?? new Thickness(10, 6),
            CornerRadius = RadiusSmall,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        UiTheme.StyleLinkButton(b, Text);
        if (tip != null) ToolTip.SetTip(b, tip);
        return b;
    }

    /// <summary>Small square icon button (emoji / glyph text).</summary>
    public static Button IconButton(string glyph, string tip, double size = 34)
    {
        Button b = GhostButton(glyph, tip, 15, new Thickness(0));
        b.Width = size;
        b.Height = size;
        b.CornerRadius = new CornerRadius(size / 2);
        return b;
    }

    /// <summary>Dark rounded text box with an accent border on focus.</summary>
    public static TextBox Input(string watermark = "", bool multiline = false, double fontSize = 13)
    {
        var t = new TextBox
        {
            Watermark = watermark,
            FontSize = fontSize,
            Padding = new Thickness(12, 9),
            CornerRadius = RadiusSmall,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        UiTheme.StyleTextBox(t, BgInput, Text, borderBrush: Divider, focusBorderBrush: Accent);
        return t;
    }

    /// <summary>Small pill label, for example an unread counter or a tag.</summary>
    public static Border Badge(string text, IBrush? background = null, IBrush? foreground = null, double size = 11)
        => new()
        {
            Background = background ?? Accent,
            CornerRadius = RadiusPill,
            Padding = new Thickness(7, 1),
            MinWidth = 18,
            Child = new TextBlock
            {
                Text = text,
                FontSize = size,
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground ?? Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };

    /// <summary>Centered "nothing here" hint with a big glyph.</summary>
    public static Control EmptyState(string glyph, string title, string hint)
        => new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6,
            MaxWidth = 340,
            Children =
            {
                new TextBlock { Text = glyph, FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Muted },
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Text, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = hint, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            },
        };

    /// <summary>Red text line for errors (hidden until you set Text + IsVisible).</summary>
    public static TextBlock ErrorLine()
        => new() { FontSize = 12, Foreground = Danger, TextWrapping = TextWrapping.Wrap, IsVisible = false };
}
