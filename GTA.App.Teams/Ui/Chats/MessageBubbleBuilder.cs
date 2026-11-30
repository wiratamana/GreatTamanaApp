using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>One message on screen (the row control plus the handles needed to resize / highlight it).</summary>
internal sealed class MessageRow
{
    private readonly Border _flash;
    private readonly Border _bubble;

    public MessageRow(TeamsMessage message, Border flash, Border bubble)
    {
        Message = message;
        _flash = flash;
        _bubble = bubble;
    }

    public TeamsMessage Message { get; }

    public Control Root => _flash;

    public void SetMaxBubbleWidth(double width) => _bubble.MaxWidth = width;

    /// <summary>Highlights the row for a moment (used when a notification points to this message).</summary>
    public async void Flash()
    {
        try
        {
            _flash.Background = TeamsTheme.AccentSoft;
            await Task.Delay(1800);
            _flash.Background = Brushes.Transparent;
        }
        catch
        {
            // the control may be gone already
        }
    }
}

/// <summary>Builds the visual of one chat message (bubble, avatar, sender name, links, file chips) and day separators.</summary>
internal static class MessageBubbleBuilder
{
    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly SolidColorBrush LinkOnOwn = new(Color.FromRgb(214, 232, 255));
    private static readonly SolidColorBrush LinkOnOther = new(Color.FromRgb(122, 167, 255));
    private static readonly SolidColorBrush OwnTimeBrush = new(Color.FromArgb(185, 255, 255, 255));

    private static Cursor? _hand;
    private static Cursor? _ibeam;

    /// <summary>Builds one message row.</summary>
    /// <param name="showHeader">First message of a run from the same sender: shows avatar + name (group chats) and more space above.</param>
    /// <param name="showSender">Group-like room: others get an avatar column and a name.</param>
    public static MessageRow Build(TeamsMessage m, bool mine, bool showHeader, bool showSender, double maxWidth,
        TeamsHub hub, Action<TeamsMessage> onEdit)
    {
        bool hasText = !string.IsNullOrWhiteSpace(m.Text);

        // ── Bubble content ────────────────────────────────────────────────
        var content = new StackPanel { Spacing = 4 };
        if (hasText)
            content.Children.Add(BuildText(m.Text.Trim(), mine ? Brushes.White : TeamsTheme.Text, mine));

        foreach (TeamsFileInfo f in m.Files)
            content.Children.Add(BuildFileChip(f, mine));

        if (!hasText && m.Files.Count == 0)
            content.Children.Add(new TextBlock
            {
                Text = "(no text)",
                FontSize = 12,
                FontStyle = FontStyle.Italic,
                Foreground = mine ? OwnTimeBrush : TeamsTheme.Muted,
            });

        content.Children.Add(new TextBlock
        {
            Text = m.TimeUtc.ToLocalTime().ToString("HH:mm"),
            FontSize = 10.5,
            Foreground = mine ? OwnTimeBrush : TeamsTheme.Muted,
            HorizontalAlignment = HorizontalAlignment.Right,
        });

        // Small corner on the side of the sender for the first bubble of a run.
        CornerRadius radius = mine
            ? new CornerRadius(14, showHeader ? 4 : 14, 14, 14)
            : new CornerRadius(showHeader ? 4 : 14, 14, 14, 14);

        var bubble = new Border
        {
            Background = mine ? TeamsTheme.OwnBubble : TeamsTheme.BgCard,
            CornerRadius = radius,
            Padding = new Thickness(12, 8, 12, 6),
            MaxWidth = maxWidth,
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = content,
        };
        ToolTip.SetTip(bubble, m.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        bubble.ContextMenu = BuildMenu(m, mine, hasText, hub, onEdit);

        // ── Column next to the avatar: optional name line + bubble ────────
        var column = new StackPanel { Spacing = 3, HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        if (showHeader && showSender && !mine)
        {
            string who = string.IsNullOrWhiteSpace(m.SenderName) ? "Unknown" : m.SenderName;
            column.Children.Add(new TextBlock
            {
                Text = who,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(TeamsTheme.ColorFor(who)),
                Margin = new Thickness(2, 0, 0, 0),
            });
        }
        column.Children.Add(bubble);

        // ── Row ───────────────────────────────────────────────────────────
        Control body;
        if (mine || !showSender)
        {
            body = column;
        }
        else
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            Control avatar = showHeader
                ? TeamsTheme.Avatar(m.SenderName, 34, string.IsNullOrEmpty(m.SenderId) ? m.SenderName : m.SenderId)
                : new Border { Width = 34, Height = 34 };
            avatar.VerticalAlignment = VerticalAlignment.Top;
            avatar.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(avatar, 0);
            Grid.SetColumn(column, 1);
            grid.Children.Add(avatar);
            grid.Children.Add(column);
            body = grid;
        }

        var flash = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, showHeader ? 10 : 1, 16, 1),
            Child = body,
        };
        return new MessageRow(m, flash, bubble);
    }

    /// <summary>"Today" / "Yesterday" / date, with a line on both sides.</summary>
    public static Control DaySeparator(DateTime localDate)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
            Margin = new Thickness(24, 16, 24, 6),
        };
        var left = new Border { Height = 1, Background = TeamsTheme.Divider, VerticalAlignment = VerticalAlignment.Center };
        var right = new Border { Height = 1, Background = TeamsTheme.Divider, VerticalAlignment = VerticalAlignment.Center };
        var pill = new Border
        {
            Background = TeamsTheme.BgCard,
            CornerRadius = TeamsTheme.RadiusPill,
            Padding = new Thickness(12, 3),
            Margin = new Thickness(10, 0),
            Child = new TextBlock
            {
                Text = TeamsTheme.DayLabel(localDate),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = TeamsTheme.Muted,
            },
        };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(pill, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(pill);
        grid.Children.Add(right);
        return grid;
    }

    /// <summary>Opens a web link in the default browser. Only http / https is allowed.</summary>
    public static void OpenUrl(string? url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // no browser / blocked: nothing useful to tell the user
        }
    }

    // ── Pieces ───────────────────────────────────────────────────────────────

    private static Control BuildText(string text, IBrush foreground, bool mine)
    {
        var tb = new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
            Foreground = foreground,
        };

        var ranges = new List<(int Start, int End, string Url)>();
        int pos = 0;
        foreach (Match mt in UrlRegex.Matches(text))
        {
            string url = mt.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '"');
            if (url.Length < 10) continue;

            if (mt.Index > pos) tb.Inlines!.Add(new Run(text.Substring(pos, mt.Index - pos)));
            tb.Inlines!.Add(new Run(url)
            {
                Foreground = mine ? LinkOnOwn : LinkOnOther,
                TextDecorations = TextDecorations.Underline,
            });
            ranges.Add((mt.Index, mt.Index + url.Length, url));
            pos = mt.Index + url.Length;
        }

        if (ranges.Count == 0)
        {
            tb.Text = text;
            return tb;
        }

        if (pos < text.Length) tb.Inlines!.Add(new Run(text.Substring(pos)));

        // A plain click (no drag selection) on a link opens it. Hit-test the click position inside the text layout.
        string? UrlAt(PointerEventArgs e)
        {
            int index = tb.TextLayout.HitTestPoint(e.GetPosition(tb)).TextPosition;
            foreach ((int start, int end, string url) in ranges)
                if (index >= start && index < end) return url;
            return null;
        }

        tb.PointerMoved += (_, e) =>
        {
            _hand ??= new Cursor(StandardCursorType.Hand);
            _ibeam ??= new Cursor(StandardCursorType.Ibeam);
            Cursor wanted = UrlAt(e) != null ? _hand : _ibeam;
            if (!ReferenceEquals(tb.Cursor, wanted)) tb.Cursor = wanted;
        };
        tb.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            if (tb.SelectionStart != tb.SelectionEnd) return; // the user selected text
            string? url = UrlAt(e);
            if (url != null) OpenUrl(url);
        };
        return tb;
    }

    private static Control BuildFileChip(TeamsFileInfo file, bool mine)
    {
        string name = string.IsNullOrWhiteSpace(file.Name) ? "file" : file.Name;
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = "📎  " + name,
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 300,
            },
            Padding = new Thickness(10, 6),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        IBrush bg = mine ? new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)) : TeamsTheme.BgHover;
        IBrush hover = mine ? new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)) : TeamsTheme.BgActive;
        UiTheme.StyleButton(btn, bg, mine ? Brushes.White : TeamsTheme.Text, hoverBackground: hover, pressedBackground: hover);
        ToolTip.SetTip(btn, string.IsNullOrWhiteSpace(file.Url) ? name : "Open " + name);
        btn.IsEnabled = !string.IsNullOrWhiteSpace(file.Url);
        btn.Click += (_, _) => OpenUrl(file.Url);
        return btn;
    }

    private static ContextMenu BuildMenu(TeamsMessage m, bool mine, bool hasText, TeamsHub hub, Action<TeamsMessage> onEdit)
    {
        var menu = new ContextMenu { Background = TeamsTheme.BgCard, BorderBrush = TeamsTheme.Divider };

        if (hasText)
        {
            var copy = new MenuItem { Header = "📋  Copy text" };
            copy.Click += async (_, _) =>
            {
                try
                {
                    var clipboard = hub.Window.Clipboard;
                    if (clipboard != null) await clipboard.SetTextAsync(m.Text);
                }
                catch
                {
                    // clipboard busy
                }
            };
            menu.Items.Add(copy);
        }

        if (mine && hasText && m.Files.Count == 0)
        {
            var edit = new MenuItem { Header = "✎  Edit message" };
            edit.Click += (_, _) => onEdit(m);
            menu.Items.Add(edit);
        }

        return menu;
    }
}
