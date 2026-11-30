using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace GTA.App.Teams;

/// <summary>Builds the Month view: weekday header + 6 rows of day cells with up to 3 event pills each.</summary>
internal static class MonthGridBuilder
{
    private const int MaxPills = 3;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly IBrush OtherMonthBg = new SolidColorBrush(Color.FromArgb(70, 12, 12, 18));
    private static readonly IBrush TodayBg = new SolidColorBrush(Color.FromArgb(28, 88, 101, 242));

    public static Control Build(DateTime anchor, bool showWeekends, IReadOnlyList<PersonEvent> events, bool multiPerson,
        Action<PersonEvent> onEvent, Action<DateTime> onDay)
    {
        DateTime start = CalendarRange.For("Month", anchor).From;
        DateTime today = DateTime.Today;

        // Column index of every weekday (Mon = 0 ... Sun = 6); hidden weekend days get -1.
        int colCount = showWeekends ? 7 : 5;

        var grid = new Grid();
        for (int c = 0; c < colCount; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (int r = 0; r < 6; r++) grid.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star));

        for (int c = 0; c < colCount; c++)
        {
            var head = new TextBlock
            {
                Text = start.AddDays(c).ToString("ddd", Inv).ToUpperInvariant(),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = TeamsTheme.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 8),
            };
            Grid.SetColumn(head, c);
            grid.Children.Add(head);
        }

        for (int week = 0; week < 6; week++)
        {
            for (int c = 0; c < colCount; c++)
            {
                DateTime day = start.AddDays(week * 7 + c);
                Control cell = DayCell(day, day.Month == anchor.Month, day == today, events, multiPerson, onEvent, onDay);
                Grid.SetRow(cell, week + 1);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return grid;
    }

    private static Control DayCell(DateTime day, bool inMonth, bool isToday, IReadOnlyList<PersonEvent> events,
        bool multiPerson, Action<PersonEvent> onEvent, Action<DateTime> onDay)
    {
        var list = events
            .Where(pe => CalendarRange.OverlapsDay(pe.Event, day))
            .OrderByDescending(pe => pe.Event.IsAllDay)
            .ThenBy(pe => pe.Event.Start)
            .ToList();

        var stack = new StackPanel { Margin = new Thickness(4, 2, 4, 0) };

        // top row: day number + holiday name
        var top = new DockPanel { Margin = new Thickness(0, 2, 0, 4), LastChildFill = true };
        var number = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = isToday ? TeamsTheme.Accent : Brushes.Transparent,
            Child = new TextBlock
            {
                Text = day.Day.ToString(Inv),
                FontSize = 12,
                FontWeight = isToday ? FontWeight.Bold : FontWeight.Normal,
                Foreground = isToday ? Brushes.White : inMonth ? TeamsTheme.Text : TeamsTheme.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        DockPanel.SetDock(number, Dock.Left);
        top.Children.Add(number);

        string? holiday = CalendarVisuals.HolidayName(day);
        if (holiday != null)
        {
            var h = TeamsTheme.Label(holiday, 10, TeamsTheme.Warn);
            h.Margin = new Thickness(6, 0, 0, 0);
            ToolTip.SetTip(h, holiday);
            top.Children.Add(h);
        }
        stack.Children.Add(top);

        foreach (PersonEvent pe in list.Take(MaxPills))
        {
            string text = pe.Event.IsAllDay ? pe.Event.Subject : $"{pe.Event.Start:HH:mm} {pe.Event.Subject}";
            if (multiPerson) text += $" · {CalendarVisuals.PersonShort(pe.Person)}";
            stack.Children.Add(CalendarVisuals.Pill(pe, text, onEvent));
        }

        if (list.Count > MaxPills)
        {
            var more = TeamsTheme.Label($"+{list.Count - MaxPills} more", 11, TeamsTheme.Accent, FontWeight.SemiBold);
            more.Margin = new Thickness(4, 1, 0, 0);
            more.Cursor = new Cursor(StandardCursorType.Hand);
            more.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                onDay(day);
            };
            stack.Children.Add(more);
        }

        var cell = new Border
        {
            Background = isToday ? TodayBg : inMonth ? Brushes.Transparent : OtherMonthBg,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1, 1, 0, 0),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = stack,
        };
        cell.PointerPressed += (_, _) => onDay(day);
        return cell;
    }
}
