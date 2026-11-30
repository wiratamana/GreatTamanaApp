using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// Side panel "Find free time": finds windows in which all visible people are free (TeamsApi.FindFreeTime).
/// Clicking a window opens that day in the calendar.
/// </summary>
internal sealed class FreeTimePanel : Border
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly int[] Durations = { 15, 30, 45, 60, 90, 120 };
    private static readonly int[] RangeDays = { 7, 14, 30 };
    private const int MaxShownSlots = 60;

    private readonly Func<List<CalendarPerson>> _getPeople;
    private readonly Action<DateTime> _gotoDay;
    private readonly ComboBox _duration;
    private readonly ComboBox _range;
    private readonly Button _search;
    private readonly TextBlock _peopleText;
    private readonly TextBlock _status;
    private readonly TextBlock _error;
    private readonly StackPanel _results = new() { Spacing = 6 };
    private int _request;

    public FreeTimePanel(Func<List<CalendarPerson>> getPeople, Action<DateTime> gotoDay)
    {
        _getPeople = getPeople;
        _gotoDay = gotoDay;

        Width = 320;
        Background = TeamsTheme.BgPanel;
        BorderBrush = TeamsTheme.Divider;
        BorderThickness = new Thickness(1, 0, 0, 0);
        Padding = new Thickness(16);

        _peopleText = TeamsTheme.Label("", 12, TeamsTheme.Muted, wrap: true);

        _duration = new ComboBox { ItemsSource = Durations.Select(m => m + " min").ToList(), SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        UiTheme.StyleComboBox(_duration, TeamsTheme.BgInput, TeamsTheme.Text);
        _range = new ComboBox { ItemsSource = RangeDays.Select(d => "Next " + d + " days").ToList(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        UiTheme.StyleComboBox(_range, TeamsTheme.BgInput, TeamsTheme.Text);

        _search = TeamsTheme.PrimaryButton("Search");
        _search.HorizontalAlignment = HorizontalAlignment.Stretch;
        _search.HorizontalContentAlignment = HorizontalAlignment.Center;
        _search.Click += (s, e) => { _ = SearchAsync(); };

        _status = TeamsTheme.Label("", 12, TeamsTheme.Muted, wrap: true);
        _error = TeamsTheme.ErrorLine();

        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(TeamsTheme.Label("Find free time", 16, TeamsTheme.Text, FontWeight.SemiBold));
        form.Children.Add(_peopleText);
        form.Children.Add(TeamsTheme.Label("Meeting length", 11, TeamsTheme.Muted));
        form.Children.Add(_duration);
        form.Children.Add(TeamsTheme.Label("Search range", 11, TeamsTheme.Muted));
        form.Children.Add(_range);
        form.Children.Add(_search);
        form.Children.Add(_status);
        form.Children.Add(_error);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 10, 0, 0),
            Content = _results,
        };
        Grid.SetRow(scroll, 1);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        layout.Children.Add(form);
        layout.Children.Add(scroll);
        Child = layout;

        RefreshPeople();
    }

    /// <summary>Updates the "who is checked" line (call when people change or the panel opens).</summary>
    public void RefreshPeople()
    {
        List<CalendarPerson> people = _getPeople();
        _peopleText.Text = people.Count == 0
            ? "No visible calendar. Show at least one person first."
            : "Checks " + string.Join(", ", people.Take(6).Select(CalendarVisuals.PersonName)) +
              (people.Count > 6 ? $" and {people.Count - 6} more" : "") + ".";
    }

    private async Task SearchAsync()
    {
        List<CalendarPerson> people = _getPeople();
        _error.IsVisible = false;
        if (people.Count == 0)
        {
            ShowError("Show at least one person's calendar first.");
            return;
        }

        int id = ++_request;
        _search.IsEnabled = false;
        _status.Text = "Searching…";
        _results.Children.Clear();

        int minutes = Durations[Math.Clamp(_duration.SelectedIndex, 0, Durations.Length - 1)];
        int days = RangeDays[Math.Clamp(_range.SelectedIndex, 0, RangeDays.Length - 1)];
        var req = new TeamsFreeTimeRequest
        {
            Users = people.Select(p => p.Email).ToList(),
            FromDate = DateTime.Today,
            ToDate = DateTime.Today.AddDays(days - 1),
            DurationMinutes = minutes,
            IgnoreUnreadable = true,
        };

        try
        {
            // The one place of this view that calls TeamsApi directly (TeamsService has no free-time method).
            TeamsFreeTimeResult result = await Task.Run(() => TeamsApi.FindFreeTime(req));
            if (id != _request) return;
            ShowResult(result, minutes);
        }
        catch (Exception ex)
        {
            if (id != _request) return;
            _status.Text = "";
            ShowError(TeamsService.Describe(ex));
        }
        finally
        {
            if (id == _request) _search.IsEnabled = true;
        }
    }

    private void ShowError(string text)
    {
        _error.Text = text;
        _error.IsVisible = true;
    }

    private void ShowResult(TeamsFreeTimeResult result, int minutes)
    {
        _results.Children.Clear();
        _status.Text = result.Slots.Count == 0
            ? $"No window of {minutes} min found."
            : $"{result.Slots.Count} free window(s) for {result.CheckedUsers.Count} people. Click one to open that day.";

        foreach (TeamsCalendarResult bad in result.Unreadable)
        {
            _results.Children.Add(TeamsTheme.Label(
                $"⚠ {bad.User}: {(bad.Error ?? "calendar is too big to read completely")}", 11.5, TeamsTheme.Warn, wrap: true));
        }

        DateTime lastDay = DateTime.MinValue;
        foreach (TeamsFreeSlot slot in result.Slots.Take(MaxShownSlots))
        {
            if (slot.Start.Date != lastDay)
            {
                lastDay = slot.Start.Date;
                var dayLabel = TeamsTheme.Label(slot.Start.ToString("dddd, d MMM", Inv), 12, TeamsTheme.Muted, FontWeight.SemiBold);
                dayLabel.Margin = new Thickness(2, 8, 0, 0);
                _results.Children.Add(dayLabel);
            }
            _results.Children.Add(SlotCard(slot));
        }

        if (result.Slots.Count > MaxShownSlots)
            _results.Children.Add(TeamsTheme.Label($"… and {result.Slots.Count - MaxShownSlots} more. Use a shorter range to see them.", 11.5, TeamsTheme.Muted, wrap: true));
    }

    private Control SlotCard(TeamsFreeSlot slot)
    {
        var text = new StackPanel { Spacing = 2 };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(TeamsTheme.Label($"{slot.Start:HH:mm} – {slot.End:HH:mm}", 13.5, TeamsTheme.Text, FontWeight.SemiBold));
        line.Children.Add(TeamsTheme.Label($"{slot.Minutes} min", 12, TeamsTheme.Muted));
        text.Children.Add(line);
        if (slot.BusyUsers.Count > 0)
            text.Children.Add(TeamsTheme.Label("Busy: " + string.Join(", ", slot.BusyUsers), 11.5, TeamsTheme.Warn, wrap: true));

        var normal = TeamsTheme.BgCard;
        var card = new Border
        {
            Background = normal,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(12, 8),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = text,
        };
        card.PointerEntered += (_, _) => card.Background = TeamsTheme.BgHover;
        card.PointerExited += (_, _) => card.Background = normal;
        card.PointerPressed += (_, _) => _gotoDay(slot.Start.Date);
        return card;
    }
}
