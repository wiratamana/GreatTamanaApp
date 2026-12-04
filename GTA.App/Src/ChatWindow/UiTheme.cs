using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace GTA.App;

internal static class UiTheme
{
    // ── Button ────────────────────────────────────────────────────────────────

    /// <summary>Re-skins a Button for every interaction state so it never falls back to the light theme.</summary>
    public static void StyleButton(
        Button   button,
        IBrush   background,
        IBrush   foreground,
        IBrush?  hoverBackground    = null,
        IBrush?  pressedBackground  = null,
        IBrush?  disabledBackground = null,
        IBrush?  hoverForeground    = null,
        IBrush?  pressedForeground  = null,
        IBrush?  disabledForeground = null,
        IBrush?  borderBrush        = null)
    {
        var hoverBg    = hoverBackground    ?? Lighten(background, 0.18);
        var pressedBg  = pressedBackground  ?? Darken(background, 0.18);
        var disabledBg = disabledBackground ?? LlmChatWindow.ColDisabled;
        var disabledFg = disabledForeground ?? LlmChatWindow.ColMuted;
        var border     = borderBrush        ?? Brushes.Transparent;

        // Local values — authoritative for the NORMAL state.
        button.Background = background;
        button.Foreground = foreground;

        // Resource overrides cover every non-normal pseudo-class state.
        var res = button.Resources;
        res["ButtonBackground"]            = background;
        res["ButtonBackgroundPointerOver"] = hoverBg;
        res["ButtonBackgroundPressed"]     = pressedBg;
        res["ButtonBackgroundDisabled"]    = disabledBg;

        res["ButtonForeground"]            = foreground;
        res["ButtonForegroundPointerOver"] = hoverForeground   ?? foreground;
        res["ButtonForegroundPressed"]     = pressedForeground ?? foreground;
        res["ButtonForegroundDisabled"]    = disabledFg;

        res["ButtonBorderBrush"]            = border;
        res["ButtonBorderBrushPointerOver"] = border;
        res["ButtonBorderBrushPressed"]     = border;
        res["ButtonBorderBrushDisabled"]    = border;
    }

    /// <summary>Styles a flat, transparent "link"-style toggle/action button.</summary>
    public static void StyleLinkButton(
        Button  button,
        IBrush  foreground,
        IBrush? hoverBackground   = null,
        IBrush? pressedBackground = null)
    {
        StyleButton(
            button,
            background:         Brushes.Transparent,
            foreground:         foreground,
            hoverBackground:    hoverBackground   ?? LlmChatWindow.BgHoverItem,
            pressedBackground:  pressedBackground ?? LlmChatWindow.BgActiveItem,
            disabledBackground: Brushes.Transparent,
            hoverForeground:    foreground,
            pressedForeground:  foreground,
            disabledForeground: LlmChatWindow.ColMuted);
    }

    // ── ComboBox ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Re-skins a ComboBox (box and drop-down popup) so it never falls back to the light theme.
    /// Modern look: rounded box, subtle border that turns accent-coloured on hover/open,
    /// a rounded floating drop-down with padding, and rounded "pill" items with an accent-tinted selection.
    /// </summary>
    public static void StyleComboBox(
        ComboBox combo,
        IBrush   background,
        IBrush   foreground,
        IBrush?  hoverBackground   = null,
        IBrush?  pressedBackground = null,
        IBrush?  borderBrush       = null)
    {
        var hoverBg   = hoverBackground   ?? Lighten(background, 0.18);
        var pressedBg = pressedBackground ?? Darken(background, 0.18);
        var border    = borderBrush ?? LlmChatWindow.ColDivider;

        var accentColor   = ToColor(LlmChatWindow.ColAccent);
        var accent        = LlmChatWindow.ColAccent;
        var hoverBorder   = Lighten(border, 0.35);
        var dropDownBg    = Darken(background, 0.12);                           // popup sits a bit darker than the box
        var itemHoverBg   = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)); // soft white veil
        var itemSelectedBg      = new SolidColorBrush(Color.FromArgb(0x40, accentColor.R, accentColor.G, accentColor.B));
        var itemSelectedHoverBg = new SolidColorBrush(Color.FromArgb(0x55, accentColor.R, accentColor.G, accentColor.B));

        // ── The closed box ────────────────────────────────────────────────
        combo.Background      = background;
        combo.Foreground      = foreground;
        combo.BorderBrush     = border;
        combo.BorderThickness = new Thickness(1);
        combo.CornerRadius    = new CornerRadius(8);
        combo.Padding         = new Thickness(12, 6, 10, 6);
        combo.MinHeight       = 32;

        var res = combo.Resources;
        res["ComboBoxBackground"]            = background;
        res["ComboBoxBackgroundPointerOver"] = hoverBg;
        res["ComboBoxBackgroundPressed"]     = background;   // keep calm while the popup is open
        res["ComboBoxBackgroundFocused"]     = background;
        res["ComboBoxBackgroundUnfocused"]   = background;
        res["ComboBoxBackgroundDisabled"]    = LlmChatWindow.ColDisabled;

        res["ComboBoxForeground"]            = foreground;
        res["ComboBoxForegroundFocused"]     = foreground;
        res["ComboBoxForegroundDisabled"]    = LlmChatWindow.ColMuted;

        res["ComboBoxBorderBrush"]               = border;
        res["ComboBoxBorderBrushPointerOver"]    = hoverBorder;
        res["ComboBoxBorderBrushPressed"]        = accent;   // popup open
        res["ComboBoxBorderBrushFocused"]        = accent;
        res["ComboBoxBorderBrushFocusedPointerOver"] = accent;
        res["ComboBoxBorderBrushDisabled"]       = border;

        res["ComboBoxDropDownGlyphForeground"]   = Lighten(LlmChatWindow.ColMuted, 0.5);   // the little chevron (bright enough to see)

        // ── The drop-down popup ───────────────────────────────────────────
        res["ComboBoxDropDownBackground"]            = dropDownBg;
        res["ComboBoxDropDownBackgroundPointerOver"] = dropDownBg;
        res["ComboBoxDropDownBorderBrush"]           = border;
        res["ComboBoxDropdownBorderThickness"]       = new Thickness(1);
        res["ComboBoxDropdownBorderPadding"]         = new Thickness(4);   // air between popup edge and items
        res["OverlayCornerRadius"]                   = new CornerRadius(10);

        // ── The items ─────────────────────────────────────────────────────
        res["ComboBoxItemBackground"]                     = Brushes.Transparent;
        res["ComboBoxItemBackgroundPointerOver"]          = itemHoverBg;
        res["ComboBoxItemBackgroundPressed"]              = itemHoverBg;
        res["ComboBoxItemBackgroundSelected"]             = itemSelectedBg;
        res["ComboBoxItemBackgroundSelectedPointerOver"]  = itemSelectedHoverBg;
        res["ComboBoxItemBackgroundSelectedPressed"]      = itemSelectedHoverBg;
        res["ComboBoxItemForeground"]                     = foreground;
        res["ComboBoxItemForegroundPointerOver"]          = foreground;
        res["ComboBoxItemForegroundPressed"]              = foreground;
        res["ComboBoxItemForegroundSelected"]             = Brushes.White;
        res["ComboBoxItemForegroundSelectedPointerOver"]  = Brushes.White;
        res["ComboBoxItemForegroundSelectedPressed"]      = Brushes.White;
        res["ComboBoxPlaceholderForeground"]              = LlmChatWindow.ColMuted;

        // Rounded "pill" items with a small gap between them. A local Style beats the Fluent control theme.
        combo.Styles.Add(new Style(x => x.OfType<ComboBoxItem>())
        {
            Setters =
            {
                new Setter(ComboBoxItem.CornerRadiusProperty, new CornerRadius(6)),
                new Setter(ComboBoxItem.PaddingProperty,      new Thickness(10, 7, 10, 7)),
                new Setter(ComboBoxItem.MarginProperty,       new Thickness(0, 1, 0, 1)),
                new Setter(ComboBoxItem.MinHeightProperty,    30.0),
            },
        });
    }

    // ── TextBox ───────────────────────────────────────────────────────────────

    /// <summary>Re-skins a TextBox for hover/focus so it never falls back to the light theme.</summary>
    public static void StyleTextBox(
        TextBox textBox,
        IBrush  background,
        IBrush  foreground,
        IBrush? hoverBackground      = null,
        IBrush? focusBackground      = null,
        IBrush? borderBrush          = null,
        IBrush? focusBorderBrush     = null,
        IBrush? watermarkForeground  = null)
    {
        var hoverBg = hoverBackground  ?? Lighten(background, 0.10);
        var focusBg = focusBackground  ?? background;
        var border  = borderBrush      ?? LlmChatWindow.ColDivider;
        var focusBd = focusBorderBrush ?? LlmChatWindow.ColAccent;

        textBox.Background  = background;
        textBox.Foreground  = foreground;
        textBox.BorderBrush = border;
        textBox.CaretBrush  = foreground;

        var res = textBox.Resources;
        res["TextControlBackground"]            = background;
        res["TextControlBackgroundPointerOver"] = hoverBg;
        res["TextControlBackgroundFocused"]     = focusBg;
        res["TextControlBackgroundDisabled"]    = LlmChatWindow.ColDisabled;

        res["TextControlForeground"]            = foreground;
        res["TextControlForegroundPointerOver"] = foreground;
        res["TextControlForegroundFocused"]     = foreground;
        res["TextControlForegroundDisabled"]    = LlmChatWindow.ColMuted;

        res["TextControlBorderBrush"]            = border;
        res["TextControlBorderBrushPointerOver"] = border;
        res["TextControlBorderBrushFocused"]     = focusBd;

        res["TextControlPlaceholderForeground"]         = watermarkForeground ?? LlmChatWindow.ColMuted;
        res["TextControlPlaceholderForegroundPointerOver"] = watermarkForeground ?? LlmChatWindow.ColMuted;
        res["TextControlPlaceholderForegroundFocused"]     = watermarkForeground ?? LlmChatWindow.ColMuted;
    }

    // ── Expander ──────────────────────────────────────────────────────────────

    /// <summary>Re-skins an Expander (header and content area) so it never falls back to the light theme.</summary>
    public static void StyleExpander(
        Expander expander,
        IBrush   headerBackground,
        IBrush   headerForeground,
        IBrush   contentBackground,
        IBrush?  headerHoverBackground   = null,
        IBrush?  headerPressedBackground = null,
        IBrush?  borderBrush             = null)
    {
        var hoverBg   = headerHoverBackground   ?? Lighten(headerBackground, 0.12);
        var pressedBg = headerPressedBackground ?? Darken(headerBackground, 0.12);
        var border    = borderBrush ?? LlmChatWindow.ColDivider;

        expander.Background  = headerBackground;
        expander.Foreground  = headerForeground;
        expander.BorderBrush = border;

        var res = expander.Resources;
        res["ExpanderHeaderBackground"]            = headerBackground;
        res["ExpanderHeaderBackgroundPointerOver"] = hoverBg;
        res["ExpanderHeaderBackgroundPressed"]     = pressedBg;
        res["ExpanderHeaderBackgroundDisabled"]    = headerBackground;

        res["ExpanderHeaderForeground"]            = headerForeground;
        res["ExpanderHeaderForegroundDisabled"]    = LlmChatWindow.ColMuted;

        res["ExpanderHeaderBorderBrush"]            = border;
        res["ExpanderHeaderBorderBrushPointerOver"] = border;
        res["ExpanderHeaderBorderBrushPressed"]     = border;
        res["ExpanderHeaderBorderBrushDisabled"]    = border;

        res["ExpanderContentBackground"] = contentBackground;
        res["ExpanderContentBorderBrush"] = border;
        res["ExpanderDropDownBackground"] = contentBackground;
    }

    // ── CheckBox ──────────────────────────────────────────────────────────────

    /// <summary>Re-skins a CheckBox for every check and interaction state.</summary>
    public static void StyleCheckBox(
        CheckBox checkBox,
        IBrush   foreground,
        IBrush?  accentBrush        = null,
        IBrush?  glyphForeground    = null,
        IBrush?  borderBrush        = null,
        IBrush?  disabledForeground = null)
    {
        var accent      = accentBrush        ?? LlmChatWindow.ColAccent;
        var glyph       = glyphForeground     ?? Brushes.White;
        var border      = borderBrush         ?? LlmChatWindow.ColMuted;
        var hoverBorder = Lighten(border, 0.25);
        var accentHover = Lighten(accent, 0.15);
        var accentPress = Darken(accent, 0.15);
        var disabledFg  = disabledForeground  ?? LlmChatWindow.ColMuted;
        var disabledBg  = LlmChatWindow.ColDisabled;

        // Local value — authoritative for the NORMAL/idle state.
        checkBox.Foreground = foreground;

        var res = checkBox.Resources;

        // ── Label text (every check-state × every pointer-state) ──────────
        foreach (string state in new[] { "Unchecked", "Checked", "Indeterminate" })
        {
            res[$"CheckBoxForeground{state}"]             = foreground;
            res[$"CheckBoxForeground{state}PointerOver"]  = foreground;
            res[$"CheckBoxForeground{state}Pressed"]      = foreground;
            res[$"CheckBoxForeground{state}Disabled"]     = disabledFg;

            res[$"CheckBoxBackground{state}"]              = Brushes.Transparent;
            res[$"CheckBoxBackground{state}PointerOver"]   = Brushes.Transparent;
            res[$"CheckBoxBackground{state}Pressed"]       = Brushes.Transparent;
            res[$"CheckBoxBackground{state}Disabled"]      = Brushes.Transparent;
        }

        // ── The little box itself: border / fill / checkmark glyph ────────
        res["CheckBoxBorderBrushUnchecked"]            = border;
        res["CheckBoxBorderBrushUncheckedPointerOver"] = hoverBorder;
        res["CheckBoxBorderBrushUncheckedPressed"]     = hoverBorder;
        res["CheckBoxBorderBrushUncheckedDisabled"]    = disabledBg;
        res["CheckBoxBorderBrushChecked"]              = accent;
        res["CheckBoxBorderBrushCheckedPointerOver"]   = accentHover;
        res["CheckBoxBorderBrushCheckedPressed"]       = accentPress;
        res["CheckBoxBorderBrushCheckedDisabled"]      = disabledBg;
        res["CheckBoxBorderBrushIndeterminate"]            = accent;
        res["CheckBoxBorderBrushIndeterminatePointerOver"] = accentHover;
        res["CheckBoxBorderBrushIndeterminatePressed"]     = accentPress;
        res["CheckBoxBorderBrushIndeterminateDisabled"]    = disabledBg;

        res["CheckBoxCheckBackgroundStrokeUnchecked"]            = border;
        res["CheckBoxCheckBackgroundStrokeUncheckedPointerOver"] = hoverBorder;
        res["CheckBoxCheckBackgroundStrokeUncheckedPressed"]     = hoverBorder;
        res["CheckBoxCheckBackgroundStrokeUncheckedDisabled"]    = disabledBg;
        res["CheckBoxCheckBackgroundStrokeCheckedPointerOver"]   = accentHover;
        res["CheckBoxCheckBackgroundStrokeCheckedPressed"]       = accentPress;
        res["CheckBoxCheckBackgroundStrokeCheckedDisabled"]      = disabledBg;
        res["CheckBoxCheckBackgroundStrokeIndeterminate"]            = accent;
        res["CheckBoxCheckBackgroundStrokeIndeterminatePointerOver"] = accentHover;
        res["CheckBoxCheckBackgroundStrokeIndeterminatePressed"]     = accentPress;
        res["CheckBoxCheckBackgroundStrokeIndeterminateDisabled"]    = disabledBg;

        res["CheckBoxCheckBackgroundFillUnchecked"]            = Brushes.Transparent;
        res["CheckBoxCheckBackgroundFillUncheckedPointerOver"] = Lighten(LlmChatWindow.BgCodeBlock, 0.15);
        res["CheckBoxCheckBackgroundFillUncheckedPressed"]     = Lighten(LlmChatWindow.BgCodeBlock, 0.25);
        res["CheckBoxCheckBackgroundFillUncheckedDisabled"]    = disabledBg;
        res["CheckBoxCheckBackgroundFillChecked"]              = accent;
        res["CheckBoxCheckBackgroundFillCheckedPointerOver"]   = accentHover;
        res["CheckBoxCheckBackgroundFillCheckedPressed"]       = accentPress;
        res["CheckBoxCheckBackgroundFillCheckedDisabled"]      = disabledBg;
        res["CheckBoxCheckBackgroundFillIndeterminate"]            = accent;
        res["CheckBoxCheckBackgroundFillIndeterminatePointerOver"] = accentHover;
        res["CheckBoxCheckBackgroundFillIndeterminatePressed"]     = accentPress;
        res["CheckBoxCheckBackgroundFillIndeterminateDisabled"]    = disabledBg;

        res["CheckBoxCheckGlyphForegroundUnchecked"]            = Brushes.Transparent;
        res["CheckBoxCheckGlyphForegroundUncheckedPointerOver"] = Brushes.Transparent;
        res["CheckBoxCheckGlyphForegroundUncheckedPressed"]     = Brushes.Transparent;
        res["CheckBoxCheckGlyphForegroundUncheckedDisabled"]    = Brushes.Transparent;
        res["CheckBoxCheckGlyphForegroundChecked"]              = glyph;
        res["CheckBoxCheckGlyphForegroundCheckedPointerOver"]   = glyph;
        res["CheckBoxCheckGlyphForegroundCheckedPressed"]       = glyph;
        res["CheckBoxCheckGlyphForegroundCheckedDisabled"]      = glyph;
        res["CheckBoxCheckGlyphForegroundIndeterminate"]            = glyph;
        res["CheckBoxCheckGlyphForegroundIndeterminatePointerOver"] = glyph;
        res["CheckBoxCheckGlyphForegroundIndeterminatePressed"]     = glyph;
        res["CheckBoxCheckGlyphForegroundIndeterminateDisabled"]    = glyph;
    }

    // ── Colour math ───────────────────────────────────────────────────────────

    /// <summary>Moves the brush colour toward white by amount (0..1).</summary>
    public static SolidColorBrush Lighten(IBrush brush, double amount) =>
        new(LightenColor(ToColor(brush), amount));

    /// <summary>Moves the brush colour toward black by amount (0..1).</summary>
    public static SolidColorBrush Darken(IBrush brush, double amount) =>
        new(DarkenColor(ToColor(brush), amount));

    private static Color ToColor(IBrush brush) =>
        brush is ISolidColorBrush solid ? solid.Color : Colors.Gray;

    private static Color LightenColor(Color c, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        byte r = (byte)Math.Clamp(c.R + (255 - c.R) * amount, 0, 255);
        byte g = (byte)Math.Clamp(c.G + (255 - c.G) * amount, 0, 255);
        byte b = (byte)Math.Clamp(c.B + (255 - c.B) * amount, 0, 255);
        return Color.FromArgb(c.A, r, g, b);
    }

    private static Color DarkenColor(Color c, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        byte r = (byte)Math.Clamp(c.R * (1.0 - amount), 0, 255);
        byte g = (byte)Math.Clamp(c.G * (1.0 - amount), 0, 255);
        byte b = (byte)Math.Clamp(c.B * (1.0 - amount), 0, 255);
        return Color.FromArgb(c.A, r, g, b);
    }
}
