using System.Globalization;
using Avalonia.Threading;
using GTA.Core;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// Start-up shortcut: join a meeting straight from the command line (no clicking). Examples:
///   GTA.App.exe --join-meeting "2026-12-14 11:00"          the meeting of MY calendar that starts at that time (PC time zone, JST here)
///   GTA.App.exe --join-meeting "11:00"                     today at 11:00
///   GTA.App.exe --join-meeting "https://teams.microsoft.com/l/meetup-join/..."   a join link
///   add --meeting-debug to write screenshots and page text of the meeting window into logs\meeting_debug\
/// </summary>
internal static class MeetingAutoJoin
{
    public const string Arg = "--join-meeting";
    public const string DebugArg = "--meeting-debug";

    private static bool _started;

    /// <summary>Reads the command line once. Does nothing without the argument. Never throws.</summary>
    public static void StartIfRequested()
    {
        if (_started) return;
        _started = true;
        try
        {
            string[] args = Environment.GetCommandLineArgs();
            string? value = null;
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], Arg, StringComparison.OrdinalIgnoreCase)) value = args[i + 1];
            if (string.IsNullOrWhiteSpace(value)) return;

            SessionFileLogger.Log($"[MEETING] {Arg} \"{value}\"");
            Dispatcher.UIThread.Post(() => _ = RunAsync(value!), DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException("[MEETING] auto-join start failed", ex);
        }
    }

    /// <summary>Value of "--meeting-browser-args "..."": extra Chromium switches for the meeting web view (memory experiments).</summary>
    public static string BrowserArguments
    {
        get
        {
            try
            {
                string[] a = Environment.GetCommandLineArgs();
                for (int i = 0; i < a.Length - 1; i++)
                    if (string.Equals(a[i], "--meeting-browser-args", StringComparison.OrdinalIgnoreCase)) return a[i + 1];
            }
            catch { /* ignore */ }
            return "";
        }
    }

    public static bool DebugRequested
    {
        get
        {
            try
            {
                return Environment.GetEnvironmentVariable("GTA_MEETING_DEBUG") == "1" ||
                       Environment.GetCommandLineArgs().Any(a => string.Equals(a, DebugArg, StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }
    }

    private static async Task RunAsync(string value)
    {
        try
        {
            // "chat:<link>" = the text-only window (no web view), same as the "Join without web view" button
            if (value.StartsWith("chat:", StringComparison.OrdinalIgnoreCase))
            {
                NativeMeetingWindow.Open("Meeting", value[5..]);
                return;
            }

            if (value.Equals("teams-home", StringComparison.OrdinalIgnoreCase))
            {
                // test helper: open the Teams web client itself (to start a "Meet now" meeting with nobody else)
                MeetingWindow.Join("Teams", "https://teams.microsoft.com/v2/");
                return;
            }

            if (value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                MeetingWindow.Join("Meeting", value);
                return;
            }

            if (!TryParseTime(value, out DateTime when))
            {
                SessionFileLogger.Log($"[MEETING] cannot read \"{value}\". Use \"yyyy-MM-dd HH:mm\", \"HH:mm\" or a https link.");
                return;
            }

            SessionFileLogger.Log($"[MEETING] looking for a meeting at {when:yyyy-MM-dd HH:mm} (PC time zone {TimeZoneInfo.Local.Id}) in my calendar...");
            var service = new TeamsService();
            List<TeamsCalendarResult> results = await service.GetCalendarsAsync(new[] { "me" }, when.Date, when.Date.AddDays(1));
            TeamsCalendarResult? mine = results.FirstOrDefault();
            if (mine == null || mine.Error != null)
            {
                SessionFileLogger.Log("[MEETING] calendar could not be read: " + (mine?.Error ?? "no result"));
                return;
            }

            foreach (TeamsCalendarEvent e in mine.Events.Where(e => !e.IsAllDay))
                SessionFileLogger.Log($"[MEETING]   event {e.Start:HH:mm}-{e.End:HH:mm} \"{e.Subject}\" online={e.IsOnlineMeeting} provider={e.OnlineMeetingProvider} join={(e.JoinUrl.Length > 0 ? "yes" : "NO")} cancelled={e.IsCancelled}");

            List<TeamsCalendarEvent> joinable = mine.Events.Where(e => e.CanJoin && !e.IsAllDay).ToList();
            TeamsCalendarEvent? pick =
                joinable.FirstOrDefault(e => Math.Abs((e.Start - when).TotalMinutes) < 1) ??
                joinable.FirstOrDefault(e => e.Start <= when && when < e.End);
            if (pick == null)
            {
                SessionFileLogger.Log("[MEETING] no online meeting with a join link found at that time.");
                return;
            }

            SessionFileLogger.Log($"[MEETING] joining \"{pick.Subject}\" ({pick.Start:HH:mm}-{pick.End:HH:mm}) -> {pick.JoinUrl}");
            MeetingWindow.Join(pick.Subject, pick.JoinUrl);
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException("[MEETING] auto-join failed", ex);
        }
    }

    private static bool TryParseTime(string text, out DateTime when)
    {
        text = text.Trim();
        string[] full = { "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm", "yyyy/MM/dd HH:mm", "yyyy-MM-dd H:mm" };
        if (DateTime.TryParseExact(text, full, CultureInfo.InvariantCulture, DateTimeStyles.None, out when)) return true;
        if (TimeSpan.TryParseExact(text, new[] { "h\\:mm", "hh\\:mm" }, CultureInfo.InvariantCulture, out TimeSpan t))
        {
            when = DateTime.Today + t;
            return true;
        }
        when = default;
        return false;
    }
}
