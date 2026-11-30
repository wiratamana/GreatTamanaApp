using System.Text.Json;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// Local storage of the Teams window: added rooms, calendar people, settings, window state.
/// File: %LOCALAPPDATA%\GreatTamanaApp\Teams\teams_state.json (never contains tokens or passwords).
/// Use it from the UI thread only. <see cref="Changed"/> fires synchronously after every change that was saved.
/// </summary>
public sealed class TeamsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;

    public TeamsState State { get; private set; } = new();

    /// <summary>Rooms, people or settings changed (rooms: added/removed/renamed/pinned/muted/unread).</summary>
    public event Action? Changed;

    public TeamsStore()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GreatTamanaApp", "Teams");
        _path = Path.Combine(dir, "teams_state.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
                State = JsonSerializer.Deserialize<TeamsState>(File.ReadAllText(_path)) ?? new TeamsState();
        }
        catch
        {
            // Damaged file: keep a copy and start clean.
            try { File.Move(_path, _path + ".bad", overwrite: true); } catch { }
            State = new TeamsState();
        }

        // Defaults for a first start: the signed-in user's own calendar.
        if (State.People.Count == 0)
            State.People.Add(new CalendarPerson { Email = "me", DisplayName = "Me", ColorHex = "#5865F2" });

        State.Settings.NotificationPollSeconds = Math.Max(15, State.Settings.NotificationPollSeconds);
        State.Settings.ChatPollSeconds = Math.Max(3, State.Settings.ChatPollSeconds);
    }

    /// <summary>Writes the file (atomic: temp file + move). Does NOT raise <see cref="Changed"/>.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(State, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Saving is best effort; the app keeps working with the in-memory state.
        }
    }

    /// <summary>Save + raise <see cref="Changed"/>.</summary>
    public void Commit()
    {
        Save();
        Changed?.Invoke();
    }

    // ── Rooms ────────────────────────────────────────────────────────────────

    public SavedRoom? FindRoom(string roomId)
        => State.Rooms.FirstOrDefault(r => string.Equals(r.Id, roomId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds a room (or returns the existing one). Never adds the same id twice.</summary>
    public SavedRoom AddRoom(TeamsRoom room)
    {
        SavedRoom? existing = FindRoom(room.Id);
        if (existing != null) return existing;

        var saved = new SavedRoom
        {
            Id = room.Id,
            Name = string.IsNullOrWhiteSpace(room.Name) ? room.Id : room.Name,
            Kind = room.Kind,
            AddedUtc = DateTimeOffset.UtcNow,
            LastReadUtc = DateTimeOffset.UtcNow, // do not flag the whole history as unread
        };
        State.Rooms.Add(saved);
        Commit();
        return saved;
    }

    /// <summary>Removes the room from the LOCAL list only. Nothing is deleted in Teams.</summary>
    public bool RemoveRoom(string roomId)
    {
        SavedRoom? r = FindRoom(roomId);
        if (r == null) return false;
        State.Rooms.Remove(r);
        if (string.Equals(State.Window.LastRoomId, roomId, StringComparison.OrdinalIgnoreCase)) State.Window.LastRoomId = null;
        Commit();
        return true;
    }

    /// <summary>Marks a room as read up to now (unread = 0).</summary>
    public void MarkRoomRead(string roomId, DateTimeOffset? readUntilUtc = null)
    {
        SavedRoom? r = FindRoom(roomId);
        if (r == null) return;
        r.LastReadUtc = readUntilUtc ?? DateTimeOffset.UtcNow;
        r.UnreadCount = 0;
        Commit();
    }

    /// <summary>Remembers the newest message of a room (preview in the list). Does not touch unread.</summary>
    public void UpdateRoomLast(string roomId, DateTimeOffset timeUtc, string preview)
    {
        SavedRoom? r = FindRoom(roomId);
        if (r == null) return;
        if (r.LastMessageUtc != null && timeUtc < r.LastMessageUtc) return;
        r.LastMessageUtc = timeUtc;
        r.LastPreview = preview.Length > 140 ? preview[..140] : preview;
        Commit();
    }

    public int TotalUnread => State.Rooms.Where(r => !r.Muted).Sum(r => r.UnreadCount);

    // ── Calendar people ──────────────────────────────────────────────────────

    private static readonly string[] PersonColors =
        { "#5865F2", "#E5A23C", "#43B581", "#E0607E", "#3BA7D9", "#A778E0", "#E2784B", "#6FBF73" };

    public CalendarPerson? FindPerson(string email)
        => State.People.FirstOrDefault(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds a person (or returns the existing one). Picks the next free colour.</summary>
    public CalendarPerson AddPerson(string email, string displayName)
    {
        CalendarPerson? existing = FindPerson(email);
        if (existing != null) return existing;

        string color = PersonColors.FirstOrDefault(c => State.People.All(p => !string.Equals(p.ColorHex, c, StringComparison.OrdinalIgnoreCase)))
                       ?? PersonColors[State.People.Count % PersonColors.Length];
        var p = new CalendarPerson { Email = email, DisplayName = displayName, ColorHex = color };
        State.People.Add(p);
        Commit();
        return p;
    }

    /// <summary>Removes a person. "me" can be removed too, but the calendar tab then shows nobody until someone is added.</summary>
    public bool RemovePerson(string email)
    {
        CalendarPerson? p = FindPerson(email);
        if (p == null) return false;
        State.People.Remove(p);
        Commit();
        return true;
    }
}
