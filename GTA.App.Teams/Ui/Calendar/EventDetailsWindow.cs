using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>Small modal card with the details of one calendar event.</summary>
internal sealed class EventDetailsWindow : Window
{
    private EventDetailsWindow(PersonEvent pe)
    {
        TeamsCalendarEvent ev = pe.Event;
        Color color = CalendarVisuals.ColorOf(pe.Person);

        Title = "Event";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Background = TeamsTheme.BgWindow;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RequestedThemeVariant = ThemeVariant.Dark;

        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(24, 22, 24, 20) };

        // title with the person's colour bar
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        titleRow.Children.Add(new Border
        {
            Width = 5,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(color),
            Margin = new Thickness(0, 2, 12, 2),
        });
        var title = TeamsTheme.Label(string.IsNullOrWhiteSpace(ev.Subject) ? "(no subject)" : ev.Subject, 18, TeamsTheme.Text, FontWeight.SemiBold, wrap: true);
        Grid.SetColumn(title, 1);
        titleRow.Children.Add(title);
        stack.Children.Add(titleRow);

        stack.Children.Add(Row("🕒", CalendarVisuals.WhenText(ev)));
        if (ev.Location.Length > 0) stack.Children.Add(Row("📍", ev.Location));
        if (ev.Organizer.Length > 0) stack.Children.Add(Row("👤", "Organizer: " + ev.Organizer));

        // whose calendar
        var who = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        who.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center });
        who.Children.Add(TeamsTheme.Label(CalendarVisuals.PersonName(pe.Person) + "'s calendar", 13, TeamsTheme.Text, wrap: true));
        stack.Children.Add(IconRow("📅", who));

        // status chips
        var chips = new WrapPanel { Orientation = Orientation.Horizontal };
        chips.Children.Add(Chip(CalendarVisuals.ShowAsText(ev.ShowAs), ev.ShowAs == "busy" ? TeamsTheme.Danger : ev.ShowAs == "free" ? TeamsTheme.Success : TeamsTheme.Warn));
        string response = CalendarVisuals.ResponseText(ev.ResponseStatus);
        if (response.Length > 0) chips.Children.Add(Chip(response, TeamsTheme.Accent));
        if (ev.Sensitivity.Length > 0 && ev.Sensitivity != "normal") chips.Children.Add(Chip(ev.Sensitivity, TeamsTheme.Muted));
        stack.Children.Add(chips);

        var buttons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
        };

        if (ev.CanJoin)
        {
            string joinUrl = ev.JoinUrl;
            var copy = TeamsTheme.SecondaryButton("Copy link");
            copy.Click += async (_, _) =>
            {
                try
                {
                    var clipboard = Clipboard;
                    if (clipboard != null) await clipboard.SetTextAsync(joinUrl);
                    copy.Content = "Copied";
                }
                catch
                {
                    // clipboard busy
                }
            };
            string subject = ev.Subject;

            // Button 1: the real meeting (sound, camera, screen share) in the embedded Teams web client.
            var join = TeamsTheme.PrimaryButton("Join with web view");
            ToolTip.SetTip(join, "Joins the meeting with sound and video, in an embedded Teams web page (uses about 1 GB of memory).");
            join.Click += (_, _) =>
            {
                MeetingWindow.Join(subject, joinUrl);
                Close();
            };

            // Button 2: no web view. Text only today: it does NOT join the call (the native media part is not built yet, see NATIVE.md).
            var joinNative = TeamsTheme.SecondaryButton("Join without web view");
            if (NativeMeetingWindow.CanOpen(joinUrl))
            {
                ToolTip.SetTip(joinNative, "No web view, very low memory. TEXT ONLY: follow and answer the meeting chat. No sound, no video, you are not in the call.");
                joinNative.Click += (_, _) =>
                {
                    NativeMeetingWindow.Open(subject, joinUrl);
                    Close();
                };
            }
            else
            {
                joinNative.IsEnabled = false;
                ToolTip.SetTip(joinNative, "This event has no meeting chat link that can be used without the web view.");
            }

            buttons.Children.Add(copy);
            buttons.Children.Add(joinNative);
            buttons.Children.Add(join);
        }

        var close = TeamsTheme.SecondaryButton("Close");
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);
        stack.Children.Add(buttons);

        Content = stack;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private static Control Row(string glyph, string text)
        => IconRow(glyph, TeamsTheme.Label(text, 13, TeamsTheme.Text, wrap: true));

    private static Control IconRow(string glyph, Control content)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*") };
        grid.Children.Add(new TextBlock { Text = glyph, FontSize = 14, Foreground = TeamsTheme.Muted, VerticalAlignment = VerticalAlignment.Top });
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        return grid;
    }

    private static Control Chip(string text, IBrush tint)
    {
        Color c = tint is ISolidColorBrush s ? s.Color : Colors.Gray;
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(45, c.R, c.G, c.B)),
            CornerRadius = TeamsTheme.RadiusPill,
            Padding = new Thickness(10, 3),
            Margin = new Thickness(0, 0, 8, 4),
            Child = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = tint },
        };
    }

    /// <summary>Shows the card on top of <paramref name="owner"/>. Never throws.</summary>
    public static void Open(Window owner, PersonEvent pe)
    {
        try
        {
            var w = new EventDetailsWindow(pe);
            _ = w.ShowDialog(owner);
        }
        catch
        {
            // A details card is a nice-to-have; never break the calendar because of it.
        }
    }
}
