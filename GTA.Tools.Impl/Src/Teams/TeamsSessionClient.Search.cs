
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GTA.Tools.Impl.Teams;

// Search part of the client: full text search over all Teams messages the user can see (chats, group chats, meeting
// chats, channels), with filters.
//
// How it works (proven with a smoke test against the real tenant):
//   * The Teams web client does not search through Graph or the chat service. It calls the Microsoft 365 "substrate"
//     search service: POST https://substrate.office.com/searchservice/api/v2/query, entityType "Message", contentSource "Teams".
//     The token comes from the SAME refresh_token as every other Teams call (scope https://substrate.office.com/.default).
//     Microsoft Graph /search/query answers 403 for this client (no Chat.Read), so it is not used.
//   * The query is KQL. Filters that the service understands are sent in the query: from:"name", sent>=date,
//     ClientThreadId:"room id", hasattachments:true, IsMentioned:true, and the room kind (wildcards on the room id, or
//     TeamName:* for channels). IsRead:false gives HTTP 500, so "unread" is only a client side filter.
//   * EVERY filter is also checked again on the client. The server side part only makes the result smaller, so a
//     filter that the server ignores can never give a wrong hit.
//   * Result is newest first, 50 per page ("from" = offset). Nothing here changes data in Teams.
public sealed partial class TeamsSessionClient
{
    private const string SubstrateScope = "https://substrate.office.com/.default";
    private const string SubstrateSearchUrl = "https://substrate.office.com/searchservice/api/v2/query";

    /// <summary>Hits read from the service per request.</summary>
    private const int SearchPageSize = 50;

    /// <summary>Safety stop: at most this many pages (= 500 messages) are read for one search.</summary>
    private const int SearchMaxPages = 10;

    /// <summary>At most this many people are looked up (for the names of 1:1 chats) per search.</summary>
    private const int SearchMaxNameLookups = 40;

    private const string ExtFrom = "SkypeSpaces_ConversationPost_Extension_FromSkypeInternalId";
    private const string ExtThreadType = "SkypeSpaces_ConversationPost_Extension_ThreadType";

    private string? _substrateAccessToken;

    /// <summary>Names of group / meeting chats (room id -> name). Loaded once per client, only when a hit needs it.</summary>
    private Dictionary<string, string>? _searchRoomNames;
    private bool _searchRoomNamesTried;

    /// <summary>Display names of people (object id -> name), so a name is looked up only once.</summary>
    private readonly Dictionary<string, string> _searchUserNames = new(StringComparer.OrdinalIgnoreCase);

    #region Substrate token + request

    private async Task<string> GetSubstrateAccessTokenAsync()
    {
        if (!string.IsNullOrEmpty(_substrateAccessToken) && GetJwtExpiryUtc(_substrateAccessToken) > DateTime.UtcNow.AddMinutes(2))
            return _substrateAccessToken;

        EnsureBootstrapped();
        if (string.IsNullOrEmpty(_refreshToken))
            throw new InvalidOperationException(
                "No refresh_token is available, so a search token cannot be created. " +
                "Delete the cached Teams session file and sign in again (full login).");

        var fields = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = SubstrateScope,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _refreshToken!,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://login.microsoftonline.com/common/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(fields),
        };
        req.Headers.Referrer = new Uri("https://teams.microsoft.com/");
        req.Headers.Add("Origin", "https://teams.microsoft.com");
        using var resp = await _http.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Search-scoped refresh_token grant failed (status {(int)resp.StatusCode}). Body: {body}");

        using var doc = JsonDocument.Parse(body);
        _substrateAccessToken = doc.RootElement.GetProperty("access_token").GetString()!;
        Log("Acquired search-scoped access_token (aud=https://substrate.office.com).");
        return _substrateAccessToken;
    }

    private async Task<string> PostSubstrateSearchAsync(string queryString, string displayQuery, int from, int size)
    {
        string token = await GetSubstrateAccessTokenAsync();
        var payload = new
        {
            entityRequests = new[]
            {
                new
                {
                    entityType = "Message",
                    contentSources = new[] { "Teams" },
                    fields = new[]
                    {
                        "Extension_SkypeSpaces_ConversationPost_Extension_FromSkypeInternalId_String",
                        "Extension_SkypeSpaces_ConversationPost_Extension_ThreadType_String",
                        "Extension_SkypeSpaces_ConversationPost_Extension_SkypeGroupId_String",
                    },
                    propertySet = "Optimized",
                    query = new { queryString, displayQueryString = displayQuery },
                    size,
                    from,
                },
            },
            cvid = Guid.NewGuid().ToString(),
            logicalId = Guid.NewGuid().ToString(),
            scenario = new { Name = "powerSearch" },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, SubstrateSearchUrl) { Content = JsonContent(payload) };
        Common.CorporateNet.Repeatable(req); // a search only reads, so a repeat after a proxy reset is harmless
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Accept", "application/json");
        using var resp = await _http.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        _dumper?.Dump("teams_search.json", $"QUERY: {queryString}  from={from} size={size}\n\nRESPONSE (status {(int)resp.StatusCode}):\n{body}");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"POST {SubstrateSearchUrl} failed (status {(int)resp.StatusCode}). " +
                $"Query: {queryString}. Body: {(body.Length > 600 ? body[..600] : body)}");
        return body;
    }

    #endregion

    #region Search

    /// <summary>
    /// Searches all Teams messages the signed-in user can see. Newest first. See <see cref="TeamsSearchRequest"/> for the filters.
    /// </summary>
    public async Task<TeamsSearchResult> SearchMessagesAsync(TeamsSearchRequest request)
    {
        EnsureBootstrapped();
        var result = new TeamsSearchResult();
        int max = Math.Clamp(request.MaxResults, 1, 200);

        // --- who is the sender we look for? ---
        string? senderOid = NormalizeOid(request.SenderUserId);
        if (request.FromMeOnly)
        {
            if (senderOid != null && !string.Equals(senderOid, _objectId, StringComparison.OrdinalIgnoreCase))
            {
                result.Note = "'from_me_only' and a different sender id were both given. No message can match both.";
                return result;
            }
            senderOid = _objectId;
        }

        string? senderMail = null;
        if (senderOid != null)
        {
            try
            {
                TeamsUser? u = await GetUserAsync(senderOid);
                if (u != null)
                {
                    senderMail = u.Mail.Length > 0 ? u.Mail : u.UserPrincipalName;
                    if (u.DisplayName.Length > 0) _searchUserNames[senderOid] = u.DisplayName;
                }
            }
            catch (Exception ex)
            {
                Log($"Search: could not look up the sender ({ex.Message}); the sender is checked on the client only.");
            }
        }

        // --- build the query ---
        string kql = BuildSearchQuery(request, senderMail);
        result.Query = kql;
        string display = request.Text.Trim().Length > 0 ? request.Text.Trim() : "*";

        var seen = new HashSet<string>(StringComparer.Ordinal);
        int from = 0, pages = 0;
        bool serverHasMore = false, stoppedByLimit = false;

        while (result.Hits.Count < max && pages < SearchMaxPages)
        {
            pages++;
            string body = await PostSubstrateSearchAsync(kql, display, from, SearchPageSize);
            using var doc = JsonDocument.Parse(body);

            var candidates = new List<TeamsSearchHit>();
            int rawCount = 0;
            serverHasMore = false;
            foreach (var entitySet in ArrayOf(doc.RootElement, "EntitySets"))
            {
                foreach (var set in ArrayOf(entitySet, "ResultSets"))
                {
                    if (pages == 1 && set.TryGetProperty("Total", out var totalEl) && totalEl.TryGetInt32(out int total))
                        result.ServerTotal = total;
                    if (set.TryGetProperty("MoreResultsAvailable", out var moreEl) && moreEl.ValueKind == JsonValueKind.True)
                        serverHasMore = true;

                    foreach (var raw in ArrayOf(set, "Results"))
                    {
                        rawCount++;
                        result.Scanned++;
                        TeamsSearchHit? hit = ParseSearchHit(raw);
                        if (hit == null) continue;
                        if (!seen.Add(hit.RoomId + "|" + hit.MessageId)) continue;
                        if (!PassesSearchFilters(hit, request, senderOid)) continue;
                        candidates.Add(hit);
                    }
                }
            }

            if (rawCount == 0) { serverHasMore = false; break; }
            from += rawCount;

            bool needNames = request.ResolveRoomNames || !string.IsNullOrWhiteSpace(request.RoomNameContains);
            if (needNames && candidates.Count > 0) await FillRoomNamesAsync(candidates);

            for (int i = 0; i < candidates.Count; i++)
            {
                TeamsSearchHit hit = candidates[i];
                if (!string.IsNullOrWhiteSpace(request.RoomNameContains) &&
                    hit.RoomName.IndexOf(request.RoomNameContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                result.Hits.Add(hit);
                if (result.Hits.Count >= max)
                {
                    stoppedByLimit = i < candidates.Count - 1 || serverHasMore;
                    break;
                }
            }

            if (!serverHasMore) break;
        }

        result.Hits.Sort((a, b) => b.TimeUtc.CompareTo(a.TimeUtc));

        if (stoppedByLimit)
        {
            result.MoreAvailable = true;
            result.Note = $"Stopped at {max} hits. There are more matches: make the search narrower, or raise the limit.";
        }
        else if (serverHasMore && pages >= SearchMaxPages)
        {
            result.MoreAvailable = true;
            result.Note = $"Stopped after reading {result.Scanned} messages (read limit). There may be more matches: make the search narrower.";
        }
        return result;
    }

    private string BuildSearchQuery(TeamsSearchRequest r, string? senderMail)
    {
        var parts = new List<string>();
        string text = r.Text.Trim();
        if (text.Length > 0) parts.Add($"({text})");

        if (!string.IsNullOrWhiteSpace(r.RoomId))
            parts.Add($"ClientThreadId:\"{Quote(r.RoomId)}\"");

        if (!string.IsNullOrWhiteSpace(senderMail))
            parts.Add($"from:\"{Quote(senderMail)}\"");
        else if (!string.IsNullOrWhiteSpace(r.SenderContains))
            parts.Add($"from:\"{Quote(r.SenderContains)}\"");

        // One day of room on each side: the server compares dates, the exact time is checked on the client.
        if (r.FromUtc.HasValue)
            parts.Add($"sent>={r.FromUtc.Value.UtcDateTime.AddDays(-1):yyyy-MM-dd}");
        if (r.ToUtc.HasValue)
            parts.Add($"sent<={r.ToUtc.Value.UtcDateTime.AddDays(1):yyyy-MM-dd}");

        if (r.HasFiles == true) parts.Add("hasattachments:true");
        if (r.MentionedOnly) parts.Add("IsMentioned:true");

        // Kind of room: the room id shows the kind, and the service can match the id with a wildcard.
        // A team or channel name can only exist in a channel, so that also narrows the search.
        string? kind = r.RoomKind;
        if (string.IsNullOrWhiteSpace(kind) &&
            (!string.IsNullOrWhiteSpace(r.TeamNameContains) || !string.IsNullOrWhiteSpace(r.ChannelNameContains)))
            kind = "channel";
        string? kindClause = KindQuery(kind);
        if (kindClause != null) parts.Add(kindClause);

        parts.Add("NOT (isClientSoftDeleted:TRUE)");
        return string.Join(" AND ", parts);
    }

    private string? KindQuery(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        const string meeting = "ClientThreadId:19:meeting_*";
        // A wildcard on "...@thread.tacv2" finds nothing in the service, and TeamName:* misses most channel messages
        // (found by the completeness smoke test). The thread type of the message is the reliable way: topic = channel, chat = any chat.
        // topic = normal channel, space = the "General" channel of a team (found by the completeness smoke test).
        const string typeProp = "Extension_SkypeSpaces_ConversationPost_Extension_ThreadType_String";
        const string channel = $"({typeProp}:topic OR {typeProp}:space OR {typeProp}:sharedspace)";
        const string anyChat = $"{typeProp}:chat";
        const string oneToOne = "ClientThreadId:*@unq.gbl.spaces";
        switch (kind.Trim().ToLowerInvariant())
        {
            case "oneonone": return $"({oneToOne} AND NOT ClientThreadId:\"48:notes\")";
            case "self":
                return _objectId != null
                    ? $"(ClientThreadId:\"{SelfChatId}\" OR ClientThreadId:\"19:{_objectId}_{_objectId}@unq.gbl.spaces\")"
                    : $"ClientThreadId:\"{SelfChatId}\"";
            case "meeting": return meeting;
            case "channel": return channel;
            case "group": return $"(ClientThreadId:*@thread.v2 AND NOT {meeting})";
            case "chat": return $"({anyChat} OR ClientThreadId:\"{SelfChatId}\")";
            default: return null;
        }
    }

    private static string Quote(string s) => s.Replace("\"", "").Trim();

    private static string? NormalizeOid(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string key = id.Trim();
        const string prefix = "8:orgid:";
        return key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? key[prefix.Length..] : key;
    }

    private static IEnumerable<JsonElement> ArrayOf(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray()) yield return item;
    }

    private static bool BoolOf(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True ||
         (v.ValueKind == JsonValueKind.String && string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Every filter is checked here again, whatever the server did with it.</summary>
    private static bool PassesSearchFilters(TeamsSearchHit h, TeamsSearchRequest r, string? senderOid)
    {
        if (r.FromUtc.HasValue && h.TimeUtc < r.FromUtc.Value) return false;
        if (r.ToUtc.HasValue && h.TimeUtc > r.ToUtc.Value) return false;

        if (!string.IsNullOrWhiteSpace(r.RoomId) &&
            !string.Equals(h.RoomId, r.RoomId.Trim(), StringComparison.OrdinalIgnoreCase)) return false;

        if (!string.IsNullOrWhiteSpace(r.RoomKind) && !KindMatches(h.RoomKind, r.RoomKind)) return false;

        if (!string.IsNullOrWhiteSpace(r.TeamNameContains) &&
            h.TeamName.IndexOf(r.TeamNameContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (!string.IsNullOrWhiteSpace(r.ChannelNameContains) &&
            h.ChannelName.IndexOf(r.ChannelNameContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0) return false;

        if (senderOid != null && !string.Equals(h.SenderId, senderOid, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(r.SenderContains))
        {
            string s = r.SenderContains.Trim();
            if (h.SenderName.IndexOf(s, StringComparison.OrdinalIgnoreCase) < 0 &&
                h.SenderMail.IndexOf(s, StringComparison.OrdinalIgnoreCase) < 0) return false;
        }

        if (r.HasFiles.HasValue && h.HasFiles != r.HasFiles.Value) return false;
        if (r.UnreadOnly && h.IsRead) return false;
        if (r.MentionedOnly && !h.IsMentioned) return false;
        return true;
    }

    /// <summary>"chat" is a shortcut for every kind of chat that is not a channel and not a meeting.</summary>
    internal static bool KindMatches(string actual, string wanted)
    {
        string w = wanted.Trim();
        if (string.Equals(w, "chat", StringComparison.OrdinalIgnoreCase))
            return actual is "oneOnOne" or "group" or "self";
        return string.Equals(actual, w, StringComparison.OrdinalIgnoreCase);
    }

    private TeamsSearchHit? ParseSearchHit(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        JsonElement s = raw.TryGetProperty("Source", out var so) && so.ValueKind == JsonValueKind.Object ? so : raw;

        // Room id + (for a channel reply) the id of the first message of the thread.
        string conv = Str(s, "ClientConversationId"); // "19:...@thread.tacv2;messageid=1718253049107"
        string roomId = Str(s, "ClientThreadId");
        string convMessageId = "";
        int semi = conv.IndexOf(';');
        if (semi >= 0)
        {
            if (roomId.Length == 0) roomId = conv[..semi];
            const string tag = "messageid=";
            int at = conv.IndexOf(tag, semi, StringComparison.OrdinalIgnoreCase);
            if (at >= 0) convMessageId = conv[(at + tag.Length)..];
        }
        if (roomId.Length == 0) return null;

        string messageId = Str(s, "InternetMessageId");
        if (messageId.Length == 0 || !messageId.All(char.IsAsciiDigit)) messageId = convMessageId;
        if (messageId.Length == 0 || !messageId.All(char.IsAsciiDigit)) return null;

        string timeText = Str(s, "DateTimeSent");
        if (timeText.Length == 0) timeText = Str(s, "DateTimeReceived");
        if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            return null;

        string senderName = "", senderMail = "";
        if (s.TryGetProperty("From", out var fromEl) && fromEl.TryGetProperty("EmailAddress", out var addr))
        {
            senderName = Str(addr, "Name");
            senderMail = Str(addr, "Address");
        }

        string senderId = "", threadType = "";
        if (s.TryGetProperty("Extensions", out var ext) && ext.ValueKind == JsonValueKind.Object)
        {
            senderId = NormalizeOid(Str(ext, ExtFrom)) ?? "";
            threadType = Str(ext, ExtThreadType);
        }

        string snippet = Str(raw, "HitHighlightedSummary");
        if (snippet.Length == 0) snippet = Str(s, "Preview");

        bool mentioned = s.TryGetProperty("MentionsPreview", out var mp) && BoolOf(mp, "IsMentioned");
        string teamName = Str(s, "TeamName"), channelName = Str(s, "ChannelName");
        string kind = KindOfThread(roomId, threadType);

        var hit = new TeamsSearchHit
        {
            MessageId = messageId,
            TimeUtc = time.ToUniversalTime(),
            SenderId = senderId,
            SenderName = senderName,
            SenderMail = senderMail,
            Snippet = CleanSnippet(snippet),
            RoomId = roomId,
            RoomKind = kind,
            TeamName = teamName,
            ChannelName = channelName,
            ThreadRootMessageId = convMessageId.Length > 0 && convMessageId != messageId ? convMessageId : "",
            HasFiles = BoolOf(s, "HasAttachments"),
            IsRead = BoolOf(s, "IsRead"),
            IsMentioned = mentioned,
        };
        hit.RoomName = kind switch
        {
            "self" => "Notes to self",
            "channel" when teamName.Length > 0 && channelName.Length > 0 => $"{teamName} / {channelName}",
            "channel" => teamName.Length > 0 ? teamName : channelName,
            _ => "",
        };
        return hit;
    }

    /// <summary>Kind of a room from its id (and the thread type, when the service gave one).</summary>
    private string KindOfThread(string roomId, string threadType)
    {
        if (string.Equals(roomId, SelfChatId, StringComparison.OrdinalIgnoreCase)) return "self";
        if (roomId.Contains("@unq.gbl.spaces", StringComparison.OrdinalIgnoreCase))
        {
            string[]? pair = OneOnOneMembers(roomId);
            return pair != null && string.Equals(pair[0], pair[1], StringComparison.OrdinalIgnoreCase) ? "self" : "oneOnOne";
        }
        if (roomId.StartsWith("19:meeting_", StringComparison.OrdinalIgnoreCase)) return "meeting";
        if (roomId.EndsWith("@thread.tacv2", StringComparison.OrdinalIgnoreCase) ||
            threadType is "topic" or "space" or "sharedspace") return "channel";
        if (roomId.EndsWith("@thread.v2", StringComparison.OrdinalIgnoreCase) ||
            roomId.EndsWith("@thread.skype", StringComparison.OrdinalIgnoreCase) ||
            threadType == "chat") return "group";
        return "unknown";
    }

    /// <summary>"19:{oidA}_{oidB}@unq.gbl.spaces" -> [oidA, oidB]. Null if the id does not look like that.</summary>
    private static string[]? OneOnOneMembers(string roomId)
    {
        const string prefix = "19:";
        int at = roomId.IndexOf('@');
        if (!roomId.StartsWith(prefix, StringComparison.Ordinal) || at < 0) return null;
        string[] two = roomId[prefix.Length..at].Split('_');
        return two.Length == 2 && two[0].Length > 0 && two[1].Length > 0 ? two : null;
    }

    /// <summary>Removes the highlight tags the search service puts around the found words.</summary>
    private static string CleanSnippet(string s)
    {
        if (s.Length == 0) return "";
        s = Regex.Replace(s, @"<ddd\s*/>", "...", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "<[^>]+>", "");
        s = WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        s = Regex.Replace(s, @"[ \t]+", " ");
        s = Regex.Replace(s, @"\s*\n\s*", "\n");
        return s.Trim();
    }

    #endregion

    #region Room names for the hits

    /// <summary>
    /// Gives chat hits a readable room name. 1:1 chat = name of the other person (one directory lookup per person).
    /// Group / meeting chat = topic from the room list (loaded once). Channels already have "Team / Channel".
    /// </summary>
    private async Task FillRoomNamesAsync(List<TeamsSearchHit> hits)
    {
        // 1:1 chats: the other person.
        var needUsers = new List<string>();
        foreach (var h in hits.Where(x => x.RoomKind == "oneOnOne"))
        {
            string? other = OtherMember(h.RoomId);
            if (other != null && !_searchUserNames.ContainsKey(other) && !needUsers.Contains(other, StringComparer.OrdinalIgnoreCase))
                needUsers.Add(other);
        }
        if (needUsers.Count > 0)
        {
            var lookups = needUsers.Take(SearchMaxNameLookups).Select(async oid =>
            {
                try
                {
                    TeamsUser? u = await GetUserAsync(oid);
                    return (oid, name: u?.DisplayName ?? "");
                }
                catch (Exception ex)
                {
                    Log($"Search: could not look up user {oid} ({ex.Message}).");
                    return (oid, name: "");
                }
            }).ToList();
            foreach (var (oid, name) in await Task.WhenAll(lookups))
                _searchUserNames[oid] = name; // an empty name is cached too, so a failed lookup is not repeated
        }

        // Group / meeting chats: topic from the room list.
        if (hits.Any(x => x.RoomKind is "group" or "meeting" or "unknown")) await EnsureSearchRoomNamesAsync();

        foreach (var h in hits)
        {
            if (h.RoomName.Length > 0) continue;
            if (h.RoomKind == "oneOnOne")
            {
                string? other = OtherMember(h.RoomId);
                if (other != null && _searchUserNames.TryGetValue(other, out var n) && n.Length > 0) h.RoomName = n;
                else if (h.SenderId.Length > 0 && !string.Equals(h.SenderId, _objectId, StringComparison.OrdinalIgnoreCase)) h.RoomName = h.SenderName;
                else h.RoomName = other ?? "";
            }
            else if (_searchRoomNames != null && _searchRoomNames.TryGetValue(h.RoomId, out var rn) && rn.Length > 0)
            {
                h.RoomName = rn;
            }
        }
    }

    private string? OtherMember(string roomId)
    {
        string[]? pair = OneOnOneMembers(roomId);
        if (pair == null) return null;
        return string.Equals(pair[0], _objectId, StringComparison.OrdinalIgnoreCase) ? pair[1] : pair[0];
    }

    private async Task EnsureSearchRoomNamesAsync()
    {
        if (_searchRoomNamesTried) return;
        _searchRoomNamesTried = true;
        try
        {
            List<TeamsRoom> rooms = await ListRoomsAsync(500);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rooms)
                if (r.Name.Length > 0 && !r.Name.StartsWith("(", StringComparison.Ordinal)) map[r.Id] = r.Name;
            _searchRoomNames = map;
        }
        catch (Exception ex)
        {
            Log($"Search: could not load the room list for room names ({ex.Message}). Names of group chats stay empty.");
        }
    }

    #endregion
}
