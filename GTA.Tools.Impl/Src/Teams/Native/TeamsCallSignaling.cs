using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GTA.Tools.Impl.Common;

namespace GTA.Tools.Impl.Teams.Native;

/// <summary>A Teams meeting we can join: the data the call service needs.</summary>
public sealed class NativeMeeting
{
    public string ThreadId { get; init; } = "";
    public string OrganizerId { get; init; } = "";
    public string TenantId { get; init; } = "";
    public string MeetingCode { get; init; } = "";
    public string Passcode { get; init; } = "";
    public string JoinUrl { get; init; } = "";

    /// <summary>
    /// Reads thread id, organizer and tenant from a normal join link
    /// (https://teams.microsoft.com/l/meetup-join/19%3ameeting_xxx%40thread.v2/0?context={"Tid":"..","Oid":".."}).
    /// Code and passcode stay empty. Returns null when the link is not of that kind.
    /// </summary>
    public static NativeMeeting? FromJoinLink(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u)) return null;
        const string marker = "/l/meetup-join/";
        int i = u.AbsolutePath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        string thread = Uri.UnescapeDataString(u.AbsolutePath[(i + marker.Length)..].Split('/')[0]);
        if (!thread.StartsWith("19:", StringComparison.Ordinal)) return null;

        string tid = "", oid = "";
        foreach (string kv in u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!kv.StartsWith("context=", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using JsonDocument d = JsonDocument.Parse(Uri.UnescapeDataString(kv[8..]));
                tid = d.RootElement.TryGetProperty("Tid", out JsonElement t) ? t.GetString() ?? "" : "";
                oid = d.RootElement.TryGetProperty("Oid", out JsonElement o) ? o.GetString() ?? "" : "";
            }
            catch { /* unreadable context */ }
        }
        return tid.Length > 0 && oid.Length > 0
            ? new NativeMeeting { ThreadId = thread, OrganizerId = oid, TenantId = tid, JoinUrl = url! }
            : null;
    }
}

/// <summary>Answer of the join request.</summary>
public sealed class NativeJoinResult
{
    public int Status { get; init; }
    public string Body { get; init; } = "";
    public string? LeaveUrl { get; init; }
    public string? ControllerUrl { get; init; }
}

/// <summary>
/// The HTTPS part of a Teams call (no media): create a "Meet now" meeting, open a conversation (epconv), join it with an SDP offer, leave.
/// Everything here is copied from what the Teams web client sends (see NATIVE.md). Bodies of epconv / join are gzip JSON.
/// </summary>
public sealed class TeamsCallSignaling : IDisposable
{
    private const string SkypeClient =
        "SkypeSpaces/1415/26113008715/os=windows; osVer=NT 10.0; deviceType=computer; browser=edgeChromium; browserVer=159.0.0.0/TsCallingVersion=2026.47.01.7/Ovb=7a5a649feca837efc1095cb3ee9555b57e9c988f";

    private readonly NativeTokens _t;
    private readonly TrouterClient _trouter;
    private readonly Action<string> _log;
    private readonly HttpClient _http;

    public string AgentId { get; } = Guid.NewGuid().ToString();
    public string EndpointId { get; } = Guid.NewGuid().ToString();
    public string ParticipantId { get; } = Guid.NewGuid().ToString();

    public TeamsCallSignaling(NativeTokens tokens, TrouterClient trouter, Action<string> log)
    {
        _t = tokens;
        _trouter = trouter;
        _log = log;
        _http = CorporateNet.CreateClient(new HttpClientHandler(), null);
    }

    #region Meet now

    /// <summary>Creates a "Meet now" meeting that only the signed-in user is in (nobody is invited or called).</summary>
    public async Task<NativeMeeting> CreateMeetNowAsync(string subject, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _t.MiddleTierBaseUrl + "/beta/me/calendarEvents/privateMeeting/schedulingService/create")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { meetingType = "MeetNow", isStreamEnabled = false, subject, unhideChatThread = true }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _t.SpacesToken);
        req.Headers.Add("x-ms-client-type", "web");
        req.Headers.Add("x-ms-client-version", "1415/26113008715");
        req.Headers.Add("x-ms-migration", "True");
        req.Headers.Add("x-ms-request-id", Guid.NewGuid().ToString());
        req.Headers.Add("x-ms-session-id", Guid.NewGuid().ToString());

        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        _log($"[call] create meet-now -> HTTP {(int)resp.StatusCode}");
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Create meeting failed: HTTP {(int)resp.StatusCode} {Cut(text)}");

        JsonElement v = JsonDocument.Parse(text).RootElement.GetProperty("value");
        string thread = v.GetProperty("groupContext").GetProperty("threadId").GetString() ?? "";
        string join = v.GetProperty("links").GetProperty("join").GetString() ?? "";
        string shortUrl = v.GetProperty("links").TryGetProperty("shortJoinUrl", out JsonElement s) ? s.GetString() ?? "" : "";

        // https://teams.microsoft.com/meet/474335014419268?p=IDKy9y7aquEMtGlGwD  ->  code + passcode
        string code = "", pass = "";
        if (Uri.TryCreate(shortUrl, UriKind.Absolute, out Uri? su))
        {
            code = su.Segments.Length > 0 ? su.Segments[^1].Trim('/') : "";
            foreach (string kv in su.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                if (kv.StartsWith("p=", StringComparison.Ordinal)) pass = Uri.UnescapeDataString(kv[2..]);
        }
        return new NativeMeeting { ThreadId = thread, OrganizerId = _t.ObjectId, TenantId = _t.TenantId, MeetingCode = code, Passcode = pass, JoinUrl = join };
    }

    #endregion

    #region Conversation + join

    private JsonObject ConversationRequest() => new()
    {
        ["subject"] = null,
        ["roster"] = new JsonObject { ["type"] = "Delta", ["rosterUpdate"] = _trouter.NewCallback(AgentId, "conversation/rosterUpdate") },
        ["properties"] = new JsonObject
        {
            ["allowConversationWithoutHost"] = true, ["enableGroupCallEventMessages"] = true,
            ["enableGroupCallUpgradeMessage"] = false, ["enableGroupCallMeetupGeneration"] = false,
        },
        ["links"] = new JsonObject
        {
            ["conversationEnd"] = _trouter.NewCallback(AgentId, "conversation/conversationEnd"),
            ["conversationUpdate"] = _trouter.NewCallback(AgentId, "conversation/conversationUpdate"),
            ["localParticipantUpdate"] = _trouter.NewCallback(AgentId, "conversation/localParticipantUpdate"),
            ["addParticipantSuccess"] = _trouter.NewCallback(AgentId, "conversation/addParticipantSuccess"),
            ["addParticipantFailure"] = _trouter.NewCallback(AgentId, "conversation/addParticipantFailure"),
            ["receiveMessage"] = _trouter.NewCallback(AgentId, "conversation/receiveMessage"),
        },
    };

    /// <summary>Added to our display name, so other people can see this is not a normal client (for example " [GTA text-only]").</summary>
    public string DisplayNameSuffix { get; set; } = "";

    private JsonObject From() => new()
    {
        ["id"] = "8:orgid:" + _t.ObjectId, ["displayName"] = _t.DisplayName + DisplayNameSuffix, ["endpointId"] = EndpointId,
        ["participantId"] = ParticipantId, ["languageId"] = "ja-jp",
    };

    /// <summary>Opens a conversation for a meeting thread. Returns the "conversationController" url that the join request goes to.</summary>
    public async Task<string> OpenConversationAsync(NativeMeeting m, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["conversationRequest"] = ConversationRequest(),
            ["groupContext"] = null,
            ["groupChat"] = new JsonObject { ["threadId"] = m.ThreadId, ["messageId"] = "0" },
            ["participants"] = new JsonObject { ["from"] = From() },
            ["capabilities"] = null,
            ["endpointCapabilities"] = 73463,
            ["clientEndpointCapabilities"] = 248477418,
            ["endpointMetadata"] = new JsonObject { ["holographicCapabilities"] = 3 },
            ["meetingInfo"] = new JsonObject { ["tenantId"] = m.TenantId, ["organizerId"] = m.OrganizerId },
            ["endpointState"] = new JsonObject
            {
                ["endpointStateSequenceNumber"] = 0,
                ["endpointProperties"] = new JsonObject { ["additionalEndpointProperties"] = new JsonObject { ["infoShownInReportMode"] = "FullInformation" } },
            },
        };
        (int status, string text) = await PostGzipAsync($"https://api-{_t.Region}.flightproxy.teams.microsoft.com/api/v2/epconv", body.ToJsonString(), ct);
        _log($"[call] epconv -> HTTP {status}");
        if (status is < 200 or >= 300) throw new InvalidOperationException($"epconv failed: HTTP {status} {Cut(text)}");
        return JsonDocument.Parse(text).RootElement.GetProperty("conversationController").GetString()
               ?? throw new InvalidOperationException("epconv answer has no conversationController");
    }

    /// <summary>Joins the meeting with an SDP offer ("sdp-ngc" = the Teams flavour). The answer comes later through Trouter.</summary>
    public async Task<NativeJoinResult> JoinAsync(NativeMeeting m, string controllerUrl, string sdpOffer, string[] modalities, CancellationToken ct = default)
    {
        var from = From();
        var body = new JsonObject
        {
            ["conversationRequest"] = ConversationRequest(),
            ["contentSharing"] = null,
            ["participants"] = new JsonObject { ["from"] = From(), ["to"] = new JsonArray() },
            ["capabilities"] = null,
            ["endpointCapabilities"] = 73463,
            ["clientEndpointCapabilities"] = 248477418,
            ["endpointMetadata"] = new JsonObject { ["holographicCapabilities"] = 3 },
            ["groupContext"] = null,
            ["groupChat"] = new JsonObject { ["threadId"] = m.ThreadId, ["messageId"] = "0" },
            ["meetingInfo"] = new JsonObject { ["organizerId"] = m.OrganizerId, ["tenantId"] = m.TenantId },
            ["meetingData"] = m.MeetingCode.Length > 0 ? new JsonObject { ["meetingCode"] = m.MeetingCode, ["passcode"] = m.Passcode } : null,
            ["endpointState"] = new JsonObject
            {
                ["endpointStateSequenceNumber"] = 0,
                ["endpointProperties"] = new JsonObject
                {
                    ["preheatProperties"] = 1,
                    ["additionalEndpointProperties"] = new JsonObject { ["infoShownInReportMode"] = "FullInformation" },
                },
            },
            ["callInvitation"] = new JsonObject
            {
                ["callModalities"] = new JsonArray(modalities.Select(x => (JsonNode)x).ToArray()),
                ["replaces"] = null, ["transferor"] = null, ["clientTransferContext"] = null, ["customContext"] = null,
                ["links"] = new JsonObject
                {
                    ["progress"] = _trouter.NewCallback(AgentId, "call/progress"),
                    ["mediaAnswer"] = _trouter.NewCallback(AgentId, "call/mediaAnswer"),
                    ["acceptance"] = _trouter.NewCallback(AgentId, "call/acceptance"),
                    ["redirection"] = _trouter.NewCallback(AgentId, "call/redirection"),
                    ["end"] = _trouter.NewCallback(AgentId, "call/end"),
                },
                ["clientContentForMediaController"] = new JsonObject
                {
                    ["controlVideoStreaming"] = _trouter.NewCallback(AgentId, "call/controlVideoStreaming"),
                    ["csrcInfo"] = _trouter.NewCallback(AgentId, "call/csrcInfo"),
                },
                ["pstnContent"] = new JsonObject { ["emergencyCallCountry"] = "", ["platformName"] = SkypeClient, ["publicApiCall"] = false },
                ["emergencyContent"] = null,
                ["mediaContent"] = new JsonObject
                {
                    ["blob"] = sdpOffer,
                    ["contentType"] = "application/sdp-ngc-1.0",
                    ["clientLocation"] = "JP",
                    ["mediaDescriptions"] = new JsonObject
                    {
                        ["descriptions"] = new JsonArray(),
                        ["requestId"] = 1,
                    },
                    ["applyChannelParameters"] = new JsonObject
                    {
                        ["multiChannelParameter"] = new JsonObject
                        {
                            ["mids"] = new JsonArray("*"),
                            ["mediaParameter"] = "{\"sendSideBWSeed\":{\"seedValueBitsPerSec\":600000}}",
                        },
                    },
                    ["mediaLegId"] = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                },
                ["voicemailSettings"] = new JsonObject(),
                ["locationContent"] = null, ["networkContent"] = null, ["areaContent"] = null,
            },
            ["participantPropertyBag"] = new JsonObject
            {
                ["aiVoiceConsent"] = new JsonObject { ["value"] = new JsonObject { ["aiVoiceConsentValue"] = "0" }, ["sequenceNumber"] = 0 },
            },
        };
        _ = from;

        (int status, string text) = await PostGzipAsync(controllerUrl, body.ToJsonString(), ct);
        _log($"[call] join -> HTTP {status}");
        string? leave = null;
        try { leave = JsonDocument.Parse(text).RootElement.GetProperty("links").GetProperty("leave").GetString(); } catch { /* not json */ }
        return new NativeJoinResult { Status = status, Body = text, LeaveUrl = leave, ControllerUrl = controllerUrl };
    }

    /// <summary>
    /// Answers the pushes that need a body. "call/acceptance" -> the call acknowledgement with our new callback links
    /// (copied from the web client). Hook it up with <c>trouter.PushResponder = call.RespondToPush;</c>
    /// </summary>
    public TrouterAnswer? RespondToPush(TrouterPush p)
    {
        if (!p.Name.StartsWith("call/acceptance", StringComparison.Ordinal)) return null;
        var body = new JsonObject
        {
            ["callAcceptanceAcknowledgement"] = new JsonObject
            {
                ["links"] = new JsonObject
                {
                    ["mediaRenegotiation"] = _trouter.NewCallback(AgentId, "call/mediaRenegotiation"),
                    ["transfer"] = _trouter.NewCallback(AgentId, "call/transfer"),
                    ["replacement"] = _trouter.NewCallback(AgentId, "call/replacement"),
                    ["balanceUpdate"] = _trouter.NewCallback(AgentId, "call/balanceUpdate"),
                    ["retargetCompletion"] = _trouter.NewCallback(AgentId, "call/retargetCompletion"),
                    ["controlVideoStreaming"] = _trouter.NewCallback(AgentId, "call/controlVideoStreaming"),
                    ["updateMediaDescriptions"] = _trouter.NewCallback(AgentId, "call/updateMediaDescriptions").TrimEnd('/'),
                },
            },
        };
        _log("[call] acceptance acknowledged");
        return new TrouterAnswer { Status = 200, Body = body.ToJsonString() };
    }

    /// <summary>GET on one of the call service links (for example links.getAllParticipants). Returns status + body text.</summary>
    public async Task<(int Status, string Body)> GetAsync(string url, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _t.ChatToken);
        req.Headers.Add("MS-Teams-Partition", _t.Partition);
        req.Headers.Add("MS-Teams-Region", _t.Region);
        req.Headers.Add("MS-Teams-Ring", "general");
        req.Headers.Add("X-MS-Migration", "True");
        req.Headers.Add("X-Microsoft-Skype-Chain-ID", Guid.NewGuid().ToString());
        req.Headers.Add("X-Microsoft-Skype-Client", SkypeClient);
        req.Headers.Add("X-Microsoft-Skype-Message-ID", Guid.NewGuid().ToString());
        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Leaves the conversation. Body (plain JSON, NOT gzip) copied from the web client.</summary>
    public async Task LeaveAsync(string leaveUrl, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["participants"] = new JsonObject { ["from"] = From() },
            ["conversationTransactionEnd"] = new JsonObject { ["reason"] = "noError", ["code"] = 0, ["phrase"] = "ConversationEndNoModalityConnected" },
            ["callTransactionEnd"] = new JsonObject
            {
                ["code"] = 0, ["subCode"] = 0, ["phrase"] = "CallEndReasonLocalUserInitiated",
                ["resultCategories"] = new JsonArray("Success"),
            },
        };
        (int status, string text) = await PostPlainAsync(leaveUrl, body.ToJsonString(), ct);
        _log($"[call] leave -> HTTP {status} {Cut(text)}");
    }

    #endregion

    private Task<(int, string)> PostGzipAsync(string url, string json, CancellationToken ct) => PostAsync(url, json, true, ct);

    private Task<(int, string)> PostPlainAsync(string url, string json, CancellationToken ct) => PostAsync(url, json, false, ct);

    private async Task<(int, string)> PostAsync(string url, string json, bool gzip, CancellationToken ct)
    {
        HttpContent content;
        if (gzip)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
                gz.Write(Encoding.UTF8.GetBytes(json));
            var bytes = new ByteArrayContent(ms.ToArray());
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            bytes.Headers.ContentEncoding.Add("gzip");
            content = bytes;
        }
        else
        {
            content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _t.ChatToken);
        req.Headers.Add("MS-Teams-Partition", _t.Partition);
        req.Headers.Add("MS-Teams-Region", _t.Region);
        req.Headers.Add("MS-Teams-Ring", "general");
        req.Headers.Add("X-MS-Migration", "True");
        req.Headers.Add("X-Microsoft-Skype-Chain-ID", Guid.NewGuid().ToString());
        req.Headers.Add("X-Microsoft-Skype-Client", SkypeClient);
        req.Headers.Add("X-Microsoft-Skype-Message-ID", Guid.NewGuid().ToString());

        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    private static string Cut(string s) => s.Length > 400 ? s[..400] + "…" : s;

    public void Dispose() => _http.Dispose();
}
