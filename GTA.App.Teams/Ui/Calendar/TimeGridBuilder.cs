using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>Builds the Day / Week view: day headers, an all-day strip and a scrollable hour grid with event blocks.</summary>
internal static class TimeGridBuilder
{
    public const double HourHeight = 56;
    private const double TopPad = 10;
    private const double GutterWidth = 56;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly IBrush HourLine = new SolidColorBrush(Color.FromArgb(150, 55, 55, 72));
    private static readonly IBrush HalfLine = new SolidColorBrush(Color.FromArgb(60, 55, 55, 72));
    private static readonly IBrush TodayTint = new SolidColorBrush(Color.FromArgb(22, 88, 101, 242));
    private static readonly IBrush NowBrush = new SolidColorBrush(Color.FromRgb(240, 82, 82));

    public sealed class GridResult
    {
        public required Control Root { get; init; }
        public required ScrollViewer Scroll { get; init; }

        /// <summary>Scroll position that shows "now" (or the start of the day when today is not in the range).</summary>
        public double InitialScrollY { get; init; }

        /// <summary>Moves the red "now" line. Does nothing when today is not shown.</summary>
        public Action<DateTime> UpdateNow { get; init; } = _ => { };
    }

    private sealed record Placed(PersonEvent Ev, DateTime Start, DateTime End, int Col, int Cols);

    public static GridResult Build(IReadOnlyList<DateTime> days, IReadOnlyList<PersonEvent> events, bool multiPerson,
        TeamsSettings settings, Action<PersonEvent> onEvent, Action<DateTime> onDay)
    {
        int n = Math.Max(1, days.Count);
        DateTime today = DateTime.Today;

        // ── visible hour range: the user's range, widened so no event is cut away ──
        int startHour = Math.Clamp(settings.DayStartHour, 0, 23);
        int endHour = Math.Clamp(settings.DayEndHour, startHour + 1, 24);
        foreach (PersonEvent pe in events)
        {
            if (pe.Event.IsAllDay) continue;
            foreach (DateTime day in days)
            {
                if (!CalendarRange.OverlapsDay(pe.Event, day)) continue;
                DateTime s = Max(pe.Event.Start, day);
                DateTime e = Min(CalendarRange.EffectiveEnd(pe.Event), day.AddDays(1));
                startHour = Math.Min(startHour, s.Hour);
                endHour = Math.Max(endHour, (int)Math.Ceiling((e - day).TotalHours));
            }
        }
        endHour = Math.Clamp(endHour, startHour + 1, 24);
        int hours = endHour - startHour;
        double totalHeight = hours * HourHeight + 2 * TopPad;

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };

        // ── header ──
        Grid header = ColumnsGrid(n);
        for (int i = 0; i < days.Count; i++)
        {
            Control cell = HeaderCell(days[i], days[i] == today, onDay);
            Grid.SetColumn(cell, i + 1);
            header.Children.Add(cell);
        }
        root.Children.Add(header);

        // ── all-day strip ──
        var allDayByDay = days.Select(d => events.Where(pe => pe.Event.IsAllDay && CalendarRange.OverlapsDay(pe.Event, d)).ToList()).ToList();
        if (allDayByDay.Any(l => l.Count > 0))
        {
            Grid strip = ColumnsGrid(n);
            for (int i = 0; i < days.Count; i++)
            {
                var stack = new StackPanel { Margin = new Thickness(2, 2, 2, 0) };
                foreach (PersonEvent pe in allDayByDay[i])
                    stack.Children.Add(CalendarVisuals.Pill(pe, multiPerson ? $"{pe.Event.Subject} · {CalendarVisuals.PersonShort(pe.Person)}" : pe.Event.Subject, onEvent));
                var cell = new Border
                {
                    BorderBrush = TeamsTheme.Divider,
                    BorderThickness = new Thickness(1, 0, 0, 0),
                    Child = stack,
                };
                Grid.SetColumn(cell, i + 1);
                strip.Children.Add(cell);
            }
            var label = TeamsTheme.Label("all-day", 10, TeamsTheme.Muted);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            label.VerticalAlignment = VerticalAlignment.Top;
            label.Margin = new Thickness(0, 6, 8, 0);
            strip.Children.Add(label);

            var wrap = new Border
            {
                BorderBrush = TeamsTheme.Divider,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 0, 4),
                Child = strip,
            };
            Grid.SetRow(wrap, 1);
            root.Children.Add(wrap);
        }
        else
        {
            var line = new Border { Height = 1, Background = TeamsTheme.Divider, VerticalAlignment = VerticalAlignment.Bottom };
            Grid.SetRow(line, 1);
            root.Children.Add(line);
        }

        // ── body ──
        Grid body = ColumnsGrid(n);
        body.Height = totalHeight;

        var gutter = new DayColumnPanel { TotalHeight = totalHeight };
        var lines = new DayColumnPanel { TotalHeight = totalHeight };
        for (int h = 0; h <= hours; h++)
        {
            double y = TopPad + h * HourHeight;
            {
                var tb = new TextBlock
                {
                    Text = $"{startHour + h:00}:00",
                    FontSize = 10.5,
                    Foreground = TeamsTheme.Muted,
                    TextAlignment = TextAlignment.Right,
                    Margin = new Thickness(0, 0, 8, 0),
                };
                gutter.AddFull(tb, y - 8, 16);
            }
            lines.AddFull(new Border { Height = 1, Background = HourLine }, y, 1);
            if (h < hours) lines.AddFull(new Border { Height = 1, Background = HalfLine }, y + HourHeight / 2, 1);
        }
        Grid.SetColumn(gutter, 0);
        body.Children.Add(gutter);
        Grid.SetColumn(lines, 1);
        Grid.SetColumnSpan(lines, n);
        body.Children.Add(lines);

        DayColumnPanel? todayPanel = null;

        for (int i = 0; i < days.Count; i++)
        {
            DateTime day = days[i].Date;
            DateTime gridStart = day.AddHours(startHour);
            DateTime gridEnd = day.AddHours(endHour);
            var panel = new DayColumnPanel { TotalHeight = totalHeight };

            var items = new List<(PersonEvent Ev, DateTime S, DateTime E)>();
            foreach (PersonEvent pe in events)
            {
                if (pe.Event.IsAllDay || !CalendarRange.OverlapsDay(pe.Event, day)) continue;
                DateTime s = Max(pe.Event.Start, gridStart);
                DateTime e = Min(CalendarRange.EffectiveEnd(pe.Event), gridEnd);
                if (e > s) items.Add((pe, s, e));
            }

            foreach (Placed p in Pack(items))
            {
                double top = TopPad + (p.Start - gridStart).TotalHours * HourHeight;
                double height = Math.Max(20, (p.End - p.Start).TotalHours * HourHeight - 1);
                panel.AddPacked(EventBlock(p.Ev, p.Start, p.End, height, multiPerson, onEvent), top, height, p.Col, p.Cols);
            }

            var wrapper = new Border
            {
                BorderBrush = TeamsTheme.Divider,
                BorderThickness = new Thickness(1, 0, 0, 0),
                Background = day == today ? TodayTint : null,
                Child = panel,
            };
            if (day == today) todayPanel = panel;
            Grid.SetColumn(wrapper, i + 1);
            body.Children.Add(wrapper);
        }

        // ── "now" line ──
        Action<DateTime> updateNow = _ => { };
        double initialScroll = 0;
        int todayIndex = days.ToList().FindIndex(d => d.Date == today);
        if (todayPanel != null && todayIndex >= 0)
        {
            var line = new Border { Height = 2, Background = NowBrush, IsHitTestVisible = false };
            var dot = new Ellipse { Width = 10, Height = 10, Fill = NowBrush, IsHitTestVisible = false };
            DayColumnPanel tp = todayPanel;
            DateTime gridStartToday = today.AddHours(startHour);

            double TopOf(DateTime now) => TopPad + (now - gridStartToday).TotalHours * HourHeight;
            double nowTop = TopOf(DateTime.Now);
            tp.AddFull(line, nowTop - 1, 2);
            tp.AddFixed(dot, nowTop - 5, 10, -5, 10);

            updateNow = now =>
            {
                double t = TopOf(now);
                bool inside = t >= TopPad && t <= totalHeight - TopPad;
                line.IsVisible = inside;
                dot.IsVisible = inside;
                if (inside)
                {
                    tp.Move(line, t - 1);
                    tp.Move(dot, t - 5);
                }
            };
            updateNow(DateTime.Now);
            initialScroll = Math.Max(0, nowTop - HourHeight * 1.5);
        }

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body,
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        return new GridResult { Root = root, Scroll = scroll, InitialScrollY = initialScroll, UpdateNow = updateNow };
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>Gutter column (fixed) + n equal day columns.</summary>
    private static Grid ColumnsGrid(int n)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition(GutterWidth, GridUnitType.Pixel));
        for (int i = 0; i < n; i++) g.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        return g;
    }

    private static Control HeaderCell(DateTime day, bool isToday, Action<DateTime> onDay)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Spacing = 3, Margin = new Thickness(0, 8, 0, 8) };
        stack.Children.Add(new TextBlock
        {
            Text = day.ToString("ddd", Inv).ToUpperInvariant(),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = isToday ? TeamsTheme.Accent : TeamsTheme.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            Background = isToday ? TeamsTheme.Accent : Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = day.Day.ToString(Inv),
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                Foreground = isToday ? Brushes.White : TeamsTheme.Text,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });

        string? holiday = CalendarVisuals.HolidayName(day);
        if (holiday != null)
        {
            var tag = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(40, 230, 190, 80)),
                CornerRadius = TeamsTheme.RadiusPill,
                Padding = new Thickness(8, 1),
                MaxWidth = 150,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = holiday,
                    FontSize = 10,
                    Foreground = TeamsTheme.Warn,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };
            ToolTip.SetTip(tag, holiday);
            stack.Children.Add(tag);
        }

        var cell = new Border
        {
            Background = Brushes.Transparent, // so the whole cell is clickable
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = stack,
        };
        cell.PointerPressed += (_, _) => onDay(day);
        ToolTip.SetTip(cell, "Open this day");
        return cell;
    }

    /// <summary>Column packing: overlapping events share the width of the day.</summary>
    private static List<Placed> Pack(List<(PersonEvent Ev, DateTime S, DateTime E)> items)
    {
        var sorted = items.OrderBy(x => x.S).ThenByDescending(x => x.E).ToList();
        var result = new List<Placed>();
        var colEnds = new List<DateTime>();
        var cluster = new List<(PersonEvent Ev, DateTime S, DateTime E, int Col)>();
        DateTime clusterEnd = DateTime.MinValue;

        void Flush()
        {
            int cols = Math.Max(1, colEnds.Count);
            foreach (var c in cluster) result.Add(new Placed(c.Ev, c.S, c.E, c.Col, cols));
            cluster.Clear();
            colEnds.Clear();
        }

        foreach (var it in sorted)
        {
            if (cluster.Count > 0 && it.S >= clusterEnd) Flush();

            int col = colEnds.FindIndex(end => end <= it.S);
            if (col < 0)
            {
                colEnds.Add(it.E);
                col = colEnds.Count - 1;
            }
            else
            {
                colEnds[col] = it.E;
            }
            cluster.Add((it.Ev, it.S, it.E, col));
            if (it.E > clusterEnd || cluster.Count == 1) clusterEnd = it.E;
        }
        if (cluster.Count > 0) Flush();
        return result;
    }

    private static Control EventBlock(PersonEvent pe, DateTime s, DateTime e, double height, bool multi, Action<PersonEvent> onClick)
    {
        TeamsCalendarEvent ev = pe.Event;
        Color c = CalendarVisuals.ColorOf(pe.Person);
        bool free = ev.ShowAs == "free";
        byte alpha = free ? (byte)22 : (byte)95;
        var normal = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        var hover = new SolidColorBrush(Color.FromArgb((byte)Math.Min(255, alpha + 55), c.R, c.G, c.B));

        string time = $"{s:HH:mm}–{e:HH:mm}";
        var tags = new List<string>();
        if (multi) tags.Add(CalendarVisuals.PersonShort(pe.Person));
        if (ev.ShowAs == "oof") tags.Add("OOF");
        else if (ev.ShowAs == "workingElsewhere") tags.Add("Remote");
        string tagText = tags.Count > 0 ? " · " + string.Join(" · ", tags) : "";

        var stack = new StackPanel { Spacing = 1 };
        if (height < 38)
        {
            // Too small for two lines: "09:00 Subject"
            stack.Children.Add(new TextBlock
            {
                Text = $"{s:HH:mm} {ev.Subject}{tagText}",
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(ev.Subject) ? "(no subject)" : ev.Subject,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = time + tagText,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(215, 235, 235, 245)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            });
            if (height >= 74 && ev.Location.Length > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "📍 " + ev.Location,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromArgb(200, 235, 235, 245)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                });
            }
        }

        var block = new Border
        {
            Background = normal,
            BorderBrush = new SolidColorBrush(c),
            BorderThickness = free ? new Thickness(3, 1, 1, 1) : new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2, 4, 2),
            Opacity = ev.ShowAs == "tentative" ? 0.6 : 1,
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = stack,
        };
        block.PointerEntered += (_, _) => block.Background = hover;
        block.PointerExited += (_, _) => block.Background = normal;
        block.PointerPressed += (_, args) =>
        {
            args.Handled = true;
            onClick(pe);
        };
        ToolTip.SetTip(block, $"{ev.Subject}\n{CalendarVisuals.WhenText(ev)}" +
                              (ev.Location.Length > 0 ? $"\n{ev.Location}" : "") +
                              $"\n{CalendarVisuals.PersonName(pe.Person)} · {CalendarVisuals.ShowAsText(ev.ShowAs)}");
        return block;
    }
}
