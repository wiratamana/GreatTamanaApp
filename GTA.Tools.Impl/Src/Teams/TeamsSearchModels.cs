
namespace GTA.Tools.Impl.Teams;

/// <summary>
/// What to search for in Teams messages. Every filter is optional and all filters are combined with AND.
/// At least <see cref="Text"/> or one filter must be given.
/// </summary>
public sealed class TeamsSearchRequest
{
    /// <summary>
    /// Free text. Plain words are combined with AND ("budget report"). Quotes give an exact phrase ("\"budget report\""),
    /// OR / NOT work too. Japanese works. Can be empty when a filter is given.
    /// </summary>
    public string Text { get; set; } = "";

    /// <summary>Only this room (the 'room_id' of teams_fetch_room_id, e.g. "19:...@thread.v2").</summary>
    public string? RoomId { get; set; }

    /// <summary>"oneOnOne", "group", "meeting", "channel" or "self". Not case sensitive.</summary>
    public string? RoomKind { get; set; }

    /// <summary>Part of the room name (chat topic, name of the other person, "Team / Channel"). Not case sensitive.</summary>
    public string? RoomNameContains { get; set; }

    /// <summary>Part of the TEAM name (channel messages only). Not case sensitive.</summary>
    public string? TeamNameContains { get; set; }

    /// <summary>Part of the CHANNEL name (channel messages only). Not case sensitive.</summary>
    public string? ChannelNameContains { get; set; }

    /// <summary>Part of the sender's display name or mail address. Not case sensitive.</summary>
    public string? SenderContains { get; set; }

    /// <summary>Exact sender: AAD object id (GUID) or "8:orgid:{GUID}".</summary>
    public string? SenderUserId { get; set; }

    /// <summary>Only messages written by the signed-in user.</summary>
    public bool FromMeOnly { get; set; }

    /// <summary>Only messages sent at or after this time.</summary>
    public DateTimeOffset? FromUtc { get; set; }

    /// <summary>Only messages sent at or before this time.</summary>
    public DateTimeOffset? ToUtc { get; set; }

    /// <summary>true = only messages with a file, false = only messages without a file, null = both.</summary>
    public bool? HasFiles { get; set; }

    /// <summary>Only messages that are still unread in Teams.</summary>
    public bool UnreadOnly { get; set; }

    /// <summary>Only messages that @mention the signed-in user.</summary>
    public bool MentionedOnly { get; set; }

    /// <summary>Most hits to return.</summary>
    public int MaxResults { get; set; } = 20;

    /// <summary>Look up readable room names (extra calls). false = faster, names of chats can be empty.</summary>
    public bool ResolveRoomNames { get; set; } = true;
}

/// <summary>One found message. The text is the search snippet, not always the full message.</summary>
public sealed class TeamsSearchHit
{
    /// <summary>Message id (digits). Same id as in teams_read_messages.</summary>
    public string MessageId { get; set; } = "";

    public DateTimeOffset TimeUtc { get; set; }
    public string SenderId { get; set; } = "";
    public string SenderName { get; set; } = "";
    public string SenderMail { get; set; } = "";

    /// <summary>Part of the message around the found words (plain text, can start/end with "...").</summary>
    public string Snippet { get; set; } = "";

    /// <summary>Works as 'room_id' for teams_read_messages.</summary>
    public string RoomId { get; set; } = "";

    /// <summary>"self", "oneOnOne", "group", "meeting", "channel" or "unknown".</summary>
    public string RoomKind { get; set; } = "unknown";

    public string RoomName { get; set; } = "";
    public string TeamName { get; set; } = "";
    public string ChannelName { get; set; } = "";

    /// <summary>For a channel reply: id of the first message of the thread. Empty otherwise.</summary>
    public string ThreadRootMessageId { get; set; } = "";

    public bool HasFiles { get; set; }
    public bool IsRead { get; set; }
    public bool IsMentioned { get; set; }
}

/// <summary>Result of one search.</summary>
public sealed class TeamsSearchResult
{
    /// <summary>Newest first.</summary>
    public List<TeamsSearchHit> Hits { get; } = new();

    /// <summary>The query that was really sent to Teams (for debugging).</summary>
    public string Query { get; set; } = "";

    /// <summary>How many messages Teams says match the text part of the query (an estimate, before the client side filters).</summary>
    public int ServerTotal { get; set; }

    /// <summary>How many messages were read from Teams to find these hits.</summary>
    public int Scanned { get; set; }

    /// <summary>true = there may be more matches that were not returned (limit reached or scan limit reached).</summary>
    public bool MoreAvailable { get; set; }

    /// <summary>Short remark for the reader, for example why the list is cut. Empty when nothing to say.</summary>
    public string Note { get; set; } = "";
}
