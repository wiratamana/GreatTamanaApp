using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>One node of the small HTML tree (a tag, or a piece of text when <see cref="Tag"/> is empty).</summary>
internal sealed class HtmlNode
{
    public string Tag = "";
    public string Text = "";
    public readonly Dictionary<string, string> Attrs = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<HtmlNode> Children = new();

    public string Attr(string name) => Attrs.TryGetValue(name, out string? v) ? v : "";
}

/// <summary>
/// Tiny, forgiving HTML reader for Teams message bodies. It is not a full HTML parser: it only builds
/// a tree of tags / attributes / text so the message can be drawn with Avalonia controls.
/// Unknown or broken markup never throws; it just ends up as text or is ignored.
/// </summary>
internal static class MiniHtml
{
    private static readonly Regex TagRegex = new(
        @"<(/?)([a-zA-Z][a-zA-Z0-9:-]*)((?:""[^""]*""|'[^']*'|[^>""'])*)>", RegexOptions.Compiled);

    private static readonly Regex AttrRegex = new(
        @"([a-zA-Z_:][-a-zA-Z0-9_:.]*)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+)))?", RegexOptions.Compiled);

    private static readonly Regex CommentRegex = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
    {
        "br", "hr", "img", "meta", "link", "input", "wbr", "col",
    };

    public static HtmlNode Parse(string html)
    {
        var root = new HtmlNode { Tag = "#root" };
        var stack = new List<HtmlNode> { root };
        html = CommentRegex.Replace(html ?? "", "");

        int pos = 0;
        foreach (Match m in TagRegex.Matches(html))
        {
            if (m.Index > pos) AddText(stack[^1], html.Substring(pos, m.Index - pos));
            pos = m.Index + m.Length;

            string tag = m.Groups[2].Value.ToLowerInvariant();
            if (m.Groups[1].Length > 0)
            {
                // Closing tag: close the nearest open tag with this name. A stray closing tag is ignored.
                for (int i = stack.Count - 1; i > 0; i--)
                {
                    if (stack[i].Tag != tag) continue;
                    stack.RemoveRange(i, stack.Count - i);
                    break;
                }
                continue;
            }

            string rest = m.Groups[3].Value;
            var node = new HtmlNode { Tag = tag };
            foreach (Match a in AttrRegex.Matches(rest))
            {
                string value = a.Groups[2].Success ? a.Groups[2].Value
                    : a.Groups[3].Success ? a.Groups[3].Value
                    : a.Groups[4].Success ? a.Groups[4].Value : "";
                node.Attrs[a.Groups[1].Value] = WebUtility.HtmlDecode(value);
            }

            stack[^1].Children.Add(node);
            if (!VoidTags.Contains(tag) && !rest.TrimEnd().EndsWith('/')) stack.Add(node);
        }

        if (pos < html.Length) AddText(stack[^1], html.Substring(pos));
        return root;
    }

    private static void AddText(HtmlNode parent, string raw)
    {
        if (raw.Length == 0) return;
        parent.Children.Add(new HtmlNode { Text = WebUtility.HtmlDecode(raw) });
    }
}

/// <summary>
/// Draws the HTML body of a Teams message the way Teams does: paragraphs, line breaks, bold / italic / strike,
/// clickable links, @mentions, reply quotes (the grey card with name + preview), lists, tables, code, reactions.
/// </summary>
internal static class RichMessageBuilder
{
    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Whitespace = new(@"[ \t\r\n]+", RegexOptions.Compiled);

    private static readonly SolidColorBrush LinkOnOwn = new(Color.FromRgb(214, 232, 255));
    private static readonly SolidColorBrush LinkOnOther = new(Color.FromRgb(122, 167, 255));
    private static readonly SolidColorBrush QuoteBg = new(Color.FromArgb(46, 0, 0, 0));
    private static readonly SolidColorBrush QuoteBorder = new(Color.FromArgb(48, 255, 255, 255));
    private static readonly SolidColorBrush CodeBg = new(Color.FromArgb(70, 0, 0, 0));
    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Courier New");

    private static Cursor? _hand;
    private static Cursor? _ibeam;

    private readonly record struct Fmt(bool Bold, bool Italic, bool Strike, bool Underline, bool Code, bool Mention, bool Muted,
        string? Url, double Scale)
    {
        public static Fmt Plain => new(false, false, false, false, false, false, false, null, 1.0);
    }

    private sealed record Seg(string Text, Fmt F);

    // ── Entry point ──────────────────────────────────────────────────────────

    /// <summary>Builds the controls of one message body. Returns null when there is nothing to show or the HTML could not be drawn
    /// (the caller then falls back to plain text).</summary>
    public static Control? BuildBody(string html, bool mine, double baseSize, IBrush foreground)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        try
        {
            HtmlNode root = MiniHtml.Parse(html);
            var ctx = new Ctx(mine, baseSize, foreground);
            ctx.RenderChildren(root.Children, Fmt.Plain);
            ctx.Flush();
            return ctx.Collect();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The reaction pills ("👍 2") under a message. Returns null when there are none.</summary>
    public static Control? BuildReactions(TeamsMessage m, string? selfId)
    {
        if (m.Reactions.Count == 0) return null;

        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (TeamsReaction r in m.Reactions)
        {
            if (r.UserIds.Count == 0) continue;
            bool byMe = !string.IsNullOrEmpty(selfId) && r.UserIds.Any(u => string.Equals(u, selfId, StringComparison.OrdinalIgnoreCase));

            var pill = new Border
            {
                Background = byMe ? TeamsTheme.AccentSoft : TeamsTheme.BgHover,
                BorderBrush = byMe ? TeamsTheme.Accent : TeamsTheme.Divider,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1),
                Margin = new Thickness(0, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = ReactionGlyph(r.Key) + (r.UserIds.Count > 1 ? " " + r.UserIds.Count : " 1"),
                    FontSize = 12,
                    Foreground = TeamsTheme.Text,
                },
            };
            ToolTip.SetTip(pill, $"{r.Key} · {r.UserIds.Count}");
            wrap.Children.Add(pill);
        }

        return wrap.Children.Count == 0 ? null : wrap;
    }

    /// <summary>Short text that tells when reactions changed (used to know if a message must be drawn again).</summary>
    public static string ReactionSignature(TeamsMessage m)
        => m.Reactions.Count == 0 ? "" : string.Join(",", m.Reactions.Select(r => r.Key + ":" + string.Join("+", r.UserIds)));

    private static string ReactionGlyph(string key) => key.ToLowerInvariant() switch
    {
        "like" => "👍",
        "heart" => "❤️",
        "laugh" => "😆",
        "surprised" => "😮",
        "sad" => "😢",
        "angry" => "😠",
        "skull" => "💀",
        "hug" => "🤗",
        "yes" => "👍",
        "no" => "👎",
        "clap" => "👏",
        "fire" => "🔥",
        "party" => "🎉",
        _ => "🙂",
    };

    // ── Build context ────────────────────────────────────────────────────────

    private sealed class Ctx
    {
        private readonly List<Control> _blocks = new();
        private readonly List<Seg> _segs = new();
        private readonly bool _mine;
        private readonly double _size;
        private readonly IBrush _fore;

        public Ctx(bool mine, double size, IBrush fore)
        {
            _mine = mine;
            _size = size;
            _fore = fore;
        }

        private Ctx Child() => new(_mine, _size, _fore);

        /// <summary>All finished blocks as one control (null when empty).</summary>
        public Control? Collect()
        {
            if (_blocks.Count == 0) return null;
            if (_blocks.Count == 1) return _blocks[0];
            var panel = new StackPanel { Spacing = 3 };
            foreach (Control c in _blocks) panel.Children.Add(c);
            return panel;
        }

        private Control? BuildPanel(IEnumerable<HtmlNode> nodes, Fmt f)
        {
            Ctx sub = Child();
            sub.RenderChildren(nodes, f);
            sub.Flush();
            return sub.Collect();
        }

        // ── Walk ─────────────────────────────────────────────────────────────

        public void RenderChildren(IEnumerable<HtmlNode> nodes, Fmt f)
        {
            foreach (HtmlNode n in nodes)
            {
                if (n.Tag.Length == 0)
                {
                    AddText(n.Text, f);
                    continue;
                }

                switch (n.Tag)
                {
                    case "br":
                        _segs.Add(new Seg("\n", f));
                        break;

                    case "img":
                        AddImage(n, f);
                        break;

                    case "b":
                    case "strong":
                        RenderChildren(n.Children, f with { Bold = true });
                        break;

                    case "i":
                    case "em":
                    case "cite":
                        RenderChildren(n.Children, f with { Italic = true });
                        break;

                    case "u":
                    case "ins":
                        RenderChildren(n.Children, f with { Underline = true });
                        break;

                    case "s":
                    case "strike":
                    case "del":
                        RenderChildren(n.Children, f with { Strike = true });
                        break;

                    case "code":
                    case "kbd":
                    case "samp":
                    case "tt":
                        RenderChildren(n.Children, f with { Code = true });
                        break;

                    case "a":
                    {
                        string href = n.Attr("href");
                        bool web = Uri.TryCreate(href, UriKind.Absolute, out Uri? uri) &&
                                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
                        RenderChildren(n.Children, web ? f with { Url = href } : f);
                        break;
                    }

                    case "span":
                        RenderChildren(n.Children, n.Attr("itemtype").Contains("Mention", StringComparison.OrdinalIgnoreCase)
                            ? f with { Mention = true }
                            : f);
                        break;

                    case "h1":
                    case "h2":
                    case "h3":
                    case "h4":
                    case "h5":
                    case "h6":
                    {
                        Flush();
                        double scale = n.Tag switch { "h1" => 1.5, "h2" => 1.3, "h3" => 1.15, _ => 1.05 };
                        RenderChildren(n.Children, f with { Bold = true, Scale = scale });
                        Flush();
                        break;
                    }

                    case "ul":
                    case "ol":
                        Flush();
                        _blocks.Add(BuildList(n, f));
                        break;

                    case "li": // list item outside of a list
                    {
                        Flush();
                        Control? c = BuildPanel(n.Children, f);
                        if (c != null) _blocks.Add(c);
                        break;
                    }

                    case "blockquote":
                    {
                        Flush();
                        Control? c = BuildQuote(n, f);
                        if (c != null) _blocks.Add(c);
                        break;
                    }

                    case "pre":
                    {
                        Flush();
                        Control? c = BuildCodeBlock(n);
                        if (c != null) _blocks.Add(c);
                        break;
                    }

                    case "table":
                    {
                        Flush();
                        Control? c = BuildTable(n, f);
                        if (c != null) _blocks.Add(c);
                        break;
                    }

                    case "hr":
                        Flush();
                        _blocks.Add(new Border { Height = 1, Background = QuoteBorder, Margin = new Thickness(0, 4) });
                        break;

                    case "attachment":
                    case "script":
                    case "style":
                    case "head":
                    case "meta":
                    case "title":
                        break; // files are shown as chips; the rest has nothing to draw

                    default:
                        if (IsReply(n))
                        {
                            Flush();
                            Control? c = BuildQuote(n, f);
                            if (c != null) _blocks.Add(c);
                        }
                        else if (IsBlockTag(n.Tag))
                        {
                            Flush();
                            RenderChildren(n.Children, f);
                            Flush();
                        }
                        else
                        {
                            RenderChildren(n.Children, f);
                        }
                        break;
                }
            }
        }

        private static bool IsBlockTag(string tag) => tag is "p" or "div" or "section" or "article" or "center" or "header" or "footer"
            or "main" or "aside" or "nav" or "figure" or "figcaption" or "address" or "dl" or "dt" or "dd" or "tr";

        private static bool IsReply(HtmlNode n)
            => n.Attr("itemtype").Contains("schema.skype.com/Reply", StringComparison.OrdinalIgnoreCase);

        // ── Text ─────────────────────────────────────────────────────────────

        private void AddText(string raw, Fmt f)
        {
            if (raw.Length == 0) return;
            string t = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            t = Whitespace.Replace(t, " ");
            if (t.StartsWith(' ') && (_segs.Count == 0 || _segs[^1].Text.EndsWith(' ') || _segs[^1].Text.EndsWith('\n')))
                t = t[1..];
            if (t.Length == 0) return;

            if (f.Url != null)
            {
                _segs.Add(new Seg(t, f));
                return;
            }

            // Plain web addresses become links too (Teams does the same).
            int pos = 0;
            foreach (Match mt in UrlRegex.Matches(t))
            {
                string url = mt.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '"');
                if (url.Length < 10) continue;
                if (mt.Index > pos) _segs.Add(new Seg(t.Substring(pos, mt.Index - pos), f));
                _segs.Add(new Seg(url, f with { Url = url }));
                pos = mt.Index + url.Length;
            }

            if (pos < t.Length) _segs.Add(new Seg(t.Substring(pos), f));
        }

        private void AddImage(HtmlNode n, Fmt f)
        {
            string alt = n.Attr("alt");
            if (alt.Length == 0) alt = n.Attr("title");
            bool emoji = n.Attr("itemtype").Contains("Emoji", StringComparison.OrdinalIgnoreCase);
            if (alt.Length > 0 && (emoji || alt.Length <= 8))
            {
                _segs.Add(new Seg(alt, f));
                return;
            }

            // Pictures need a sign-in to download, so only a marker is shown.
            _segs.Add(new Seg("🖼 " + (alt.Length > 0 ? alt : "image"), f with { Muted = true, Italic = true }));
        }

        /// <summary>Turns the collected pieces of text into one text block (and clears them).</summary>
        public void Flush()
        {
            if (_segs.Count == 0) return;
            var segs = new List<Seg>(_segs);
            _segs.Clear();
            bool hadBreak = segs.Any(s => s.Text.Contains('\n'));

            // Trim the end (spaces and line breaks) and the start (spaces) of the block.
            for (int i = segs.Count - 1; i >= 0; i--)
            {
                string t = segs[i].Text.TrimEnd(' ', '\n');
                if (t.Length == 0)
                {
                    segs.RemoveAt(i);
                    continue;
                }
                segs[i] = segs[i] with { Text = t };
                break;
            }

            while (segs.Count > 0)
            {
                string t = segs[0].Text.TrimStart(' ');
                if (t.Length == 0)
                {
                    segs.RemoveAt(0);
                    continue;
                }
                segs[0] = segs[0] with { Text = t };
                break;
            }

            if (segs.Count == 0)
            {
                if (!hadBreak) return;
                segs.Add(new Seg("\u00A0", Fmt.Plain)); // a paragraph that holds only a line break = one blank line
            }

            _blocks.Add(MakeTextBlock(segs));
        }

        private Control MakeTextBlock(List<Seg> segs)
        {
            var tb = new SelectableTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = _size,
                Foreground = _fore,
            };

            var ranges = new List<(int Start, int End, string Url)>();
            int pos = 0;
            foreach (Seg s in segs)
            {
                Fmt f = s.F;
                var run = new Run(s.Text);
                if (f.Bold) run.FontWeight = FontWeight.Bold;
                if (f.Italic) run.FontStyle = FontStyle.Italic;
                if (Math.Abs(f.Scale - 1.0) > 0.001) run.FontSize = _size * f.Scale;
                if (f.Code)
                {
                    run.FontFamily = CodeFont;
                    run.Background = CodeBg;
                }
                if (f.Muted) run.Foreground = TeamsTheme.Muted;

                bool link = f.Url != null;
                if (link) run.Foreground = _mine ? LinkOnOwn : LinkOnOther;
                if (f.Mention)
                {
                    run.Foreground = _mine ? LinkOnOwn : LinkOnOther;
                    run.FontWeight = FontWeight.SemiBold;
                }

                bool underline = f.Underline || link;
                if (underline && f.Strike)
                {
                    var both = new TextDecorationCollection
                    {
                        new TextDecoration { Location = TextDecorationLocation.Underline },
                        new TextDecoration { Location = TextDecorationLocation.Strikethrough },
                    };
                    run.TextDecorations = both;
                }
                else if (underline)
                {
                    run.TextDecorations = TextDecorations.Underline;
                }
                else if (f.Strike)
                {
                    run.TextDecorations = TextDecorations.Strikethrough;
                }

                tb.Inlines!.Add(run);
                if (link) ranges.Add((pos, pos + s.Text.Length, f.Url!));
                pos += s.Text.Length;
            }

            if (ranges.Count > 0) AttachLinkHandlers(tb, ranges);
            return tb;
        }

        // ── Blocks ───────────────────────────────────────────────────────────

        private Control BuildList(HtmlNode list, Fmt f)
        {
            bool ordered = list.Tag == "ol";
            int number = int.TryParse(list.Attr("start"), out int start) ? start : 1;
            var panel = new StackPanel { Spacing = 2, Margin = new Thickness(2, 0, 0, 0) };

            foreach (HtmlNode li in list.Children)
            {
                if (li.Tag != "li") continue;

                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                var bullet = new TextBlock
                {
                    Text = ordered ? number + "." : "•",
                    FontSize = _size,
                    Foreground = _fore,
                    MinWidth = 18,
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                Control content = BuildPanel(li.Children, f) ?? new Border();
                Grid.SetColumn(bullet, 0);
                Grid.SetColumn(content, 1);
                row.Children.Add(bullet);
                row.Children.Add(content);
                panel.Children.Add(row);
                number++;
            }

            return panel;
        }

        private Control? BuildQuote(HtmlNode quote, Fmt f)
        {
            if (IsReply(quote))
            {
                Control? card = BuildReplyCard(quote);
                if (card != null) return card;
            }

            Control? inner = BuildPanel(quote.Children, f);
            if (inner == null) return null;
            return new Border
            {
                BorderBrush = QuoteBorder,
                BorderThickness = new Thickness(3, 0, 0, 0),
                Padding = new Thickness(10, 2, 0, 2),
                Child = inner,
            };
        }

        /// <summary>The grey card Teams shows above a reply: name of the author and a short preview of the original message.</summary>
        private Control? BuildReplyCard(HtmlNode quote)
        {
            string name = "";
            string preview = "";
            Find(quote);
            if (name.Length == 0 && preview.Length == 0) return null;

            void Find(HtmlNode n)
            {
                foreach (HtmlNode c in n.Children)
                {
                    string prop = c.Attr("itemprop");
                    if (prop == "mri" && name.Length == 0) name = PlainText(c);
                    else if (prop == "preview" && preview.Length == 0) preview = PlainText(c);
                    else Find(c);
                }
            }

            var stack = new StackPanel { Spacing = 2 };
            if (name.Length > 0)
                stack.Children.Add(new TextBlock
                {
                    Text = name,
                    FontSize = Math.Max(11, _size - 1),
                    FontWeight = FontWeight.SemiBold,
                    Foreground = _fore,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            if (preview.Length > 0)
                stack.Children.Add(new TextBlock
                {
                    Text = preview,
                    FontSize = Math.Max(11, _size - 1),
                    Foreground = _fore,
                    Opacity = 0.9,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 4,
                });

            return new Border
            {
                Background = QuoteBg,
                BorderBrush = QuoteBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6),
                Margin = new Thickness(0, 2),
                Child = stack,
            };
        }

        private static Control? BuildCodeBlock(HtmlNode pre)
        {
            string code = RawText(pre).Trim('\n', '\r');
            if (code.Length == 0) return null;
            return new Border
            {
                Background = CodeBg,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8),
                Margin = new Thickness(0, 2),
                Child = new SelectableTextBlock
                {
                    Text = code,
                    FontFamily = CodeFont,
                    FontSize = 12.5,
                    Foreground = TeamsTheme.Text,
                },
            };
        }

        private Control? BuildTable(HtmlNode table, Fmt f)
        {
            var rows = new List<List<HtmlNode>>();
            CollectRows(table, rows);
            if (rows.Count == 0) return null;

            int cols = rows.Max(r => r.Count);
            if (cols == 0) return null;

            var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            for (int r = 0; r < rows.Count; r++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            for (int r = 0; r < rows.Count; r++)
            {
                for (int c = 0; c < rows[r].Count; c++)
                {
                    HtmlNode cell = rows[r][c];
                    Fmt cf = cell.Tag == "th" ? f with { Bold = true } : f;
                    var box = new Border
                    {
                        BorderBrush = QuoteBorder,
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(8, 4),
                        Child = BuildPanel(cell.Children, cf),
                    };
                    Grid.SetRow(box, r);
                    Grid.SetColumn(box, c);
                    grid.Children.Add(box);
                }
            }

            return grid;
        }

        private static void CollectRows(HtmlNode n, List<List<HtmlNode>> rows)
        {
            foreach (HtmlNode c in n.Children)
            {
                if (c.Tag == "tr")
                    rows.Add(c.Children.Where(x => x.Tag is "td" or "th").ToList());
                else if (c.Tag is "thead" or "tbody" or "tfoot")
                    CollectRows(c, rows);
            }
        }
    }

    // ── Text helpers ─────────────────────────────────────────────────────────

    /// <summary>Text of a node with all white space collapsed (for one-line labels).</summary>
    private static string PlainText(HtmlNode n)
    {
        var sb = new StringBuilder();
        AppendText(n, sb, keepBreaks: false);
        return Whitespace.Replace(sb.ToString(), " ").Replace('\u00A0', ' ').Trim();
    }

    /// <summary>Text of a node with line breaks and spaces kept (for code blocks).</summary>
    private static string RawText(HtmlNode n)
    {
        var sb = new StringBuilder();
        AppendText(n, sb, keepBreaks: true);
        return sb.ToString().Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static void AppendText(HtmlNode n, StringBuilder sb, bool keepBreaks)
    {
        foreach (HtmlNode c in n.Children)
        {
            if (c.Tag.Length == 0) sb.Append(c.Text);
            else if (c.Tag == "br") sb.Append(keepBreaks ? '\n' : ' ');
            else AppendText(c, sb, keepBreaks);
        }
    }

    // ── Links ────────────────────────────────────────────────────────────────

    /// <summary>A plain click (no drag selection) on a link opens it. The click position is hit-tested inside the text layout.</summary>
    private static void AttachLinkHandlers(SelectableTextBlock tb, List<(int Start, int End, string Url)> ranges)
    {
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
            if (url != null) MessageBubbleBuilder.OpenUrl(url);
        };
    }
}
