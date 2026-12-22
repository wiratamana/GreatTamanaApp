#if CO_WORKER_USE
using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// CO_WORKER_USE only. Settings window with two parts:
///  1. The account credentials. Every service has its OWN ID / e-mail and password:
///     Jira, Outlook, Teams, IBM Cloud, Box.
///     Each card can optionally REUSE the login of another card ("Use login from": Enter manually / Same as ...).
///     The choice is saved as cred_&lt;name&gt;_usesame and followed by <see cref="CredentialManager"/> at load time.
///     Passwords use a masked TextBox (PasswordChar; Avalonia has no PasswordBox control) and are never pre-filled.
///     Values are saved, encrypted, to Credentials\my_credentials.dat through <see cref="SecureCredentialStore"/>.
///     That file is optional: it is created by the first Save. The API keys (Azure, Google) are NOT here: they are in app_credentials.dat.
///  2. An additional system prompt (free text, empty by default). It is added AFTER the built-in system prompt.
///     Saved to Credentials\additional_system_prompt.txt through <see cref="AdditionalPromptStore"/>.
/// One Save button saves both parts.
/// </summary>
public sealed class SettingsWindow : Window
{
    private sealed class CredentialRow
    {
        /// <summary>Account name = middle part of the keys: cred_&lt;Name&gt;_id / _password / _usesame.</summary>
        public required string Name      { get; init; }
        public required string Title     { get; init; }
        public required string Hint      { get; init; }
        public required string Icon      { get; init; }
        public required string IdLabel   { get; init; }
        public required string PwLabel   { get; init; }
        public required Color  Tint      { get; init; }

        public string IdKey => "cred_" + Name + "_id";
        public string PwKey => "cred_" + Name + "_password";

        public TextBox   IdBox { get; set; } = null!;
        public TextBox   PwBox { get; set; } = null!;
        public Border    BadgeBorder { get; set; } = null!;
        public TextBlock BadgeText   { get; set; } = null!;
        public bool HadPassword { get; set; }

        /// <summary>"Use login from" drop-down. Item 0 = "Enter manually", the others = "Same as &lt;other card&gt;".</summary>
        public ComboBox ReuseBox { get; set; } = null!;
        /// <summary>Cards that can be chosen, index-aligned with ReuseBox items (index 0 is always null = manual).</summary>
        public List<CredentialRow?> Sources { get; } = new();

        /// <summary>The card whose login is reused, or null when the user types the login here.</summary>
        public CredentialRow? SelectedSource =>
            ReuseBox != null && ReuseBox.SelectedIndex > 0 && ReuseBox.SelectedIndex < Sources.Count
                ? Sources[ReuseBox.SelectedIndex]
                : null;
    }

    // ── Colours: brighter than the rest of the app on purpose, so everything is easy to read ──
    private static readonly SolidColorBrush TxtBright      = new(Color.FromRgb(244, 245, 252));   // titles, typed text
    private static readonly SolidColorBrush TxtBody        = new(Color.FromRgb(212, 216, 234));   // hints, descriptions
    private static readonly SolidColorBrush TxtCaption     = new(Color.FromRgb(200, 206, 234));   // field captions
    private static readonly SolidColorBrush TxtPlaceholder = new(Color.FromRgb(160, 166, 196));   // empty-box hint text
    private static readonly SolidColorBrush TxtSection     = new(Color.FromRgb(176, 184, 225));   // section labels
    private static readonly SolidColorBrush ColError       = new(Color.FromRgb(255, 140, 140));

    private static readonly Color ColOkColor   = Color.FromRgb(120, 220, 155);
    private static readonly Color ColWarnColor = Color.FromRgb(245, 195, 100);
    private static readonly Color ColOffColor  = Color.FromRgb(196, 200, 222);
    private static readonly Color ColLinkColor = Color.FromRgb(168, 178, 255);

    private readonly bool _storeOk;
    private readonly List<CredentialRow> _rows;
    private readonly TextBlock _messageLabel;
    private readonly Button _saveBtn;

    // Additional system prompt editor
    private readonly TextBox _promptBox;
    private readonly TextBlock _promptStatus;

    // Fallback proxy (VPN) editor
    private readonly CheckBox  _proxyEnabledBox;
    private readonly TextBox   _proxyBox;
    private readonly TextBlock _proxyStatus;
    private readonly Button    _proxyTestBtn;

    public SettingsWindow()
    {
        Title                 = "⚙ Settings";
        Width                 = 760;
        Height                = 820;
        MinWidth              = 560;
        MinHeight             = 500;
        Background            = LlmChatWindow.BgMain;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize             = true;

        // Five services. Order = the order shown on screen.
        _rows = new List<CredentialRow>
        {
            new() { Name = "jiraapitoken", Title = "Jira", Icon = "🎫", Tint = Color.FromRgb(70, 140, 250),
                    Hint = "Atlassian account e-mail + API token.",
                    IdLabel = "E-mail", PwLabel = "API token" },
            new() { Name = "primaryaccount", Title = "Outlook", Icon = "📧", Tint = Color.FromRgb(60, 160, 230),
                    Hint = "Outlook mailbox login. IBM Cloud also reads its one-time-password e-mails from this mailbox.",
                    IdLabel = "E-mail", PwLabel = "Password" },
            new() { Name = "teams", Title = "Teams", Icon = "💬", Tint = Color.FromRgb(135, 120, 235),
                    Hint = "Microsoft Teams login.",
                    IdLabel = "E-mail", PwLabel = "Password" },
            new() { Name = "ibmcloud", Title = "IBM Cloud", Icon = "☁", Tint = Color.FromRgb(90, 130, 255),
                    Hint = "IBM Cloud login. Sign-in also needs the Outlook account (one-time-password e-mail).",
                    IdLabel = "E-mail", PwLabel = "Password" },
            new() { Name = "box", Title = "Box", Icon = "📦", Tint = Color.FromRgb(80, 170, 255),
                    Hint = "Box login.",
                    IdLabel = "E-mail", PwLabel = "Password" },
        };

        // Choices of every card: "Enter manually" + "Same as <every OTHER card>".
        foreach (var row in _rows)
        {
            row.Sources.Add(null);
            foreach (var other in _rows)
                if (!ReferenceEquals(other, row))
                    row.Sources.Add(other);
        }

        // my_credentials.dat is optional: Missing is fine (Save creates it). A damaged file is backed up and replaced by Save.
        _storeOk = true;
        bool storeOk = _storeOk;

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 16), Spacing = 12 };

        // ── Title + intro ─────────────────────────────────────────────────────
        root.Children.Add(new TextBlock
        {
            Text       = "Settings",
            FontSize   = 24,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
        });

        root.Children.Add(new TextBlock
        {
            Text = "Every service has its own login. You can type a separate login for each one, or choose " +
                   "\"Same as ...\" to reuse the login of another service. Fill in only the services you use. " +
                   "An empty service simply cannot be used (the AI will tell you the credential is not set). " +
                   "You can fill it in later.",
            FontSize     = 13,
            Foreground   = TxtBody,
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(MakeInfoPill("🔒  Saved encrypted in Credentials\\my_credentials.dat (created when you press Save).  " +
                                       "A password field left empty keeps the saved password. " +
                                       "The AI keys (Azure, Google) are in the app's own file and are not needed here."));

        _messageLabel = new TextBlock
        {
            FontSize     = 12,
            Foreground   = ColError,
            TextWrapping = TextWrapping.Wrap,
            IsVisible    = SecureCredentialStore.Status == SecureStoreStatus.Corrupt,
            Text         = SecureCredentialStore.Status == SecureStoreStatus.Corrupt
                           ? SecureCredentialStore.StatusMessage +
                             "  When you press Save, this file is replaced by a new one (a backup copy is kept next to it)."
                           : "",
        };
        _messageLabel.Margin = new Thickness(24, 8, 24, 0);   // shown in the fixed footer, not in the scroll area

        // ── Section: accounts ─────────────────────────────────────────────────
        root.Children.Add(MakeSectionLabel("ACCOUNTS"));

        foreach (var row in _rows)
            row.HadPassword = !string.IsNullOrEmpty(SecureCredentialStore.Get(row.PwKey));

        foreach (var row in _rows)
        {
            root.Children.Add(BuildCard(row, storeOk));
            ApplyReuseState(row);
        }

        // ── Section: network (fallback proxy for the VPN) ─────────────────────
        root.Children.Add(MakeSectionLabel("NETWORK"));

        var proxyCard  = MakeCard();
        var proxyStack = new StackPanel { Spacing = 8 };
        proxyCard.Child = proxyStack;

        proxyStack.Children.Add(new TextBlock
        {
            Text       = "Manual proxy",
            FontSize   = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = TxtBright,
        });
        proxyStack.Children.Add(new TextBlock
        {
            Text = "When ticked, the app sends its network calls (AI, Jira, Box, ...) through this proxy FIRST. " +
                   "If the proxy does not work (not reachable, refuses, 503), the app drops back to the normal order: " +
                   "the automatic Windows proxy lookup, then the VPN rules. " +
                   "Internal hosts on the Windows bypass list stay direct. Works with or without a VPN. " +
                   "Use it when the AI answers \"503 ... Web Page Blocked\" on the VPN (for example GlobalProtect at home), " +
                   "because Windows may have no proxy set there. Used from the next message on.",
            FontSize     = 12,
            Foreground   = TxtBody,
            TextWrapping = TextWrapping.Wrap,
        });

        _proxyEnabledBox = new CheckBox
        {
            Content   = "Use the manual proxy first",
            FontSize  = 13,
            Foreground = TxtBright,
            IsChecked = VpnFallbackProxyStore.EnabledFlag,
        };
        proxyStack.Children.Add(_proxyEnabledBox);

        _proxyBox = MakeTextBox(VpnFallbackProxyStore.DefaultAddress, true);
        _proxyBox.Text = VpnFallbackProxyStore.Address;
        proxyStack.Children.Add(_proxyBox);

        _proxyTestBtn = new Button
        {
            Content      = "🔎  Test this proxy",
            FontSize     = 12,
            Padding      = new Thickness(14, 6, 14, 6),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        UiTheme.StyleButton(_proxyTestBtn, LlmChatWindow.BgAiBubble, TxtBright,
            hoverBackground: LlmChatWindow.BgHoverItem, pressedBackground: LlmChatWindow.BgActiveItem,
            borderBrush: LlmChatWindow.ColDivider);
        _proxyTestBtn.Click += (_, _) => TestProxyAsync();
        proxyStack.Children.Add(_proxyTestBtn);

        _proxyStatus = new TextBlock { FontSize = 12, Foreground = TxtBody, TextWrapping = TextWrapping.Wrap };
        proxyStack.Children.Add(_proxyStatus);
        root.Children.Add(proxyCard);

        _proxyBox.TextChanged += (_, _) => UpdateProxyStatus();
        _proxyEnabledBox.IsCheckedChanged += (_, _) => UpdateProxyStatus();
        UpdateProxyStatus();

        // ── Section: additional system prompt ─────────────────────────────────
        root.Children.Add(MakeSectionLabel("AI BEHAVIOUR"));

        var promptCard = MakeCard();
        var promptStack = new StackPanel { Spacing = 8 };
        promptCard.Child = promptStack;

        promptStack.Children.Add(new TextBlock
        {
            Text       = "Additional system prompt",
            FontSize   = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = TxtBright,
        });

        promptStack.Children.Add(new TextBlock
        {
            Text = "Your own standing instructions for the AI. This text is added AFTER the built-in system prompt " +
                   "(it does not replace it) and is sent with every message. " +
                   "Example: \"Always answer in Japanese.\" Leave empty to use only the built-in prompt. " +
                   "A bad instruction can make the AI worse or unsafe. If something goes wrong, clear this box and save. " +
                   "The change is used for the next message you send.",
            FontSize     = 12,
            Foreground   = TxtBody,
            TextWrapping = TextWrapping.Wrap,
        });

        string loadError = AdditionalPromptStore.LoadError;
        if (loadError.Length > 0)
        {
            promptStack.Children.Add(new TextBlock
            {
                Text         = loadError,
                FontSize     = 12,
                Foreground   = ColError,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        _promptBox = new TextBox
        {
            Text                = AdditionalPromptStore.GetAdditional(),
            Watermark           = "(empty)",
            AcceptsReturn       = true,
            AcceptsTab          = false,
            TextWrapping        = TextWrapping.Wrap,
            MaxLength           = AdditionalPromptStore.MaxLength,
            FontSize            = 13,
            FontFamily          = new FontFamily("Consolas, Cascadia Mono, Courier New, monospace"),
            Height              = 180,
            Padding             = new Thickness(12, 10, 12, 10),
            CornerRadius        = new CornerRadius(8),
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_promptBox, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        UiTheme.StyleTextBox(_promptBox, LlmChatWindow.BgMain, TxtBright,
            borderBrush: LlmChatWindow.ColDivider, focusBorderBrush: LlmChatWindow.ColAccent,
            watermarkForeground: TxtPlaceholder);
        promptStack.Children.Add(_promptBox);

        _promptStatus = new TextBlock
        {
            FontSize     = 12,
            Foreground   = TxtBody,
            TextWrapping = TextWrapping.Wrap,
        };
        promptStack.Children.Add(_promptStatus);
        root.Children.Add(promptCard);

        _promptBox.TextChanged += (_, _) => UpdatePromptStatus();
        UpdatePromptStatus();

        // ── Footer (always visible, outside the scroll area) ──────────────────
        var cancelBtn = new Button
        {
            Content      = "Cancel",
            FontSize     = 13,
            Padding      = new Thickness(18, 8, 18, 8),
            CornerRadius = new CornerRadius(8),
        };
        UiTheme.StyleButton(cancelBtn, LlmChatWindow.BgAiBubble, TxtBright,
            hoverBackground: LlmChatWindow.BgHoverItem, pressedBackground: LlmChatWindow.BgActiveItem,
            borderBrush: LlmChatWindow.ColDivider);
        cancelBtn.Click += (_, _) => Close(false);

        _saveBtn = new Button
        {
            Content      = "💾  Save",
            FontSize     = 13,
            FontWeight   = FontWeight.SemiBold,
            Padding      = new Thickness(22, 8, 22, 8),
            CornerRadius = new CornerRadius(8),
        };
        UiTheme.StyleButton(_saveBtn, LlmChatWindow.ColAccent, Brushes.White);
        _saveBtn.Click += (_, _) => TrySave();

        var buttons = new StackPanel
        {
            Orientation         = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing             = 10,
            Margin              = new Thickness(24, 12, 24, 14),
        };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(_saveBtn);

        var footerStack = new StackPanel();
        footerStack.Children.Add(_messageLabel);
        footerStack.Children.Add(buttons);

        var footer = new Border
        {
            Background      = LlmChatWindow.BgInput,
            BorderBrush     = LlmChatWindow.ColDivider,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child           = footerStack,
        };

        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var scroll = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 0);
        Grid.SetRow(footer, 1);
        layout.Children.Add(scroll);
        layout.Children.Add(footer);

        Content = layout;

        // Never leave typed secrets sitting in the controls after the window is gone.
        Closed += (_, _) => ClearPasswordBoxes();
    }

    // ── UI building blocks ────────────────────────────────────────────────────

    private static SolidColorBrush Tinted(Color c, byte alpha) => new(Color.FromArgb(alpha, c.R, c.G, c.B));

    private static TextBlock MakeSectionLabel(string text) => new()
    {
        Text       = text,
        FontSize   = 11,
        FontWeight = FontWeight.Bold,
        Foreground = TxtSection,
        Margin     = new Thickness(2, 8, 0, 0),
    };

    private static Border MakeInfoPill(string text) => new()
    {
        Background      = Tinted(Color.FromRgb(88, 101, 242), 0x26),
        BorderBrush     = Tinted(Color.FromRgb(120, 132, 255), 0x80),
        BorderThickness = new Thickness(1),
        CornerRadius    = new CornerRadius(8),
        Padding         = new Thickness(12, 9, 12, 9),
        Child           = new TextBlock
        {
            Text         = text,
            FontSize     = 12,
            Foreground   = TxtBright,
            TextWrapping = TextWrapping.Wrap,
        },
    };

    private static Border MakeCard() => new()
    {
        Background      = LlmChatWindow.BgSidebar,
        BorderBrush     = LlmChatWindow.ColDivider,
        BorderThickness = new Thickness(1),
        CornerRadius    = new CornerRadius(12),
        Padding         = new Thickness(18, 16, 18, 16),
    };

    private static TextBox MakeTextBox(string watermark, bool enabled)
    {
        var box = new TextBox
        {
            Watermark         = watermark,
            FontSize          = 13,
            Padding           = new Thickness(12, 8, 12, 8),
            CornerRadius      = new CornerRadius(8),
            MinHeight         = 36,
            IsEnabled         = enabled,
        };
        UiTheme.StyleTextBox(box, LlmChatWindow.BgMain, TxtBright,
            borderBrush: LlmChatWindow.ColDivider, focusBorderBrush: LlmChatWindow.ColAccent,
            watermarkForeground: TxtPlaceholder);
        box.Resources["TextControlPlaceholderForegroundDisabled"] = TxtPlaceholder;
        box.Resources["TextControlForegroundDisabled"]            = TxtBody;
        return box;
    }

    private static TextBlock MakeFieldCaption(string text) => new()
    {
        Text       = text,
        FontSize   = 12,
        FontWeight = FontWeight.SemiBold,
        Foreground = TxtCaption,
        Margin     = new Thickness(2, 0, 0, 4),
    };

    /// <summary>One service card: icon, title, hint, status badge, "use login from" choice, ID + password boxes.</summary>
    private Control BuildCard(CredentialRow row, bool storeOk)
    {
        // ── Input boxes ───────────────────────────────────────────────────────
        row.IdBox = MakeTextBox(row.IdLabel, storeOk);
        row.IdBox.Text = SecureCredentialStore.Get(row.IdKey);

        row.PwBox = MakeTextBox(row.HadPassword ? "Saved - leave empty to keep" : row.PwLabel, storeOk);
        row.PwBox.PasswordChar   = '●';
        row.PwBox.RevealPassword = false;

        // 👁 button inside the password box: show / hide what was typed.
        var eye = new Button
        {
            Content         = "👁",
            FontSize        = 13,
            Padding         = new Thickness(8, 2, 8, 2),
            BorderThickness = new Thickness(0),
            Focusable       = false,
            Cursor          = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        UiTheme.StyleLinkButton(eye, TxtBody);
        ToolTip.SetTip(eye, "Show / hide the typed password");
        eye.Click += (_, _) => row.PwBox.RevealPassword = !row.PwBox.RevealPassword;
        row.PwBox.InnerRightContent = eye;

        // ── "Use login from" drop-down ────────────────────────────────────────
        row.ReuseBox = new ComboBox
        {
            Width               = 300,
            HorizontalAlignment = HorizontalAlignment.Left,
            FontSize            = 13,
            IsEnabled           = storeOk,
        };
        foreach (var src in row.Sources)
            row.ReuseBox.Items.Add(new ComboBoxItem { Content = src == null ? "Enter manually" : "Same as " + src.Title });
        UiTheme.StyleComboBox(row.ReuseBox, LlmChatWindow.BgMain, TxtBright, borderBrush: LlmChatWindow.ColDivider);
        row.ReuseBox.Resources["ComboBoxDropDownGlyphForeground"] = TxtBody;

        // Current choice from the saved link (an unknown link, e.g. the old "teamsbox", shows as manual).
        int selected = 0;
        string link = SecureCredentialStore.Get(CredentialManager.LinkKey(row.Name)).Trim();
        if (link.Length > 0)
        {
            for (int i = 1; i < row.Sources.Count; i++)
                if (string.Equals(row.Sources[i]!.Name, link, StringComparison.OrdinalIgnoreCase)) { selected = i; break; }
        }
        row.ReuseBox.SelectedIndex = selected;
        row.ReuseBox.SelectionChanged += (_, _) => ApplyReuseState(row);

        // ── Header: icon | title + hint | status badge ────────────────────────
        var iconColor = UiTheme.Lighten(new SolidColorBrush(row.Tint), 0.65);
        var icon = new Border
        {
            Width        = 40,
            Height       = 40,
            CornerRadius = new CornerRadius(10),
            Background   = Tinted(row.Tint, 0x38),
            BorderBrush  = Tinted(row.Tint, 0x88),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin       = new Thickness(0, 0, 14, 0),
            Child        = new TextBlock
            {
                Text                = row.Icon,
                FontSize            = 18,
                Foreground          = iconColor,    // some emoji draw as one-colour glyphs: keep them bright
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment   = VerticalAlignment.Center,
            },
        };

        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text       = row.Title,
            FontSize   = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text         = row.Hint,
            FontSize     = 12,
            Foreground   = TxtBody,
            TextWrapping = TextWrapping.Wrap,
        });

        row.BadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold };
        row.BadgeBorder = new Border
        {
            CornerRadius      = new CornerRadius(20),
            Padding           = new Thickness(10, 3, 10, 3),
            VerticalAlignment = VerticalAlignment.Top,
            Margin            = new Thickness(12, 0, 0, 0),
            BorderThickness   = new Thickness(1),
            Child             = row.BadgeText,
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(row.BadgeBorder, 2);
        header.Children.Add(icon);
        header.Children.Add(titleStack);
        header.Children.Add(row.BadgeBorder);

        // ── Reuse choice ──────────────────────────────────────────────────────
        var reuseCell = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        reuseCell.Children.Add(MakeFieldCaption("Use login from"));
        reuseCell.Children.Add(row.ReuseBox);

        // ── Fields: ID | password side by side ────────────────────────────────
        var idCell = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        idCell.Children.Add(MakeFieldCaption(row.IdLabel));
        idCell.Children.Add(row.IdBox);

        var pwCell = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
        pwCell.Children.Add(MakeFieldCaption(row.PwLabel));
        pwCell.Children.Add(row.PwBox);

        var fields = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Margin            = new Thickness(0, 12, 0, 0),
        };
        Grid.SetColumn(idCell, 0);
        Grid.SetColumn(pwCell, 1);
        fields.Children.Add(idCell);
        fields.Children.Add(pwCell);

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(reuseCell);
        body.Children.Add(fields);

        var card = MakeCard();
        card.Child = body;

        // Badge follows what the user types.
        row.IdBox.TextChanged += (_, _) => UpdateBadge(row);
        row.PwBox.TextChanged += (_, _) => UpdateBadge(row);

        return card;
    }

    /// <summary>
    /// When a card reuses another login, its own boxes are switched off (they are ignored while the link is set)
    /// and the badge says where the login comes from. Back to "Enter manually" switches the boxes on again.
    /// </summary>
    private void ApplyReuseState(CredentialRow row)
    {
        var src = row.SelectedSource;
        bool reuse = src != null;

        row.IdBox.IsEnabled = _storeOk && !reuse;
        row.PwBox.IsEnabled = _storeOk && !reuse;
        row.IdBox.Watermark = reuse ? $"Uses the {src!.Title} login" : row.IdLabel;
        row.PwBox.Watermark = reuse ? $"Uses the {src!.Title} login"
                                    : (row.HadPassword ? "Saved - leave empty to keep" : row.PwLabel);
        UpdateBadge(row);
    }

    /// <summary>"Same as X", "Ready" (ID and password present), "Incomplete" (only one of them), or "Not set".</summary>
    private static void UpdateBadge(CredentialRow row)
    {
        Color  c;
        string text;

        var src = row.SelectedSource;
        if (src != null)
        {
            c    = ColLinkColor;
            text = "↪  Same as " + src.Title;
        }
        else
        {
            bool idOk = !string.IsNullOrWhiteSpace(row.IdBox.Text);
            bool pwOk = !string.IsNullOrEmpty(row.PwBox.Text) || row.HadPassword;

            if (idOk && pwOk)      { c = ColOkColor;   text = "●  Ready"; }
            else if (idOk || pwOk) { c = ColWarnColor; text = "●  Incomplete"; }
            else                   { c = ColOffColor;  text = "○  Not set"; }
        }

        row.BadgeText.Text          = text;
        row.BadgeText.Foreground    = new SolidColorBrush(c);
        row.BadgeBorder.Background  = Tinted(c, 0x26);
        row.BadgeBorder.BorderBrush = Tinted(c, 0x80);
    }

    // ── Additional prompt ─────────────────────────────────────────────────────

    private void UpdatePromptStatus()
    {
        int len = AdditionalPromptStore.Normalize(_promptBox.Text).Trim().Length;
        _promptStatus.Text = len == 0
            ? "Empty: only the built-in prompt is used."
            : $"{len:N0} / {AdditionalPromptStore.MaxLength:N0} characters. Added after the built-in prompt when you press Save.";
    }

    // ── Fallback proxy ────────────────────────────────────────────────────────

    private void UpdateProxyStatus()
    {
        string text = (_proxyBox.Text ?? "").Trim();
        bool on = _proxyEnabledBox.IsChecked == true;
        _proxyBox.IsEnabled = true;

        if (text.Length == 0)
        {
            _proxyStatus.Foreground = on ? ColError : TxtBody;
            _proxyStatus.Text = on ? "The box is ticked but the address is empty: enter the proxy address, or untick the box."
                                   : "Manual proxy is off. The automatic Windows proxy lookup is used.";
            _proxyTestBtn.IsEnabled = false;
        }
        else if (!VpnFallbackProxyStore.TryParse(text, out Uri? u, out string error))
        {
            _proxyStatus.Foreground = ColError;
            _proxyStatus.Text = "This is not a usable proxy address: " + error;
            _proxyTestBtn.IsEnabled = false;
        }
        else
        {
            _proxyStatus.Foreground = TxtBody;
            _proxyStatus.Text = on
                ? "ON: will be saved as " + VpnFallbackProxyStore.Format(u!) + " and used first when you press Save."
                : "OFF: the address " + VpnFallbackProxyStore.Format(u!) + " is kept but not used (the automatic Windows proxy lookup is used).";
            _proxyTestBtn.IsEnabled = true;
        }
    }

    /// <summary>Tries a real request to the AI server through the typed proxy (tunnel + Windows login). Runs in the background.</summary>
    private void TestProxyAsync()
    {
        if (!VpnFallbackProxyStore.TryParse(_proxyBox.Text, out Uri? proxy, out _)) return;

        Uri? target = null;
        foreach (string raw in new[] { AppConfig.AZURE_BASE, "https://www.microsoft.com/" })
            if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? t) && t.Scheme == Uri.UriSchemeHttps) { target = t; break; }
        target ??= new Uri("https://www.microsoft.com/");

        _proxyTestBtn.IsEnabled = false;
        _proxyStatus.Foreground = TxtBody;
        _proxyStatus.Text = $"Testing {VpnFallbackProxyStore.Format(proxy!)} -> {target.Host} ... (up to about 15 seconds)";

        System.Threading.Tasks.Task.Run(() =>
        {
            bool ok; string detail;
            try { ok = VpnRouting.TestProxy(proxy!, target, out detail); }
            catch (Exception ex) { ok = false; detail = ex.Message; }

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _proxyTestBtn.IsEnabled = true;
                _proxyStatus.Foreground = ok ? new SolidColorBrush(ColOkColor) : ColError;
                _proxyStatus.Text = ok
                    ? $"✔ The proxy works: it carried a test request to {target.Host} ({detail}). Press Save to use it."
                    : $"✘ The proxy does NOT work from here: {detail}";
            });
        });
    }

    // ── Save ──────────────────────────────────────────────────────────────────

    /// <summary>Returns an error text when the "Same as ..." choices go around in a circle (A reuses B, B reuses A), else null.</summary>
    private string? FindReuseLoop()
    {
        foreach (var start in _rows)
        {
            var current = start;
            var path    = new List<string> { start.Title };
            for (int step = 0; step <= _rows.Count; step++)
            {
                var next = current.SelectedSource;
                if (next == null) break;
                path.Add(next.Title);
                if (ReferenceEquals(next, start))
                    return "These accounts reuse each other in a circle: " + string.Join(" → ", path) +
                           ". Choose \"Enter manually\" for one of them.";
                current = next;
            }
        }
        return null;
    }

    private void TrySave()
    {
        string? loop = FindReuseLoop();
        if (loop != null)
        {
            ShowError(loop);
            return;
        }

        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Credentials are optional: any field may stay empty. An empty ID is saved as empty.
        // An empty password field means "keep the saved password".
        if (_storeOk)
        {
            foreach (var row in _rows)
            {
                string linkKey  = CredentialManager.LinkKey(row.Name);
                var    source   = row.SelectedSource;

                if (source != null)
                {
                    // Reuse: only the link is saved. The own ID / password stay as they are (ignored while the link is set).
                    updates[linkKey] = source.Name;
                    continue;
                }

                // Enter manually: remove an old link, so the own ID / password are used again.
                if (SecureCredentialStore.Get(linkKey).Length > 0)
                    updates[linkKey] = "";

                string id = row.IdBox.Text?.Trim() ?? "";
                string pw = row.PwBox.Text ?? "";

                updates[row.IdKey] = id;
                if (pw.Length > 0)
                    updates[row.PwKey] = pw;
            }
        }

        string additional    = AdditionalPromptStore.Normalize(_promptBox.Text).Trim();
        bool   promptChanged = additional != AdditionalPromptStore.GetAdditional();

        if (additional.Length > AdditionalPromptStore.MaxLength)
        {
            ShowError($"The additional prompt is too long ({additional.Length:N0} characters). Maximum is {AdditionalPromptStore.MaxLength:N0}.");
            return;
        }

        // Manual proxy: check it first, so a typo never half-saves the window.
        string proxyText    = (_proxyBox.Text ?? "").Trim();
        bool   proxyOn      = _proxyEnabledBox.IsChecked == true;
        string proxyNew     = "";
        if (proxyText.Length > 0)
        {
            if (!VpnFallbackProxyStore.TryParse(proxyText, out Uri? pu, out string proxyError))
            {
                ShowError("Manual proxy: " + proxyError);
                return;
            }
            proxyNew = VpnFallbackProxyStore.Format(pu!);
        }
        else if (proxyOn)
        {
            ShowError("Manual proxy: the box is ticked but the address is empty. Enter the proxy address or untick the box.");
            return;
        }
        bool proxyChanged = !string.Equals(VpnFallbackProxyStore.Address, proxyNew, StringComparison.OrdinalIgnoreCase)
                            || VpnFallbackProxyStore.EnabledFlag != proxyOn;

        if (_storeOk)
        {
            try
            {
                SecureCredentialStore.Save(updates);
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogException("Settings: could not save credentials", ex);
                ShowError("Could not save credentials: " + ex.Message);
                return;
            }
            SessionFileLogger.Log("Settings: credentials saved (encrypted).");
        }

        if (promptChanged)
        {
            try
            {
                AdditionalPromptStore.Save(additional);
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogException("Settings: could not save additional prompt", ex);
                ShowError((_storeOk ? "Credentials were saved, but the additional prompt could not be saved: "
                                    : "Could not save the additional prompt: ") + ex.Message);
                return;
            }
            SessionFileLogger.Log(additional.Length == 0
                ? "Settings: additional prompt removed."
                : $"Settings: additional prompt saved ({additional.Length} characters).");
        }

        if (proxyChanged)
        {
            try
            {
                VpnFallbackProxyStore.Save(proxyNew, proxyOn);
                VpnRouting.ForgetProxyProbes();   // the next call looks again with the new proxy
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogException("Settings: could not save the manual proxy", ex);
                ShowError("Everything else was saved, but the manual proxy could not be saved: " + ex.Message);
                return;
            }
            SessionFileLogger.Log($"Settings: manual proxy {(proxyOn ? "ON" : "off")}, address '{proxyNew}'.");
        }

        Close(true);
    }

    private void ShowError(string message)
    {
        _messageLabel.Text      = message;
        _messageLabel.IsVisible = true;
    }

    private void ClearPasswordBoxes()
    {
        foreach (var row in _rows)
            row.PwBox.Text = string.Empty;
    }
}
#endif
