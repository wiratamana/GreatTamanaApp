namespace GTA.App.Teams;

/// <summary>A chat room that the user added to the local list.</summary>
public sealed class SavedRoom
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>"self", "oneOnOne", "group", "meeting", "channel" or "unknown".</summary>
    public string Kind { get; set; } = "unknown";

    public bool Pinned { get; set; }

    /// <summary>Muted rooms never raise toasts and are not scanned for new messages.</summary>
    public bool Muted { get; set; }

    public DateTimeOffset AddedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Messages newer than this are "unread" (set when the user opens / reads the room).</summary>
    public DateTimeOffset? LastReadUtc { get; set; }

    public DateTimeOffset? LastMessageUtc { get; set; }

    /// <summary>One-line preview of the newest known message.</summary>
    public string LastPreview { get; set; } = "";

    public int UnreadCount { get; set; }
}

/// <summary>A person whose calendar is shown in the calendar tab.</summary>
public sealed class CalendarPerson
{
    /// <summary>E-mail / user principal name, or "me" for the signed-in user.</summary>
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";

    /// <summary>Colour of this person's events, like "#5865F2".</summary>
    public string ColorHex { get; set; } = "#5865F2";

    public bool Visible { get; set; } = true;
}

public sealed class TeamsSettings
{
    /// <summary>Poll interval of the background check (Activity feed + saved rooms). Minimum 15.</summary>
    public int NotificationPollSeconds { get; set; } = 60;

    /// <summary>Refresh interval of the chat that is open right now. Minimum 3.</summary>
    public int ChatPollSeconds { get; set; } = 8;

    public bool NotificationsEnabled { get; set; } = true;

    /// <summary>Show a pop-up card (toast) inside the Teams window for a new notification.</summary>
    public bool ToastsEnabled { get; set; } = true;

    public int ToastSeconds { get; set; } = 8;

    /// <summary>Also check the saved (not muted) rooms for new messages, not only the Activity feed.</summary>
    public bool ScanSavedRooms { get; set; } = true;

    /// <summary>"Day", "Week" or "Month".</summary>
    public string CalendarView { get; set; } = "Week";

    public bool ShowWeekends { get; set; }
    public int DayStartHour { get; set; } = 8;
    public int DayEndHour { get; set; } = 20;
}

public sealed class TeamsWindowState
{
    public double Width { get; set; } = 1180;
    public double Height { get; set; } = 760;

    /// <summary>"Chats", "Calendar", "Activity" or "Settings".</summary>
    public string Tab { get; set; } = "Chats";

    public string? LastRoomId { get; set; }
}

/// <summary>Everything that is saved to disk (one JSON file).</summary>
public sealed class TeamsState
{
    public List<SavedRoom> Rooms { get; set; } = new();
    public List<CalendarPerson> People { get; set; } = new();
    public TeamsSettings Settings { get; set; } = new();
    public TeamsWindowState Window { get; set; } = new();

    /// <summary>Ids of Activity-feed items that were already shown (newest last, capped).</summary>
    public List<string> SeenNotificationIds { get; set; } = new();

    /// <summary>Time of the newest Activity-feed item that was already seen.</summary>
    public DateTimeOffset? LastNotificationUtc { get; set; }
}
