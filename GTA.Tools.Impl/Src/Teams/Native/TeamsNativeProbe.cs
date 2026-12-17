using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace GTA.Tools.Impl.Teams.Native;

/// <summary>
/// Stage 1 + 2 of the native (no web view) Teams client, as a headless test:
///   1. tokens from the existing login   2. Trouter connect + register   3. create a "Meet now" meeting (nobody invited)
///   4. open the conversation (epconv)   5. join with an audio-only SDP offer   6. log every push for N seconds   7. leave.
/// NO MEDIA yet: the offer carries a random DTLS fingerprint, so the call can not carry sound. The goal is to see if the call service
/// accepts a join that did not come from the web client, and what it pushes back. Output: logs\native_probe_*.log (+ _pushes.log).
/// </summary>
public static class TeamsNativeProbe
{
    public static async Task<int> RunAsync(int waitSeconds, Action<string>? extraLog = null)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(dir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string logPath = Path.Combine(dir, $"native_probe_{stamp}.log");
        string pushPath = Path.Combine(dir, $"native_probe_{stamp}_pushes.log");
        var gate = new object();

        void Log(string s)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {s}";
            lock (gate) File.AppendAllText(logPath, line + "\n", Encoding.UTF8);
            extraLog?.Invoke(line);
        }

        string? leaveUrl = null;
        TeamsCallSignaling? call = null;
        TrouterClient? trouter = null;
        int exit = 1;
        try
        {
            Log("== native probe start ==");
            NativeTokens tokens = await TeamsNativeAuth.GetAsync();
            Log($"tokens ok: region={tokens.Region} partition={tokens.Partition} user={tokens.DisplayName} oid={tokens.ObjectId}");

            trouter = new TrouterClient(tokens, Log);
            trouter.Push += p =>
            {
                Log($"PUSH #{p.Id} {p.Method} {p.Name} ({p.Body.Length} chars)");
                lock (gate) File.AppendAllText(pushPath, $"=== {DateTime.Now:HH:mm:ss.fff} PUSH #{p.Id} {p.Method} {p.Url}\n{p.DecodedBody}\n\n", Encoding.UTF8);
            };
            await trouter.ConnectAsync();

            call = new TeamsCallSignaling(tokens, trouter, Log);
            trouter.PushResponder = call.RespondToPush;
            NativeMeeting meeting = await call.CreateMeetNowAsync("GTA native probe (nobody invited)");
            Log($"meeting created: thread={meeting.ThreadId} code={(meeting.MeetingCode.Length > 0 ? "yes" : "NO")} passcode={(meeting.Passcode.Length > 0 ? "yes" : "NO")}");

            File.WriteAllText(Path.Combine(dir, "native_probe_last_join_url.txt"), meeting.JoinUrl);

            // experiments (environment): PROBE_NODATA=1 = join from the link only (no meeting code / passcode), PROBE_SUFFIX=" [GTA]" = visible name suffix
            string? suffix = Environment.GetEnvironmentVariable("PROBE_SUFFIX");
            if (!string.IsNullOrEmpty(suffix)) call.DisplayNameSuffix = suffix;
            if (Environment.GetEnvironmentVariable("PROBE_NODATA") == "1")
            {
                NativeMeeting? fromLink = NativeMeeting.FromJoinLink(meeting.JoinUrl);
                if (fromLink == null) throw new InvalidOperationException("join link could not be parsed");
                meeting = fromLink;
                Log("PROBE_NODATA: joining from the link only (thread, organizer, tenant), no meeting code / passcode");
            }

            string controller = await call.OpenConversationAsync(meeting);
            Log("conversation controller: " + controller[..Math.Min(90, controller.Length)] + "…");

            string sdp = BuildAudioOnlyOffer();
            NativeJoinResult join = await call.JoinAsync(meeting, controller, sdp, new[] { "Audio" });
            Log($"JOIN answer: HTTP {join.Status}, {join.Body.Length} chars, leave link: {(join.LeaveUrl != null ? "yes" : "NO")}");
            lock (gate) File.AppendAllText(pushPath, $"=== JOIN RESPONSE HTTP {join.Status}\n{join.Body}\n\n", Encoding.UTF8);
            leaveUrl = join.LeaveUrl;

            Log($"waiting {waitSeconds} s for pushes ...");
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, waitSeconds)));

            // are we really in the roster? ask the call service directly
            try
            {
                using var jd = System.Text.Json.JsonDocument.Parse(join.Body);
                foreach (string link in new[] { "getAllParticipants", "searchParticipants" })
                {
                    if (!jd.RootElement.GetProperty("links").TryGetProperty(link, out var lu) || lu.GetString() is not { } u) continue;
                    (int st, string bd) = await call.GetAsync(u);
                    Log($"roster via {link}: HTTP {st} {(bd.Length > 700 ? bd[..700] + "…" : bd)}");
                }
            }
            catch (Exception ex) { Log("roster query failed: " + ex.Message); }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, waitSeconds - 8)));
            exit = join.Status is >= 200 and < 300 ? 0 : 2;
        }
        catch (Exception ex)
        {
            Log("FAILED: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { if (leaveUrl != null && call != null) await call.LeaveAsync(leaveUrl); } catch (Exception ex) { Log("leave failed: " + ex.Message); }
            if (trouter != null) await trouter.DisposeAsync();
            call?.Dispose();
            Log("== native probe end ==  log: " + logPath);
        }
        return exit;
    }

    /// <summary>Audio-only offer in the Teams flavour (copied from a real web-client offer). The fingerprint is RANDOM: no media possible yet.</summary>
    public static string BuildAudioOnlyOffer()
    {
        string ip = LocalIp();
        int port = Random.Shared.Next(50000, 64000);
        uint ssrc = (uint)Random.Shared.NextInt64(1_000_000_000, 4_000_000_000);
        string ufrag = Convert.ToBase64String(RandomNumberGenerator.GetBytes(3)).Replace('+', 'a').Replace('/', 'b').TrimEnd('=');
        string pwd = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'a').Replace('/', 'b').TrimEnd('=');
        string fp = string.Join(":", RandomNumberGenerator.GetBytes(32).Select(b => b.ToString("X2")));
        string stream = Guid.NewGuid().ToString(), track = Guid.NewGuid().ToString();
        string cname = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).TrimEnd('=');
        long sessionId = Random.Shared.NextInt64(1_000_000_000_000_000_000, 9_000_000_000_000_000_000);

        string[] lines =
        {
            "v=0",
            $"o=- {sessionId} 2 IN IP4 127.0.0.1",
            "s=-",
            "b=CT:4000",
            "t=0 0",
            "a=extmap-allow-mixed",
            "a=msid-semantic: WMS *",
            "a=group:BUNDLE 0",
            $"m=audio {port} RTP/SAVP 105 111 97 9 0 8 13 110 126",
            $"c=IN IP4 {ip}",
            "a=x-signaling-fb:* x-message app recv:dsh",
            $"a=x-ssrc-range:{ssrc}-{ssrc}",
            "a=rtpmap:105 CN/48000",
            "a=rtpmap:111 opus/48000/2",
            "a=rtpmap:97 RED/8000",
            "a=rtpmap:9 G722/8000",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:8 PCMA/8000",
            "a=rtpmap:13 CN/8000",
            "a=rtpmap:110 telephone-event/48000",
            "a=rtpmap:126 telephone-event/8000",
            "a=fmtp:111 minptime=10;useinbandfec=1",
            "a=fmtp:97 111/111",
            $"a=rtcp:{port}",
            "a=rtcp-fb:111 transport-cc",
            "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
            @"a=extmap:2 http:\\www.webrtc.org\experiments\rtp-hdrext\abs-send-time",
            @"a=extmap:3 http:\\www.ietf.org\id\draft-holmer-rmcat-transport-wide-cc-extensions-01",
            "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid",
            "a=setup:actpass",
            "a=mid:0",
            $"a=msid:{stream} {track}",
            "a=sendrecv",
            $"a=ice-ufrag:{ufrag}",
            $"a=ice-pwd:{pwd}",
            $"a=fingerprint:sha-256 {fp}",
            $"a=candidate:{Random.Shared.Next(100000000, 999999999)} 1 udp 2122260223 {ip} {port} typ host",
            "a=ice-options:trickle",
            $"a=ssrc:{ssrc} cname:{cname}",
            $"a=ssrc:{ssrc} msid:{stream} {track}",
            "a=rtcp-mux",
            "a=label:main-audio",
        };
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string LocalIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            s.Connect("8.8.8.8", 53);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return "10.0.0.2"; }
    }
}
