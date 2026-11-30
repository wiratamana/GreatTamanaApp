using GTA.Core;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>The signed-in user.</summary>
public sealed class SelfInfo
{
    /// <summary>AAD object id (same format as <see cref="TeamsMessage.SenderId"/>).</summary>
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Mail { get; set; } = "";
    public string UserPrincipalName { get; set; } = "";
}

/// <summary>
/// Async wrapper over <see cref="TeamsApi"/> (GTA.Tools.Impl). TeamsApi is synchronous and blocks, so every call
/// runs on the thread pool here; the UI thread is never blocked. All methods throw on failure:
/// show <see cref="Describe"/> to the user.
/// </summary>
public sealed class TeamsService
{
    private SelfInfo? _self;
    private Task<SelfInfo>? _selfTask;

    /// <summary>The signed-in user, or null until <see cref="GetSelfAsync"/> finished once.</summary>
    public SelfInfo? Self => _self;

    public Task<List<TeamsRoom>> GetRoomsAsync(int max = 500)
        => Task.Run(() => TeamsApi.FetchRooms(max));

    /// <summary>Newest messages inside the range (null = open end), OLDEST FIRST.</summary>
    public Task<List<TeamsMessage>> GetMessagesAsync(string roomId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int max)
        => Task.Run(() => TeamsApi.ReadMessages(roomId, fromUtc, toUtc, max));

    public Task<TeamsPostResult> SendAsync(string roomId, string text, IReadOnlyList<string>? files = null,
        TeamsTextFormat format = TeamsTextFormat.Markdown)
        => Task.Run(() => TeamsApi.PostMessage(roomId, text, files ?? Array.Empty<string>(), format));

    public Task<TeamsEditResult> EditAsync(string roomId, string messageId, string text,
        TeamsTextFormat format = TeamsTextFormat.Markdown)
        => Task.Run(() => TeamsApi.EditMessage(roomId, messageId, text, format));

    public Task<List<TeamsUser>> SearchUsersAsync(string query, int top = 10)
        => Task.Run(() => TeamsApi.SearchUsers(query, top));

    public Task<TeamsUser?> GetUserAsync(string idOrMriOrUpn)
        => Task.Run(() => TeamsApi.FetchUser(idOrMriOrUpn));

    /// <summary>Activity feed, newest first. READ ONLY.</summary>
    public Task<List<TeamsNotification>> GetNotificationsAsync(int max, DateTimeOffset? sinceUtc, bool unreadOnly)
        => Task.Run(() => TeamsApi.FetchNotifications(max, sinceUtc, unreadOnly, null));

    /// <summary>
    /// Calendars of people ("me" = signed-in user) for [fromLocal, toLocalExclusive) in this PC's time zone.
    /// One result per person, same order. A person that cannot be read has Error set (the others are still valid).
    /// </summary>
    public Task<List<TeamsCalendarResult>> GetCalendarsAsync(IReadOnlyList<string> users, DateTime fromLocal,
        DateTime toLocalExclusive, int maxEventsPerUser = 500)
        => Task.Run(() =>
        {
            DateTimeOffset from = new(DateTime.SpecifyKind(fromLocal, DateTimeKind.Unspecified));
            DateTimeOffset to = new(DateTime.SpecifyKind(toLocalExclusive, DateTimeKind.Unspecified));
            return TeamsApi.FetchCalendars(users, from.ToUniversalTime(), to.ToUniversalTime(), maxEventsPerUser);
        });

    /// <summary>Who am I. Cached after the first success; parallel callers share one request.</summary>
    public Task<SelfInfo> GetSelfAsync()
    {
        if (_self != null) return Task.FromResult(_self);
        lock (this)
        {
            return _selfTask ??= LoadSelfAsync();
        }
    }

    private async Task<SelfInfo> LoadSelfAsync()
    {
        try
        {
            SelfInfo info = await Task.Run(() =>
            {
                AccountCredential cred = CredentialManager.Load(AccountKind.PrimaryAccount);
                TeamsUser? u = TeamsApi.FetchUser(cred.Id);
                if (u == null) throw new InvalidOperationException($"Could not find the signed-in user \"{cred.Id}\" in the directory.");
                return new SelfInfo { Id = u.Id, DisplayName = u.DisplayName, Mail = u.Mail, UserPrincipalName = u.UserPrincipalName };
            });
            _self = info;
            return info;
        }
        catch
        {
            lock (this) _selfTask = null; // allow a retry
            throw;
        }
    }

    /// <summary>
    /// Finds the 1:1 chat with a user. 1) an existing "oneOnOne" room with the same name, 2) the standard Teams
    /// 1:1 id (19:{idA}_{idB}@unq.gbl.spaces, ids sorted) if Teams can read it. Returns null if no such chat exists yet.
    /// (There is no "create chat" function in TeamsApi, so a brand-new conversation cannot be started from here.)
    /// </summary>
    public async Task<TeamsRoom?> FindDirectRoomAsync(TeamsUser user, IReadOnlyList<TeamsRoom>? knownRooms = null)
    {
        List<TeamsRoom> rooms = knownRooms?.ToList() ?? await GetRoomsAsync();
        TeamsRoom? byName = rooms.FirstOrDefault(r =>
            r.Kind == "oneOnOne" && string.Equals(r.Name.Trim(), user.DisplayName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (byName != null) return byName;

        SelfInfo me = await GetSelfAsync();
        if (string.IsNullOrEmpty(user.Id) || string.IsNullOrEmpty(me.Id)) return null;

        string a = me.Id.ToLowerInvariant(), b = user.Id.ToLowerInvariant();
        if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);

        foreach (string id in new[] { $"19:{a}_{b}@unq.gbl.spaces", $"19:{b}_{a}@unq.gbl.spaces" })
        {
            try
            {
                List<TeamsMessage> probe = await GetMessagesAsync(id, null, null, 1);
                if (probe.Count > 0) return new TeamsRoom { Id = id, Name = user.DisplayName, Kind = "oneOnOne" };
            }
            catch
            {
                // try the next form
            }
        }
        return null;
    }

    /// <summary>Short, human text of an exception (innermost message, no stack, no secrets).</summary>
    public static string Describe(Exception ex)
    {
        while (ex is AggregateException ag && ag.InnerExceptions.Count > 0) ex = ag.InnerExceptions[0];
        string msg = ex.Message.Trim();
        if (msg.Length > 400) msg = msg[..400] + "…";
        return msg;
    }
}
