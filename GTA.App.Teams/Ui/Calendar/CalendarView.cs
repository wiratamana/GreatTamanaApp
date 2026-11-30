using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// Calendar tab: own calendar and calendars of other people (Day / Week / Month), a people bar with search,
/// and a "find free time" side panel. Data comes from hub.Service.GetCalendarsAsync (read only).
/// </summary>
internal sealed class CalendarView : UserControl
{
    private const int MaxPeople = 20; // same limit as TeamsApi.HardMaxCalendarUsers

    private readonly TeamsHub _hub;
    private readonly UserSearchBox _search;
    private readonly WrapPanel _peopleBar;
    private readonly StackPanel _warnings = new() { Spacing = 4 };
    private readonly TextBlock _title;
    private readonly Border _content;
    private readonly ProgressBar _progress;
    private readonly Border _errorBanner;
    private readonly TextBlock _errorText;
    private readonly FreeTimePanel _freePanel;
    private readonly Button _freeToggle;
    private readonly Dictionary<string, Button> _modeButtons = new();
    private readonly DispatcherTimer _clock;

    private string _mode;
    private DateTime _anchor = DateTime.Today;
    private int _request;
    private bool _loading;
    private bool _everLoaded;
    private DateTime _loadedUtc = DateTime.MinValue;
    private List<(CalendarPerson Person, TeamsCalendarResult Result)> _data = new();
    private TimeGridBuilder.GridResult? _grid;
    private string? _lastRenderMode;
    private string _settingsKey;

    private TeamsSettings Settings => _hub.Store.State.Settings;

    public CalendarView(TeamsHub hub)
    {
        _hub = hub;
        _mode = CalendarRange.NormalizeMode(Settings.CalendarView);
        _settingsKey = SettingsKey();

        // ── toolbar ──
        Button prev = TeamsTheme.IconButton("◀", "Previous");
        Button next = TeamsTheme.IconButton("▶", "Next");
        Button today = TeamsTheme.SecondaryButton("Today");
        prev.Click += (_, _) => Navigate(-1);
        next.Click += (_, _) => Navigate(1);
        today.Click += (_, _) =>
        {
            _anchor = DateTime.Today;
            _lastRenderMode = null; // scroll to "now" again
            ReloadFresh();
        };

        _title = TeamsTheme.Label("", 20, TeamsTheme.Text, FontWeight.SemiBold);
        _title.Margin = new Thickness(16, 0, 0, 0);

        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (string m in new[] { "Day", "Week", "Month" })
        {
            Button b = new() { Content = m, FontSize = 12, Padding = new Thickness(14, 5), CornerRadius = new CornerRadius(6) };
            string mode = m;
            b.Click += (_, _) => SetMode(mode, persist: true);
            _modeButtons[m] = b;
            segments.Children.Add(b);
        }
        var segmentHost = new Border
        {
            Background = TeamsTheme.BgCard,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(2),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = segments,
        };
        UpdateModeButtons();

        Button refresh = TeamsTheme.IconButton("↻", "Refresh");
        refresh.Click += (_, _) => _ = LoadAsync();

        _freeToggle = TeamsTheme.SecondaryButton("🕒 Free time");
        _freeToggle.Margin = new Thickness(8, 0, 0, 0);
        ToolTip.SetTip(_freeToggle, "Find a time when everybody shown here is free");

        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto,Auto"), Margin = new Thickness(20, 14, 20, 8) };
        AddAt(toolbar, prev, 0);
        AddAt(toolbar, today, 1);
        AddAt(toolbar, next, 2);
        AddAt(toolbar, _title, 3);
        AddAt(toolbar, segmentHost, 4);
        AddAt(toolbar, refresh, 5);
        AddAt(toolbar, _freeToggle, 6);

        // ── people bar ──
        _search = new UserSearchBox(hub, "Add a person's calendar...") { Width = 270, Margin = new Thickness(0, 0, 0, 6) };
        _search.UserPicked += OnUserPicked;
        _peopleBar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 0, 20, 2) };
        _warnings.Margin = new Thickness(20, 0, 20, 6);
        _warnings.IsVisible = false;

        // ── loading bar + error banner ──
        _progress = new ProgressBar { IsIndeterminate = true, Height = 3, MinHeight = 0, Foreground = TeamsTheme.Accent, Background = Brushes.Transparent, IsVisible = false };

        _errorText = new TextBlock { FontSize = 12.5, Foreground = TeamsTheme.Danger, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Button retry = TeamsTheme.SecondaryButton("Retry", 12);
        retry.Click += (_, _) => _ = LoadAsync();
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        bannerGrid.Children.Add(_errorText);
        AddAt(bannerGrid, retry, 1);
        _errorBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(35, 224, 96, 96)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 224, 96, 96)),
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(12, 8),
            Margin = new Thickness(20, 4, 20, 8),
            IsVisible = false,
            Child = bannerGrid,
        };

        _content = new Border { Margin = new Thickness(12, 0, 12, 12), ClipToBounds = true };

        // ── free time panel (right) ──
        _freePanel = new FreeTimePanel(GetVisiblePeople, day =>
        {
            _anchor = day.Date;
            SetMode("Day", persist: false);
        })
        {
            IsVisible = false,
        };
        _freeToggle.Click += (_, _) =>
        {
            _freePanel.IsVisible = !_freePanel.IsVisible;
            if (_freePanel.IsVisible) _freePanel.RefreshPeople();
            UpdateFreeToggle();
        };

        // ── layout ──
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*") };
        AddRow(left, toolbar, 0);
        AddRow(left, _peopleBar, 1);
        AddRow(left, _warnings, 2);
        AddRow(left, _errorBanner, 3);
        AddRow(left, _progress, 4);
        AddRow(left, _content, 5);

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = TeamsTheme.BgWindow };
        root.Children.Add(left);
        AddAt(root, _freePanel, 1);
        Content = root;

        RebuildPeopleBar();
        UpdateTitle();

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _clock.Tick += (_, _) => OnClock();

        AttachedToVisualTree += (_, _) =>
        {
            // Safety: if the shell never calls OnActivated, the first display still loads the data.
            if (!_everLoaded && !_loading) _ = LoadAsync();
        };
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    // ── public contract ──────────────────────────────────────────────────────

    /// <summary>Shows a person's calendar. The person is added to the list if needed and made visible.</summary>
    public void ShowPerson(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return;
        email = email.Trim();

        TeamsStore store = _hub.Store;
        bool isNew = store.FindPerson(email) == null;
        CalendarPerson person = store.AddPerson(email, email);
        if (!person.Visible)
        {
            person.Visible = true;
            store.Commit();
        }

        RebuildPeopleBar();
        _freePanel.RefreshPeople();
        _ = LoadAsync();
        if (isNew && !email.Equals("me", StringComparison.OrdinalIgnoreCase)) _ = ResolveNameAsync(person);
    }

    public void OnActivated()
    {
        RebuildPeopleBar();
        _freePanel.RefreshPeople();

        string key = SettingsKey();
        if (key != _settingsKey)
        {
            _settingsKey = key; // weekends / hours changed in Settings
            if (_everLoaded) Render();
        }

        if (!_loading && (!_everLoaded || DateTime.UtcNow - _loadedUtc > TimeSpan.FromMinutes(2)))
            _ = LoadAsync();

        _clock.Start();
        _grid?.UpdateNow(DateTime.Now);
    }

    public void OnDeactivated() => _clock.Stop();

    // ── small helpers ────────────────────────────────────────────────────────

    private static void AddAt(Grid g, Control c, int column)
    {
        Grid.SetColumn(c, column);
        g.Children.Add(c);
    }

    private static void AddRow(Grid g, Control c, int row)
    {
        Grid.SetRow(c, row);
        g.Children.Add(c);
    }

    private string SettingsKey() => $"{Settings.ShowWeekends}|{Settings.DayStartHour}|{Settings.DayEndHour}";

    private List<CalendarPerson> GetVisiblePeople()
        => _hub.Store.State.People.Where(p => p.Visible).Take(MaxPeople).ToList();

    private void UpdateTitle() => _title.Text = CalendarRange.Title(_mode, _anchor);

    private void UpdateModeButtons()
    {
        foreach ((string mode, Button b) in _modeButtons)
        {
            if (mode == _mode)
                UiTheme.StyleButton(b, TeamsTheme.Accent, Brushes.White);
            else
                UiTheme.StyleButton(b, Brushes.Transparent, TeamsTheme.Muted,
                    hoverBackground: TeamsTheme.BgHover, pressedBackground: TeamsTheme.BgActive, hoverForeground: TeamsTheme.Text);
        }
    }

    private void UpdateFreeToggle()
    {
        if (_freePanel.IsVisible)
            UiTheme.StyleButton(_freeToggle, TeamsTheme.Accent, Brushes.White);
        else
            UiTheme.StyleButton(_freeToggle, TeamsTheme.BgCard, TeamsTheme.Text,
                hoverBackground: TeamsTheme.BgHover, pressedBackground: TeamsTheme.BgActive, borderBrush: TeamsTheme.Divider);
    }

    // ── navigation ───────────────────────────────────────────────────────────

    private void Navigate(int direction)
    {
        _anchor = CalendarRange.Move(_mode, _anchor, direction);
        ReloadFresh();
    }

    private void SetMode(string mode, bool persist)
    {
        _mode = CalendarRange.NormalizeMode(mode);
        if (persist)
        {
            Settings.CalendarView = _mode;
            _hub.Store.Save();
        }
        UpdateModeButtons();
        _lastRenderMode = null;
        ReloadFresh();
    }

    /// <summary>Clears the old events (they belong to another range), draws an empty grid and loads the new range.</summary>
    private void ReloadFresh()
    {
        _data = new();
        UpdateWarnings();
        Render();
        _ = LoadAsync();
    }

    // ── people ───────────────────────────────────────────────────────────────

    private void RebuildPeopleBar()
    {
        _peopleBar.Children.Clear();
        foreach (CalendarPerson p in _hub.Store.State.People.ToList())
            _peopleBar.Children.Add(BuildChip(p));
        _peopleBar.Children.Add(_search);
    }

    private Control BuildChip(CalendarPerson p)
    {
        string name = CalendarVisuals.PersonName(p);

        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = TeamsTheme.Brush(p.ColorHex),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var label = TeamsTheme.Label(name, 12.5, p.Visible ? TeamsTheme.Text : TeamsTheme.Muted, FontWeight.SemiBold);
        label.MaxWidth = 170;
        ToolTip.SetTip(label, p.Email.Equals("me", StringComparison.OrdinalIgnoreCase) ? "Your own calendar" : p.Email);

        Button eye = TeamsTheme.GhostButton("👁", p.Visible ? "Hide this calendar" : "Show this calendar", 12, new Thickness(4, 2));
        eye.Opacity = p.Visible ? 1 : 0.4;
        eye.Click += (_, _) =>
        {
            p.Visible = !p.Visible;
            _hub.Store.Commit();
            RebuildPeopleBar();
            _freePanel.RefreshPeople();
            if (p.Visible) _ = LoadAsync();
            else Render();
        };

        Button remove = TeamsTheme.GhostButton("✕", "Remove from my list", 11, new Thickness(5, 2));
        remove.Click += (_, _) =>
        {
            _hub.Store.RemovePerson(p.Email);
            RebuildPeopleBar();
            _freePanel.RefreshPeople();
            Render();
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(dot);
        row.Children.Add(label);
        row.Children.Add(eye);
        row.Children.Add(remove);

        return new Border
        {
            Background = TeamsTheme.BgCard,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusPill,
            Padding = new Thickness(12, 3, 4, 3),
            Margin = new Thickness(0, 0, 8, 6),
            Child = row,
        };
    }

    private void OnUserPicked(TeamsUser user)
    {
        string email = !string.IsNullOrWhiteSpace(user.Mail) ? user.Mail : user.UserPrincipalName;
        if (string.IsNullOrWhiteSpace(email))
        {
            ShowError("This person has no e-mail address, so the calendar cannot be read.", retry: false);
            return;
        }

        CalendarPerson person = _hub.Store.AddPerson(email.Trim(), string.IsNullOrWhiteSpace(user.DisplayName) ? email : user.DisplayName);
        if (!person.Visible)
        {
            person.Visible = true;
            _hub.Store.Commit();
        }
        RebuildPeopleBar();
        _freePanel.RefreshPeople();
        _ = LoadAsync();
    }

    /// <summary>ShowPerson(email) only knows the e-mail; look the real name up in the background.</summary>
    private async Task ResolveNameAsync(CalendarPerson person)
    {
        try
        {
            List<TeamsUser> found = await _hub.Service.SearchUsersAsync(person.Email, 1);
            TeamsUser? u = found.FirstOrDefault();
            if (u == null || string.IsNullOrWhiteSpace(u.DisplayName)) return;
            if (!_hub.Store.State.People.Contains(person)) return; // removed meanwhile
            person.DisplayName = u.DisplayName;
            _hub.Store.Commit();
            RebuildPeopleBar();
            if (_everLoaded) Render();
        }
        catch
        {
            // The e-mail is a fine name too.
        }
    }

    // ── loading ──────────────────────────────────────────────────────────────

    private void OnClock()
    {
        _grid?.UpdateNow(DateTime.Now);
        if (!_loading && _everLoaded && DateTime.UtcNow - _loadedUtc > TimeSpan.FromMinutes(5))
            _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        List<CalendarPerson> people = GetVisiblePeople();
        HideError();

        if (people.Count == 0)
        {
            _request++;
            _loading = false;
            _progress.IsVisible = false;
            _data = new();
            UpdateWarnings();
            Render();
            return;
        }

        (DateTime from, DateTime to) = CalendarRange.For(_mode, _anchor);
        int id = ++_request;
        _loading = true;
        _progress.IsVisible = true;

        try
        {
            List<TeamsCalendarResult> results = await _hub.Service.GetCalendarsAsync(people.Select(p => p.Email).ToList(), from, to);
            if (id != _request) return;

            _data = people.Zip(results, (p, r) => (p, r)).ToList();
            _loadedUtc = DateTime.UtcNow;
            _everLoaded = true;
            UpdateWarnings();
            Render();
        }
        catch (Exception ex)
        {
            if (id != _request) return;
            ShowError(TeamsService.Describe(ex), retry: true);
        }
        finally
        {
            if (id == _request)
            {
                _loading = false;
                _progress.IsVisible = false;
            }
        }
    }

    private void ShowError(string text, bool retry)
    {
        _errorText.Text = "Calendar: " + text;
        _errorBanner.IsVisible = true;
        _ = retry; // the Retry button is always shown; keeps the call sites readable
    }

    private void HideError() => _errorBanner.IsVisible = false;

    private void UpdateWarnings()
    {
        _warnings.Children.Clear();
        foreach ((CalendarPerson person, TeamsCalendarResult result) in _data)
        {
            string name = CalendarVisuals.PersonName(person);
            if (result.Error != null)
                _warnings.Children.Add(WarningChip($"Cannot read {name}'s calendar: {result.Error}"));
            else if (result.Truncated)
                _warnings.Children.Add(WarningChip($"{name} has more events than can be shown here. Use a shorter range (Day or Week)."));
        }
        _warnings.IsVisible = _warnings.Children.Count > 0;
    }

    private static Control WarningChip(string text) => new Border
    {
        Background = new SolidColorBrush(Color.FromArgb(32, 230, 190, 80)),
        CornerRadius = TeamsTheme.RadiusSmall,
        Padding = new Thickness(12, 6),
        Child = TeamsTheme.Label("⚠ " + text, 12, TeamsTheme.Warn, wrap: true),
    };

    // ── drawing ──────────────────────────────────────────────────────────────

    private void OnEvent(PersonEvent pe) => EventDetailsWindow.Open(_hub.Window, pe);

    private void OnDayPicked(DateTime day)
    {
        _anchor = day.Date;
        SetMode("Day", persist: false);
    }

    private void Render()
    {
        UpdateTitle();

        List<CalendarPerson> visible = GetVisiblePeople();
        if (visible.Count == 0)
        {
            _grid = null;
            _lastRenderMode = null;
            _content.Child = TeamsTheme.EmptyState("👥", "No calendar selected",
                "Add a person with the search box above, or show one of the hidden calendars.");
            return;
        }

        var visibleEmails = new HashSet<string>(visible.Select(p => p.Email), StringComparer.OrdinalIgnoreCase);
        var events = new List<PersonEvent>();
        foreach ((CalendarPerson person, TeamsCalendarResult result) in _data)
        {
            if (result.Error != null || !visibleEmails.Contains(person.Email)) continue;
            foreach (TeamsCalendarEvent e in result.Events)
                if (!e.IsCancelled) events.Add(new PersonEvent(e, person));
        }
        bool multi = visible.Count > 1;

        if (_mode == "Month")
        {
            _grid = null;
            _lastRenderMode = "Month";
            _content.Child = MonthGridBuilder.Build(_anchor, Settings.ShowWeekends, events, multi, OnEvent, OnDayPicked);
            return;
        }

        double? keepY = _grid != null && _lastRenderMode == _mode ? _grid.Scroll.Offset.Y : null;
        List<DateTime> days = CalendarRange.VisibleDays(_mode, _anchor, Settings.ShowWeekends);
        TimeGridBuilder.GridResult grid = TimeGridBuilder.Build(days, events, multi, Settings, OnEvent, OnDayPicked);
        _grid = grid;
        _lastRenderMode = _mode;
        _content.Child = grid.Root;
        ScrollTo(grid.Scroll, keepY ?? grid.InitialScrollY);
    }

    /// <summary>The scroll range is only known after the first layout, so wait for it once.</summary>
    private static void ScrollTo(ScrollViewer sv, double y)
    {
        void Apply(object? sender, EventArgs e)
        {
            if (sv.Viewport.Height <= 0 || sv.Extent.Height <= 0) return;
            sv.LayoutUpdated -= Apply;
            sv.Offset = new Vector(0, y);
        }
        sv.LayoutUpdated += Apply;
    }
}
