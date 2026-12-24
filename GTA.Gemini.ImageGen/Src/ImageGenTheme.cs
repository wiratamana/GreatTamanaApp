using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace GTA.Gemini.ImageGen;

/// <summary>
/// Dark palette and control styling helpers matching GTA.App's main window theme,
/// kept self-contained inside GTA.Gemini.ImageGen so this project never depends on GTA.App.
/// </summary>
internal static class ImageGenTheme
{
    public static readonly SolidColorBrush BgMain       = new(Color.FromRgb(22,  22,  30));
    public static readonly SolidColorBrush BgSurface    = new(Color.FromRgb(31,  31,  43));
    public static readonly SolidColorBrush BgInput      = new(Color.FromRgb(28,  28,  38));
    public static readonly SolidColorBrush BgCanvas     = new(Color.FromRgb(16,  16,  24));
    public static readonly SolidColorBrush BgCard       = new(Color.FromRgb(44,  44,  60));
    public static readonly SolidColorBrush BgHoverItem  = new(Color.FromRgb(48,  48,  65));
    public static readonly SolidColorBrush BgActiveItem = new(Color.FromRgb(60,  60,  80));
    public static readonly SolidColorBrush ColDivider   = new(Color.FromRgb(55,  55,  72));
    public static readonly SolidColorBrush ColText      = new(Color.FromRgb(225, 225, 235));
    public static readonly SolidColorBrush ColMuted     = new(Color.FromRgb(145, 145, 170));
    public static readonly SolidColorBrush ColDisabled  = new(Color.FromRgb(42,  42,  56));
    public static readonly SolidColorBrush ColAccent    = new(Color.FromRgb(138, 86,  214)); // purple accent for ImageGen
    public static readonly SolidColorBrush ColPrimary   = new(Color.FromRgb(88,  101, 242));
    public static readonly SolidColorBrush ColTeal      = new(Color.FromRgb(45,  150, 160));
    public static readonly SolidColorBrush ColDanger    = new(Color.FromRgb(190, 50,  50));
    public static readonly SolidColorBrush ColErrorText = new(Color.FromRgb(255, 120, 120));
    public static readonly SolidColorBrush ColSuccess   = new(Color.FromRgb(110, 225, 165));

    public static void StyleButton(
        Button  button,
        IBrush  background,
        IBrush  foreground,
        IBrush? hoverBackground    = null,
        IBrush? pressedBackground  = null,
        IBrush? disabledBackground = null,
        IBrush? disabledForeground = null,
        IBrush? borderBrush        = null)
    {
        var hoverBg    = hoverBackground    ?? Lighten(background, 0.16);
        var pressedBg  = pressedBackground  ?? Darken(background, 0.16);
        var disabledBg = disabledBackground ?? ColDisabled;
        var disabledFg = disabledForeground ?? ColMuted;
        var border     = borderBrush        ?? Brushes.Transparent;

        button.Background = background;
        button.Foreground = foreground;

        var res = button.Resources;
        res["ButtonBackground"]            = background;
        res["ButtonBackgroundPointerOver"] = hoverBg;
        res["ButtonBackgroundPressed"]     = pressedBg;
        res["ButtonBackgroundDisabled"]    = disabledBg;

        res["ButtonForeground"]            = foreground;
        res["ButtonForegroundPointerOver"] = foreground;
        res["ButtonForegroundPressed"]     = foreground;
        res["ButtonForegroundDisabled"]    = disabledFg;

        res["ButtonBorderBrush"]            = border;
        res["ButtonBorderBrushPointerOver"] = border;
        res["ButtonBorderBrushPressed"]     = border;
        res["ButtonBorderBrushDisabled"]    = border;
    }

    public static void StyleTextBox(TextBox box)
    {
        box.Background      = BgInput;
        box.Foreground      = ColText;
        box.CaretBrush      = ColText;
        box.BorderBrush     = ColDivider;
        box.BorderThickness = new Thickness(1);
        box.CornerRadius    = new CornerRadius(8);

        var focusBorder = ColAccent;
        var res = box.Resources;
        res["TextControlBackground"]            = BgInput;
        res["TextControlBackgroundPointerOver"] = BgInput;
        res["TextControlBackgroundFocused"]     = BgInput;
        res["TextControlBackgroundDisabled"]    = ColDisabled;

        res["TextControlForeground"]            = ColText;
        res["TextControlForegroundPointerOver"] = ColText;
        res["TextControlForegroundFocused"]     = ColText;
        res["TextControlForegroundDisabled"]    = ColMuted;

        res["TextControlPlaceholderForeground"]            = ColMuted;
        res["TextControlPlaceholderForegroundPointerOver"] = ColMuted;
        res["TextControlPlaceholderForegroundFocused"]     = ColMuted;

        res["TextControlBorderBrush"]            = ColDivider;
        res["TextControlBorderBrushPointerOver"] = Lighten(ColDivider, 0.25);
        res["TextControlBorderBrushFocused"]     = focusBorder;
    }

    public static void StyleLockedComboBox(ComboBox combo)
    {
        combo.IsEnabled       = false;
        combo.Background      = ColDisabled;
        combo.Foreground      = ColText;
        combo.BorderBrush     = ColDivider;
        combo.BorderThickness = new Thickness(1);
        combo.CornerRadius    = new CornerRadius(8);
        combo.Padding         = new Thickness(12, 7, 10, 7);
        combo.MinHeight       = 34;

        var res = combo.Resources;
        res["ComboBoxBackground"]         = ColDisabled;
        res["ComboBoxBackgroundDisabled"] = ColDisabled;
        res["ComboBoxForeground"]         = ColText;
        res["ComboBoxForegroundDisabled"] = ColText;
        res["ComboBoxBorderBrush"]        = ColDivider;
        res["ComboBoxBorderBrushDisabled"] = ColDivider;
        res["ComboBoxDropDownGlyphForegroundDisabled"] = ColMuted;
    }

    private static SolidColorBrush Lighten(IBrush brush, double factor)
    {
        Color c = brush is ISolidColorBrush s ? s.Color : Colors.Gray;
        byte r = (byte)Math.Clamp(c.R + (255 - c.R) * factor, 0, 255);
        byte g = (byte)Math.Clamp(c.G + (255 - c.G) * factor, 0, 255);
        byte b = (byte)Math.Clamp(c.B + (255 - c.B) * factor, 0, 255);
        return new SolidColorBrush(Color.FromArgb(c.A, r, g, b));
    }

    private static SolidColorBrush Darken(IBrush brush, double factor)
    {
        Color c = brush is ISolidColorBrush s ? s.Color : Colors.Gray;
        byte r = (byte)Math.Clamp(c.R * (1 - factor), 0, 255);
        byte g = (byte)Math.Clamp(c.G * (1 - factor), 0, 255);
        byte b = (byte)Math.Clamp(c.B * (1 - factor), 0, 255);
        return new SolidColorBrush(Color.FromArgb(c.A, r, g, b));
    }
}
