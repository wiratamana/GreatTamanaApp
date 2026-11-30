using System.Text.RegularExpressions;
using Avalonia.Threading;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>One entry of the Activity tab: a Teams activity-feed item or a new message of a saved room.</summary>
public sealed class NotificationItem
{
    public string Id { get; set; } = "";
    public DateTimeOffset TimeUtc { get; set; }

    /// <summary>"mention", "reply", "reaction", "message", "meeting" or "other".</summary>
    public string Kind { get; set; } = "other";

    /// <summary>Short headline, for example "Anna mentioned you".</summary>
    public string Title { get; set; } = "";

    /// <summary>One-line text of the message it is about.</summary>
    public string Preview { get; set; } = "";

    /// <summary>Teams room id. Empty for meeting updates.</summary>
    public string RoomId { get; set; } = "";
    public string RoomName { get; set; } = "";
    public string? MessageId { get; set; }
    public string SenderName { get; set; } = "";
    public string SenderId { get; set; } = "";
    public bool IsRead { get; set; }

    /// <summary>The raw feed item (null for "message" items).</summary>
    public TeamsNotification? Source { get; set; }
}

/// <summary>
/// Background check while the Teams window is open (no UI code, read only).
/// Source 1: the Teams Activity feed (mentions, replies, reactions, meeting updates).
/// Source 2: new messages in the saved rooms (a few rooms per poll, round-robin).
/// Everything runs on the UI thread (DispatcherTimer + await); all events are raised on the UI thread.
/// </summary>
public sealed class NotificationPoller
{
    private const int MaxItems = 200;
    private const int MaxSeenIds = 500;
    private const int MaxRoomsPerPoll = 6;
    private const int FirstPollDelaySeconds = 2;

    private readonly TeamsHub _hub;
    private readonly DispatcherTimer _timer;

    private readonly List<NotificationItem> _items = new();
    private readonly Dictionary<string, NotificationItem> _byId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastNotified = new(StringComparer.OrdinalIgnoreCase);

    private NotificationItem[] _snapshot = Array.Empty<NotificationItem>();
    private bool _running;
    private int _generation;
    private bool _firstPollDone;
    private int _failures;
    private int _roomCursor;
    private DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;

    public NotificationPoller(TeamsHub hub)
    {
        _hub = hub;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FirstPollDelaySeconds) };
        _timer.Tick += OnTick;
    }

    /// <summary>Newest first, at most 200 entries. A snapshot: safe to loop over while the poller works.</summary>
    public IReadOnlyList<NotificationItem> Items => _snapshot;

    public int UnreadCount { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? LastPollUtc { get; private set; }
    public bool IsPolling { get; private set; }

    /// <summary>The list or a read flag changed.</summary>
    public event Action? ItemsChanged;

    /// <summary>A genuinely new item arrived (never raised for the first load after Start).</summary>
    public event Action<NotificationItem>? NewItem;

    /// <summary>LastError, LastPollUtc or IsPolling changed.</summary>
    public event Action? StatusChanged;

    /// <summary>"oneOnOne", "self", "meeting" or "group" - a guess from the room id.</summary>
    public static string GuessKind(string roomId)
    {
        if (string.IsNullOrEmpty(roomId)) return "unknown";
        if (roomId == "48:notes") return "self";
        if (roomId.Contains("@unq.gbl.spaces", StringComparison.OrdinalIgnoreCase)) return "oneOnOne";
        if (roomId.Contains("meeting_", StringComparison.OrdinalIgnoreCase)) return "meeting";
        return "group";
    }

    // ── Lifetime ─────────────────────────────────────────────────────────────

    /// <summary>Starts polling (first poll after about 2 seconds). Safe to call twice.</summary>
    public void Start()
    {
        if (_running) return;
        _running = true;
        _generation++;
        _startedUtc = DateTimeOffset.UtcNow;
        _firstPollDone = false;
        _failures = 0;
        _roomCursor = 0;
        _lastNotified.Clear();

        _seenKeys.Clear();
        foreach (string key in _hub.Store.State.SeenNotificationIds) _seenKeys.Add(key);

        _hub.Store.Changed -= OnStoreChanged;
        _hub.Store.Changed += OnStoreChanged;

        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(FirstPollDelaySeconds);
        _timer.Start();
    }

    /// <summary>Stops polling. A poll that is still running is ignored when it finishes.</summary>
    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _generation++;
        _timer.Stop();
        _hub.Store.Changed -= OnStoreChanged;
    }

    // ── Timer ────────────────────────────────────────────────────────────────

    private async void OnTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (!_running) return;
        int gen = _generation;

        try
        {
            if (_hub.Store.State.Settings.NotificationsEnabled)
                await PollCoreAsync();
        }
        catch (Exception ex)
        {
            // PollCoreAsync handles its own errors; this is only a safety net.
            LastError = TeamsService.Describe(ex);
            StatusChanged?.Invoke();
        }
        finally
        {
            if (_running && gen == _generation) Rearm();
        }
    }

    private void Rearm()
    {
        int baseSeconds = Math.Max(15, _hub.Store.State.Settings.NotificationPollSeconds);
        double seconds = baseSeconds;
        if (_failures > 0)
            seconds = Math.Max(baseSeconds, Math.Min(baseSeconds * Math.Pow(2, Math.Min(_failures, 10)), 300));

        _timer.Interval = TimeSpan.FromSeconds(seconds);
        _timer.Start();
    }

    /// <summary>Runs one poll now (Refresh button). Does nothing when a poll is already running.</summary>
    public Task PollNowAsync() => PollCoreAsync();

    // ── One poll ─────────────────────────────────────────────────────────────

    private async Task PollCoreAsync()
    {
        if (IsPolling) return;

        int gen = _generation;
        bool first = !_firstPollDone;
        IsPolling = true;
        StatusChanged?.Invoke();

        var toRaise = new List<NotificationItem>();
        bool changed = false;
        bool feedOk = false, roomsOk = false;
        string? feedError = null, roomError = null;

        try
        {
            try
            {
                changed |= await PollFeedAsync(first, gen, toRaise);
                feedOk = gen == _generation;
            }
            catch (Exception ex)
            {
                feedError = TeamsService.Describe(ex);
            }

            if (gen == _generation && _hub.Store.State.Settings.ScanSavedRooms)
            {
                try
                {
                    (bool anySuccess, string? error, bool roomsChanged) = await ScanRoomsAsync(gen, toRaise);
                    roomsOk = anySuccess;
                    roomError = error;
                    changed |= roomsChanged;
                }
                catch (Exception ex)
                {
                    roomError = TeamsService.Describe(ex);
                }
            }
        }
        finally
        {
            IsPolling = false;
        }

        if (gen != _generation)
        {
            // Stop() was called while we were polling: drop the result.
            StatusChanged?.Invoke();
            return;
        }

        if (feedOk) _firstPollDone = true;

        changed |= RefreshRoomReadFlags();

        bool success = feedOk || roomsOk;
        if (success)
        {
            LastPollUtc = DateTimeOffset.UtcNow;
            _failures = 0;
        }
        else
        {
            _failures++;
        }
        LastError = feedError ?? roomError;

        if (changed) Publish();
        StatusChanged?.Invoke();

        foreach (NotificationItem item in toRaise.OrderBy(i => i.TimeUtc))
            NewItem?.Invoke(item);
    }

    // ── Source 1: Activity feed ──────────────────────────────────────────────

    private async Task<bool> PollFeedAsync(bool first, int gen, List<NotificationItem> toRaise)
    {
        TeamsState state = _hub.Store.State;
        DateTimeOffset? since = null;
        if (!first && state.LastNotificationUtc is DateTimeOffset last) since = last.AddMinutes(-2);

        List<TeamsNotification> feed = await _hub.Service.GetNotificationsAsync(50, since, false);
        if (gen != _generation) return false;

        bool changed = false, persist = false;
        DateTimeOffset newest = state.LastNotificationUtc ?? DateTimeOffset.MinValue;

        foreach (TeamsNotification n in feed.OrderBy(x => x.TimeUtc))
        {
            if (string.IsNullOrEmpty(n.Id)) continue;

            string key = $"{n.Id}|{n.TimeUtc.Ticks}";
            bool isNewKey = _seenKeys.Add(key);
            if (isNewKey)
            {
                state.SeenNotificationIds.Add(key);
                persist = true;
            }
            if (n.TimeUtc > newest) newest = n.TimeUtc;

            NotificationItem current;
            if (_byId.TryGetValue(n.Id, out NotificationItem? existing))
            {
                if (n.TimeUtc > existing.TimeUtc)
                {
                    // Updated in place by a new reply / reaction: replace it.
                    _items.Remove(existing);
                    current = ToItem(n);
                    AddItem(current);
                    changed = true;
                }
                else
                {
                    current = existing;
                    if (n.IsRead && !existing.IsRead)
                    {
                        existing.IsRead = true;
                        changed = true;
                    }
                }
            }
            else
            {
                current = ToItem(n);
                AddItem(current);
                changed = true;
            }

            if (isNewKey && !first && !n.IsRead) toRaise.Add(current);
        }

        if (state.SeenNotificationIds.Count > MaxSeenIds)
            state.SeenNotificationIds.RemoveRange(0, state.SeenNotificationIds.Count - MaxSeenIds);

        if (state.LastNotificationUtc == null || newest > state.LastNotificationUtc)
        {
            state.LastNotificationUtc = newest == DateTimeOffset.MinValue ? state.LastNotificationUtc : newest;
            persist = true;
        }
        if (persist) _hub.Store.Save();

        return changed;
    }

    private NotificationItem ToItem(TeamsNotification n)
    {
        string type = n.ActivityType.ToLowerInvariant();
        string sub = n.ActivitySubtype.ToLowerInvariant();

        string kind;
        if (type.Contains("mention")) kind = "mention";
        else if (type.Contains("reaction")) kind = "reaction";
        else if (type.Contains("reply")) kind = "reply";
        else if (type == "msgraph" || type.Contains("meeting") || sub.Contains("meeting")) kind = "meeting";
        else kind = "other";

        string name = n.SourceUserName.Trim();
        if (name.Length == 0) name = n.SourceUserId.StartsWith("28:app:", StringComparison.OrdinalIgnoreCase) ? "An app" : "Someone";

        string title = kind switch
        {
            "mention" => sub switch
            {
                "everyone" => $"{name} mentioned everyone",
                "channel" => $"{name} mentioned the channel",
                _ => $"{name} mentioned you",
            },
            "reply" => $"{name} replied to your message",
            "reaction" => sub.Length > 0 ? $"{name} reacted {ReactionGlyph(sub)} to your message" : $"{name} reacted to your message",
            "meeting" => "Meeting updated",
            _ => $"{name} · {n.ActivityType}",
        };

        string roomName = n.SourceThreadTopic.Trim();
        if (roomName.Length == 0 && n.SourceThreadId.Length > 0)
        {
            SavedRoom? saved = _hub.Store.FindRoom(n.SourceThreadId);
            if (saved != null) roomName = saved.Name;
            else if (GuessKind(n.SourceThreadId) == "oneOnOne" && n.SourceUserName.Trim().Length > 0) roomName = n.SourceUserName.Trim();
        }
        if (roomName.Length == 0) roomName = kind == "meeting" ? "Meeting" : "Chat";

        return new NotificationItem
        {
            Id = n.Id,
            TimeUtc = n.TimeUtc,
            Kind = kind,
            Title = title,
            Preview = OneLine(n.Preview),
            RoomId = n.SourceThreadId,
            RoomName = roomName,
            MessageId = string.IsNullOrEmpty(n.SourceMessageId) ? null : n.SourceMessageId,
            SenderName = n.SourceUserName.Trim(),
            SenderId = n.SourceUserId,
            IsRead = n.IsRead,
            Source = n,
        };
    }

    private static string ReactionGlyph(string subtype) => subtype switch
    {
        "like" => "👍",
        "heart" => "❤",
        "laugh" => "😆",
        "surprised" => "😮",
        "sad" => "🙁",
        "angry" => "😠",
        _ => subtype,
    };

    // ── Source 2: saved rooms ────────────────────────────────────────────────

    private async Task<(bool AnySuccess, string? Error, bool Changed)> ScanRoomsAsync(int gen, List<NotificationItem> toRaise)
    {
        TeamsStore store = _hub.Store;
        List<SavedRoom> candidates = store.State.Rooms.Where(r => !r.Muted).ToList();
        if (candidates.Count == 0) return (false, null, false);

        // Round-robin: a few rooms per poll, the next poll continues where this one stopped.
        int take = Math.Min(MaxRoomsPerPoll, candidates.Count);
        var batch = new List<SavedRoom>();
        for (int i = 0; i < take; i++) batch.Add(candidates[(_roomCursor + i) % candidates.Count]);
        _roomCursor = (_roomCursor + take) % candidates.Count;

        string? selfId = null;
        try { selfId = (await _hub.Service.GetSelfAsync()).Id; }
        catch { /* unknown: nothing is treated as "mine" */ }
        if (gen != _generation) return (false, null, false);

        int attempted = 0, failed = 0;
        string? lastError = null;
        bool changed = false, storeChanged = false;

        foreach (SavedRoom room in batch)
        {
            if (gen != _generation) break;
            if (_hub.IsWindowActive && string.Equals(_hub.ActiveRoomId, room.Id, StringComparison.OrdinalIgnoreCase)) continue;

            attempted++;
            try
            {
                DateTimeOffset since = room.LastReadUtc ?? room.AddedUtc;
                List<TeamsMessage> messages = await _hub.Service.GetMessagesAsync(room.Id, since, null, 20);
                if (gen != _generation) break;

                var ordered = messages.OrderBy(m => m.TimeUtc).ToList();
                if (ordered.Count == 0)
                {
                    if (room.UnreadCount != 0) { room.UnreadCount = 0; storeChanged = true; }
                    continue;
                }

                var unread = ordered
                    .Where(m => m.TimeUtc > since && !(selfId != null && string.Equals(m.SenderId, selfId, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                if (room.UnreadCount != unread.Count)
                {
                    room.UnreadCount = unread.Count;
                    storeChanged = true;
                }

                TeamsMessage newest = ordered[^1];
                if (room.LastMessageUtc == null || newest.TimeUtc > room.LastMessageUtc)
                    store.UpdateRoomLast(room.Id, newest.TimeUtc, PreviewOf(newest));

                DateTimeOffset notifiedAfter = _lastNotified.TryGetValue(room.Id, out DateTimeOffset ln) ? ln : _startedUtc;
                if (notifiedAfter < _startedUtc) notifiedAfter = _startedUtc;

                bool oneToOne = room.Kind is "oneOnOne" or "self";
                for (int i = 0; i < unread.Count; i++)
                {
                    TeamsMessage m = unread[i];
                    string id = $"msg:{room.Id}:{m.Id}";
                    if (_byId.ContainsKey(id)) continue;

                    // Old unread messages: list only the newest one per room, so the Activity list is not flooded.
                    bool isNew = m.TimeUtc > _startedUtc;
                    if (!isNew && i != unread.Count - 1) continue;

                    string sender = m.SenderName.Trim().Length > 0 ? m.SenderName.Trim() : "Someone";
                    var item = new NotificationItem
                    {
                        Id = id,
                        TimeUtc = m.TimeUtc,
                        Kind = "message",
                        Title = oneToOne ? sender : $"{sender} in {room.Name}",
                        Preview = PreviewOf(m),
                        RoomId = room.Id,
                        RoomName = room.Name,
                        MessageId = m.Id,
                        SenderName = sender,
                        SenderId = m.SenderId,
                        IsRead = false,
                    };
                    AddItem(item);
                    changed = true;
                    if (m.TimeUtc > notifiedAfter) toRaise.Add(item);
                }

                if (unread.Count > 0)
                {
                    DateTimeOffset max = unread.Max(m => m.TimeUtc);
                    _lastNotified[room.Id] = max > notifiedAfter ? max : notifiedAfter;
                }
            }
            catch (Exception ex)
            {
                failed++;
                lastError = TeamsService.Describe(ex);
            }
        }

        if (storeChanged) store.Commit();

        bool anySuccess = attempted > failed;
        string? error = attempted > 0 && failed == attempted ? lastError : null;
        return (anySuccess, error, changed);
    }

    private static string PreviewOf(TeamsMessage m)
    {
        string text = OneLine(m.Text);
        if (text.Length > 0) return text;
        return m.Files.Count > 0 ? "📎 " + m.Files[0].Name : "";
    }

    // ── Items ────────────────────────────────────────────────────────────────

    private void AddItem(NotificationItem item)
    {
        _items.Add(item);
        _byId[item.Id] = item;
    }

    /// <summary>Sorts, trims, takes a new snapshot and tells the UI.</summary>
    private void Publish()
    {
        _items.Sort((a, b) => b.TimeUtc.CompareTo(a.TimeUtc));
        if (_items.Count > MaxItems)
        {
            for (int i = MaxItems; i < _items.Count; i++) _byId.Remove(_items[i].Id);
            _items.RemoveRange(MaxItems, _items.Count - MaxItems);
        }

        _snapshot = _items.ToArray();
        UnreadCount = _items.Count(i => !i.IsRead);
        ItemsChanged?.Invoke();
    }

    /// <summary>"message" items become read when the user opened that room after them.</summary>
    private bool RefreshRoomReadFlags()
    {
        bool changed = false;
        foreach (NotificationItem item in _items)
        {
            if (item.IsRead || item.Kind != "message" || item.RoomId.Length == 0) continue;
            SavedRoom? room = _hub.Store.FindRoom(item.RoomId);
            if (room?.LastReadUtc != null && room.LastReadUtc >= item.TimeUtc)
            {
                item.IsRead = true;
                changed = true;
            }
        }
        return changed;
    }

    private void OnStoreChanged()
    {
        if (IsPolling) return;
        if (RefreshRoomReadFlags()) Publish();
    }

    public void MarkRead(NotificationItem item)
    {
        if (item.IsRead) return;
        item.IsRead = true;
        Publish();
    }

    public void MarkAllRead()
    {
        bool any = false;
        foreach (NotificationItem item in _items)
        {
            if (item.IsRead) continue;
            item.IsRead = true;
            any = true;
        }
        if (any) Publish();
    }

    private static string OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = Regex.Replace(text, @"\s+", " ").Trim();
        return s.Length > 160 ? s[..160] + "…" : s;
    }
}
