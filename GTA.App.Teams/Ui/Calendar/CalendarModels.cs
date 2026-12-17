using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>One calendar event together with the person whose calendar it comes from.</summary>
internal sealed record PersonEvent(TeamsCalendarEvent Event, CalendarPerson Person);

/// <summary>Date maths of the calendar view (weeks start on Monday). All dates are this PC's local time.</summary>
internal static class CalendarRange
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static DateTime StartOfWeek(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    public static string NormalizeMode(string? mode) => mode is "Day" or "Week" or "Month" ? mode : "Week";

    /// <summary>Range that has to be fetched: [From, ToExclusive).</summary>
    public static (DateTime From, DateTime ToExclusive) For(string mode, DateTime anchor)
    {
        anchor = anchor.Date;
        switch (mode)
        {
            case "Day":
                return (anchor, anchor.AddDays(1));
            case "Month":
                DateTime start = StartOfWeek(new DateTime(anchor.Year, anchor.Month, 1));
                return (start, start.AddDays(42)); // 6 rows, inside the 62-day limit
            default:
                DateTime monday = StartOfWeek(anchor);
                return (monday, monday.AddDays(7));
        }
    }

    /// <summary>Days that are drawn (weekends can be hidden in Week and Month; Day always shows its day).</summary>
    public static List<DateTime> VisibleDays(string mode, DateTime anchor, bool showWeekends)
    {
        (DateTime from, DateTime to) = For(mode, anchor);
        var days = new List<DateTime>();
        if (mode == "Day")
        {
            days.Add(from);
            return days;
        }
        for (DateTime d = from; d < to; d = d.AddDays(1))
        {
            if (!showWeekends && (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday)) continue;
            days.Add(d);
        }
        return days;
    }

    public static DateTime Move(string mode, DateTime anchor, int direction)
    {
        anchor = anchor.Date;
        return mode switch
        {
            "Day" => anchor.AddDays(direction),
            "Month" => new DateTime(anchor.Year, anchor.Month, 1).AddMonths(direction),
            _ => anchor.AddDays(7 * direction),
        };
    }

    public static string Title(string mode, DateTime anchor)
    {
        anchor = anchor.Date;
        switch (mode)
        {
            case "Day":
                return anchor.ToString("dddd, d MMM yyyy", Inv);
            case "Month":
                return anchor.ToString("MMMM yyyy", Inv);
            default:
                DateTime a = StartOfWeek(anchor);
                DateTime b = a.AddDays(6);
                if (a.Year != b.Year) return $"{a.ToString("d MMM yyyy", Inv)} – {b.ToString("d MMM yyyy", Inv)}";
                if (a.Month != b.Month) return $"{a.ToString("d MMM", Inv)} – {b.ToString("d MMM yyyy", Inv)}";
                return $"{a.Day}–{b.ToString("d MMM yyyy", Inv)}";
        }
    }

    /// <summary>End of an event; events with no length are shown 15 minutes long.</summary>
    public static DateTime EffectiveEnd(TeamsCalendarEvent e) => e.End > e.Start ? e.End : e.Start.AddMinutes(15);

    public static bool OverlapsDay(TeamsCalendarEvent e, DateTime day)
    {
        DateTime s = day.Date;
        return e.Start < s.AddDays(1) && EffectiveEnd(e) > s;
    }
}

/// <summary>Small visual pieces shared by the day/week grid and the month grid.</summary>
internal static class CalendarVisuals
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static Color ColorOf(CalendarPerson p) => TeamsTheme.ParseColor(p.ColorHex, Color.FromRgb(88, 101, 242));

    public static string PersonName(CalendarPerson p)
        => p.Email.Equals("me", StringComparison.OrdinalIgnoreCase) ? "Me"
            : !string.IsNullOrWhiteSpace(p.DisplayName) ? p.DisplayName : p.Email;

    /// <summary>First word of the person's name (short tag on event blocks).</summary>
    public static string PersonShort(CalendarPerson p)
    {
        string n = PersonName(p);
        int cut = n.IndexOfAny(new[] { ' ', '\u3000', ',', '@' });
        return cut > 0 ? n[..cut] : n;
    }

    public static string? HolidayName(DateTime day)
    {
        try { return JapanHolidays.TryGetName(day.Date, out string name) ? name : null; }
        catch { return null; }
    }

    public static string ShowAsText(string showAs) => showAs switch
    {
        "free" => "Free",
        "tentative" => "Tentative",
        "busy" => "Busy",
        "oof" => "Out of office",
        "workingElsewhere" => "Working elsewhere",
        _ => "Unknown",
    };

    public static string ResponseText(string status) => status switch
    {
        "organizer" => "Organizer",
        "accepted" => "Accepted",
        "tentativelyAccepted" => "Tentatively accepted",
        "declined" => "Declined",
        "notResponded" => "Not responded",
        _ => "",
    };

    /// <summary>"Thu, 12 Nov 2026 · 09:00–10:30", "... · All day", or a range for multi-day events.</summary>
    public static string WhenText(TeamsCalendarEvent e)
    {
        string day(DateTime d) => d.ToString("ddd, d MMM yyyy", Inv);
        if (e.IsAllDay)
        {
            DateTime last = e.End > e.Start.AddDays(1) ? e.End.AddDays(-1) : e.Start;
            return last.Date > e.Start.Date ? $"{day(e.Start)} – {day(last)} · All day" : $"{day(e.Start)} · All day";
        }
        DateTime end = CalendarRange.EffectiveEnd(e);
        if (end.Date == e.Start.Date) return $"{day(e.Start)} · {e.Start:HH:mm}–{end:HH:mm}";
        return $"{day(e.Start)} {e.Start:HH:mm} – {day(end)} {end:HH:mm}";
    }

    /// <summary>Colored one-line chip for an event (all-day strip, month cells).</summary>
    public static Border Pill(PersonEvent pe, string text, Action<PersonEvent> onClick)
    {
        Color c = ColorOf(pe.Person);
        bool free = pe.Event.ShowAs == "free";
        byte a = free ? (byte)28 : (byte)85;
        var normal = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
        var hover = new SolidColorBrush(Color.FromArgb((byte)Math.Min(255, a + 55), c.R, c.G, c.B));

        var pill = new Border
        {
            Background = normal,
            BorderBrush = new SolidColorBrush(c),
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2),
            Margin = new Thickness(0, 0, 0, 2),
            Opacity = pe.Event.ShowAs == "tentative" ? 0.65 : 1,
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = TeamsTheme.Text,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            },
        };
        pill.PointerEntered += (_, _) => pill.Background = hover;
        pill.PointerExited += (_, _) => pill.Background = normal;
        pill.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            onClick(pe);
        };
        ToolTip.SetTip(pill, $"{pe.Event.Subject}\n{WhenText(pe.Event)}" +
                             (pe.Event.Location.Length > 0 ? $"\n{pe.Event.Location}" : "") +
                             (pe.Event.CanJoin ? "\n📹 Online meeting (open to join)" : "") +
                             $"\n{PersonName(pe.Person)}");
        return pill;
    }
}
