using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using GTA.Core;
using Microsoft.Web.WebView2.Core;

namespace GTA.App.Teams;

// Meeting diagnostics. See INFO.md in this folder.
//
// Per meeting a folder  logs\meeting\<yyyyMMdd_HHmmss>\  is written:
//   report.txt   short summary, rewritten every 10 s (READ THIS FIRST): codecs, bytes, resolution, candidate pair, renegotiations ...
//   net.log      every request (host + path, no query), web socket frames (cut + token-free), WebRTC events and statistics
//   signal.log   full call-control requests / responses of the Teams call API (gzip bodies decoded). Contains SDP.
// Everything is local. Tokens are removed; meeting code / passcode / ICE credentials / DTLS fingerprints are removed from signal.log.
// Switch: the small "Log" box in the meeting window (default ON for now). Command line --meeting-net-log forces it on.
internal sealed partial class MeetingWindow
{
    private static string DiagOffFlag => Path.Combine(DataDir, "diagnostics_off.flag");

    private static bool DiagnosticsEnabled
    {
        get
        {
            try
            {
                if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--meeting-net-log", StringComparison.OrdinalIgnoreCase))) return true;
                return !File.Exists(DiagOffFlag);
            }
            catch { return true; }
        }
    }

    private static void SetDiagnosticsEnabled(bool on)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            if (on) { if (File.Exists(DiagOffFlag)) File.Delete(DiagOffFlag); }
            else File.WriteAllText(DiagOffFlag, "diagnostics off");
        }
        catch { /* ignore */ }
    }

    private static string LogRoot => Path.Combine(AppContext.BaseDirectory, "logs", "meeting");

    private string? _diagDir;
    private DateTime _diagStart;
    private DispatcherTimer? _reportTimer;
    private readonly object _diagLock = new();
    private readonly DiagAggregate _agg = new();

    /// <summary>The small "Log" box and the "Logs" button for the top bar.</summary>
    private Control BuildDiagControls()
    {
        var box = new CheckBox
        {
            Content = "Log",
            IsChecked = DiagnosticsEnabled,
            FontSize = 12,
            Foreground = TeamsTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(box, "Write diagnostics of the meeting to logs\\meeting\\. A change applies from the next meeting.");
        box.IsCheckedChanged += (_, _) => SetDiagnosticsEnabled(box.IsChecked == true);

        var folder = TeamsTheme.SecondaryButton("Logs", 12);
        ToolTip.SetTip(folder, "Open the folder with the meeting logs");
        folder.Click += (_, _) =>
        {
            try
            {
                string path = _diagDir ?? LogRoot;
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { /* ignore */ }
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(box);
        panel.Children.Add(folder);
        return panel;
    }

    #region Page hooks (injected into every page and frame before it runs)

    private const string PageHookScript = @"
(function(){
  if (window.__gtaDiag) return; window.__gtaDiag = true;
  function post(t){ try { window.chrome.webview.postMessage('rtc|' + location.host + '|' + t); } catch(e) {} }

  // --- camera / screen requests ---
  try {
    var md = navigator.mediaDevices;
    ['getUserMedia','getDisplayMedia'].forEach(function(n){
      if (!md || !md[n]) return;
      var o = md[n].bind(md);
      md[n] = function(c){ try { post('media ' + n + ' constraints=' + JSON.stringify(c)); } catch(e) {} return o(c); };
    });
  } catch(e) {}

  var Orig = window.RTCPeerConnection || window.webkitRTCPeerConnection;
  if (!Orig) return;
  function clean(sdp){
    return (sdp||'').split(/\r?\n/).filter(function(l){
      return /^(m=|c=|a=rtpmap|a=fmtp|a=candidate|a=extmap|a=setup|a=sendrecv|a=recvonly|a=sendonly|a=inactive|a=rtcp-mux|a=ssrc-group|a=group|a=simulcast|a=rid|a=x-)/.test(l);
    }).join('\n');
  }
  var n = 0;
  function Wrapped(cfg, c){
    var pc = new Orig(cfg, c); var id = ++n;
    var ice = []; try { (cfg && cfg.iceServers || []).forEach(function(s){ ice = ice.concat(s.urls); }); } catch(e) {}
    post('#' + id + ' new iceServers=' + JSON.stringify(ice) + ' policy=' + (cfg && cfg.iceTransportPolicy));
    ['setLocalDescription','setRemoteDescription'].forEach(function(m){
      var o = pc[m].bind(pc);
      pc[m] = function(d){ try { post('#' + id + ' ' + m + ' ' + (d && d.type) + '\n' + clean(d && d.sdp)); } catch(e) {} return o.apply(null, arguments); };
    });
    try {
      var cdc = pc.createDataChannel.bind(pc);
      pc.createDataChannel = function(label, opt){
        var ch = cdc(label, opt); post('#' + id + ' datachannel created label=' + label);
        var cnt = 0, bytes = 0;
        ch.addEventListener('message', function(e){ cnt++; try { bytes += (e.data && (e.data.length || e.data.byteLength)) || 0; } catch(x) {} if (cnt <= 3 || cnt % 200 === 0) post('#' + id + ' datachannel ' + label + ' messages=' + cnt + ' bytes=' + bytes); });
        return ch;
      };
    } catch(e) {}
    pc.addEventListener('datachannel', function(e){ post('#' + id + ' datachannel received label=' + (e.channel && e.channel.label)); });
    pc.addEventListener('track', function(e){ post('#' + id + ' track kind=' + (e.track && e.track.kind) + ' mid=' + (e.transceiver && e.transceiver.mid)); });
    pc.addEventListener('iceconnectionstatechange', function(){ post('#' + id + ' iceConnectionState=' + pc.iceConnectionState); });
    pc.addEventListener('connectionstatechange', function(){ post('#' + id + ' connectionState=' + pc.connectionState); });
    var t = setInterval(async function(){
      if (pc.connectionState === 'closed') { clearInterval(t); return; }
      try {
        var st = await pc.getStats(); var out = [];
        st.forEach(function(r){
          if (r.type === 'candidate-pair' && r.nominated) out.push('pair state=' + r.state + ' local=' + r.localCandidateId + ' remote=' + r.remoteCandidateId + ' rtt=' + r.currentRoundTripTime + ' sent=' + r.bytesSent + ' recv=' + r.bytesReceived);
          if (r.type === 'local-candidate' || r.type === 'remote-candidate') out.push('cand ' + r.id + ' ' + r.type + ' ' + r.protocol + ' ' + r.candidateType + ' ' + (r.address || r.ip) + ':' + r.port + ' relayProtocol=' + (r.relayProtocol || ''));
          if (r.type === 'inbound-rtp') out.push('in ' + r.kind + ' ssrc=' + r.ssrc + ' codec=' + r.codecId + ' bytes=' + r.bytesReceived + ' packets=' + r.packetsReceived + ' lost=' + r.packetsLost + ' jitter=' + r.jitter + (r.kind === 'video' ? ' res=' + (r.frameWidth || 0) + 'x' + (r.frameHeight || 0) + ' fps=' + (r.framesPerSecond || 0) + ' decoded=' + (r.framesDecoded || 0) + ' decoder=' + (r.decoderImplementation || '') : ''));
          if (r.type === 'outbound-rtp') out.push('out ' + r.kind + ' ssrc=' + r.ssrc + ' codec=' + r.codecId + ' bytes=' + r.bytesSent + ' packets=' + r.packetsSent + (r.kind === 'video' ? ' res=' + (r.frameWidth || 0) + 'x' + (r.frameHeight || 0) + ' fps=' + (r.framesPerSecond || 0) + ' encoded=' + (r.framesEncoded || 0) + ' limit=' + (r.qualityLimitationReason || '') + ' encoder=' + (r.encoderImplementation || '') + ' rid=' + (r.rid || '') : ''));
          if (r.type === 'codec') out.push('codec ' + r.id + ' ' + r.mimeType);
          if (r.type === 'transport') out.push('transport dtls=' + r.dtlsState + ' srtpCipher=' + r.srtpCipher + ' tls=' + r.tlsVersion);
        });
        post('#' + id + ' stats\n' + out.join('\n'));
      } catch(e) {}
    }, 10000);
    return pc;
  }
  Wrapped.prototype = Orig.prototype;
  window.RTCPeerConnection = Wrapped;
  if (window.webkitRTCPeerConnection) window.webkitRTCPeerConnection = Wrapped;
})();";

    #endregion

    private void StartDiagnostics(CoreWebView2 web)
    {
        try
        {
            _diagStart = DateTime.Now;
            _diagDir = Path.Combine(LogRoot, _diagStart.ToString("yyyyMMdd_HHmmss"));
            Directory.CreateDirectory(_diagDir);
            PruneOldLogs();

            NetLog($"=== diagnostics start {_diagStart:yyyy-MM-dd HH:mm:ss} | WebView2 {SafeVersion()} | {Environment.OSVersion} ===");
            SessionFileLogger.Log("[MEETING] diagnostics folder: " + _diagDir);

            web.WebMessageReceived += (_, e) =>
            {
                try { OnPageMessage(e.TryGetWebMessageAsString()); } catch { /* not a string */ }
            };
            _ = web.AddScriptToExecuteOnDocumentCreatedAsync(PageHookScript);
            _ = web.CallDevToolsProtocolMethodAsync("Network.enable", "{}");

            Listen(web, "Network.requestWillBeSent", j =>
            {
                string url = StripQuery(JStr(j, "request", "url"));
                string method = JStr(j, "request", "method");
                if (url.Contains("flightproxy", StringComparison.OrdinalIgnoreCase) && method != "OPTIONS" && !url.Contains("/subscribe/"))
                    _agg.ApiCall(url);
                return $"REQ {method} [{JStr(j, "type")}] {url}";
            });
            Listen(web, "Network.webSocketCreated", j =>
            {
                SignalLog($"=== {DateTime.Now:HH:mm:ss.fff} WS OPEN {JStr(j, "url")}\n");
                return "WS OPEN " + StripQuery(JStr(j, "url"));
            });
            Listen(web, "Network.webSocketFrameSent", j => { string d = JStr(j, "response", "payloadData"); _agg.WsFrame(true, d); SignalFrame(true, d); return "WS SEND " + Frame(j); });
            Listen(web, "Network.webSocketFrameReceived", j => { string d = JStr(j, "response", "payloadData"); _agg.WsFrame(false, d); SignalFrame(false, d); return "WS RECV " + Frame(j); });
            Listen(web, "Network.webSocketClosed", _ => "WS CLOSED");

            StartSignalCapture(web);

            _reportTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _reportTimer.Tick += (_, _) => WriteReport(false);
            _reportTimer.Start();
            Closed += (_, _) =>
            {
                _reportTimer?.Stop();
                WriteReport(true);
            };
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log("[MEETING] diagnostics setup failed: " + ex.Message);
        }
    }

    private static string SafeVersion()
    {
        try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); } catch { return "?"; }
    }

    /// <summary>Keeps the 20 newest meeting log folders.</summary>
    private static void PruneOldLogs()
    {
        try
        {
            foreach (string old in Directory.GetDirectories(LogRoot).OrderByDescending(d => d).Skip(20))
                Directory.Delete(old, true);
        }
        catch { /* ignore */ }
    }

    #region Call-control capture (signal.log)

    private void StartSignalCapture(CoreWebView2 web)
    {
        var tracked = new Dictionary<string, string>();
        web.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent").DevToolsProtocolEventReceived += (_, e) =>
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                JsonElement j = doc.RootElement;
                string url = JStr(j, "request", "url");
                string method = JStr(j, "request", "method");
                if (!IsSignalUrl(url) || method == "OPTIONS") return;
                string id = JStr(j, "requestId");
                tracked[id] = method + " " + StripQuery(url);

                var sb = new StringBuilder();
                sb.AppendLine($"=== {DateTime.Now:HH:mm:ss.fff} REQUEST {method} {url}");
                if (j.TryGetProperty("request", out JsonElement req))
                {
                    if (req.TryGetProperty("headers", out JsonElement hs))
                        foreach (JsonProperty h in hs.EnumerateObject())
                        {
                            if (Regex.IsMatch(h.Name, "^(sec-|user-agent|referer)", RegexOptions.IgnoreCase)) continue;
                            string v = h.Value.ToString();
                            bool secret = Regex.IsMatch(h.Name, "auth|token|cookie", RegexOptions.IgnoreCase);
                            sb.AppendLine($"  {h.Name}: {(secret ? DescribeSecret(v) : v)}");
                        }
                    string body = ReadBody(req);
                    sb.AppendLine("  BODY: " + body);
                    bool hasPost = req.TryGetProperty("hasPostData", out JsonElement hp) && hp.ValueKind == JsonValueKind.True;
                    if (body.Length == 0 && hasPost) _ = LateBodyAsync(web, id, method, url);
                }
                SignalLog(sb.ToString());
            }
            catch { /* ignore */ }
        };
        web.GetDevToolsProtocolEventReceiver("Network.loadingFinished").DevToolsProtocolEventReceived += async (_, e) =>
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                string id = JStr(doc.RootElement, "requestId");
                if (!tracked.TryGetValue(id, out string? what)) return;
                string body = await web.CallDevToolsProtocolMethodAsync("Network.getResponseBody", $"{{\"requestId\":\"{id}\"}}");
                using JsonDocument b = JsonDocument.Parse(body);
                SignalLog($"=== {DateTime.Now:HH:mm:ss.fff} RESPONSE to {what}\n  BODY: {JStr(b.RootElement, "body")}\n");
            }
            catch (Exception ex) { SignalLog("=== response body not readable: " + ex.Message); }
        };
    }

    /// <summary>Some bodies (Blob / stream uploads) are not in the event. They are asked for separately.</summary>
    private async Task LateBodyAsync(CoreWebView2 web, string id, string method, string url)
    {
        try
        {
            string r = await web.CallDevToolsProtocolMethodAsync("Network.getRequestPostData", $"{{\"requestId\":\"{id}\"}}");
            using JsonDocument d = JsonDocument.Parse(r);
            string text = JStr(d.RootElement, "postData");
            if (JStr(d.RootElement, "base64Encoded") == "True")
            {
                byte[] raw = Convert.FromBase64String(text);
                text = raw.Length > 2 && raw[0] == 0x1f && raw[1] == 0x8b
                    ? new StreamReader(new System.IO.Compression.GZipStream(new MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress), Encoding.UTF8).ReadToEnd()
                    : Encoding.UTF8.GetString(raw);
            }
            SignalLog($"=== {DateTime.Now:HH:mm:ss.fff} REQUEST BODY (late) of {method} {StripQuery(url)}\n  BODY: {text}\n");
        }
        catch (Exception ex)
        {
            SignalLog($"=== request body not readable ({method} {StripQuery(url)}): {ex.Message}");
        }
    }

    /// <summary>Which requests are written to signal.log: the call API, Trouter, the registrar, the meeting-resolve / scheduling API.</summary>
    private static bool IsSignalUrl(string url)
        => url.Contains("flightproxy", StringComparison.OrdinalIgnoreCase) ||
           url.Contains("trouter", StringComparison.OrdinalIgnoreCase) ||
           url.Contains("/registrar/", StringComparison.OrdinalIgnoreCase) ||
           url.Contains("/api/authsvc/", StringComparison.OrdinalIgnoreCase) ||
           Regex.IsMatch(url, "/api/mt/[^?]*(meeting|calendarEvents|schedulingService|call|trap/tokens|conv)", RegexOptions.IgnoreCase) ||
           url.Contains("/trap/tokens", StringComparison.OrdinalIgnoreCase);

    /// <summary>Full Trouter frames (push messages) go to signal.log too. Pings are skipped.</summary>
    private void SignalFrame(bool sent, string payload)
    {
        if (payload.Length < 30 || payload.Contains("\"name\":\"ping\"") || payload.Contains("[\"pong\"]")) return;
        SignalLog($"=== {DateTime.Now:HH:mm:ss.fff} TROUTER {(sent ? "SEND" : "RECV")} ({payload.Length} chars)\n  {(payload.Length > 30000 ? payload[..30000] + "…" : payload)}\n");
    }

    /// <summary>Request body as text. The call API sends gzip: it is decompressed here.</summary>
    private static string ReadBody(JsonElement req)
    {
        string text = JStr(req, "postData");
        if (req.TryGetProperty("postDataEntries", out JsonElement entries) && entries.ValueKind == JsonValueKind.Array)
        {
            using var ms = new MemoryStream();
            foreach (JsonElement en in entries.EnumerateArray())
            {
                string b64 = JStr(en, "bytes");
                if (b64.Length > 0) ms.Write(Convert.FromBase64String(b64));
            }
            byte[] raw = ms.ToArray();
            if (raw.Length > 2 && raw[0] == 0x1f && raw[1] == 0x8b)
            {
                using var gz = new System.IO.Compression.GZipStream(new MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress);
                using var rd = new StreamReader(gz, Encoding.UTF8);
                return "(gzip, decoded) " + rd.ReadToEnd();
            }
            if (raw.Length > 0) return Encoding.UTF8.GetString(raw);
        }
        return text;
    }

    #endregion

    #region Messages from the page hooks

    private void OnPageMessage(string? msg)
    {
        if (string.IsNullOrEmpty(msg)) return;
        NetLog(msg);
        if (!msg.StartsWith("rtc|", StringComparison.Ordinal)) return;
        string[] parts = msg.Split('|', 3);
        if (parts.Length == 3) _agg.Rtc(parts[2]);
    }

    #endregion

    #region Report

    private void WriteReport(bool final)
    {
        if (_diagDir == null) return;
        try
        {
            string text = _agg.Build(_diagStart, DateTime.Now, SafeVersion(), final);
            lock (_diagLock) File.WriteAllText(Path.Combine(_diagDir, "report.txt"), text, Encoding.UTF8);
        }
        catch { /* ignore */ }
    }

    #endregion

    #region Log helpers

    private void Listen(CoreWebView2 web, string name, Func<JsonElement, string> format)
    {
        web.GetDevToolsProtocolEventReceiver(name).DevToolsProtocolEventReceived += (_, e) =>
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                NetLog(format(doc.RootElement));
            }
            catch { /* ignore one bad event */ }
        };
    }

    private static string Frame(JsonElement j)
    {
        string data = JStr(j, "response", "payloadData");
        return $"({data.Length} chars) " + (data.Length > 400 ? data[..400] + "…" : data);
    }

    private static string JStr(JsonElement j, params string[] path)
    {
        JsonElement cur = j;
        foreach (string p in path)
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(p, out cur)) return "";
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() ?? "" : cur.ToString();
    }

    private static string StripQuery(string url)
    {
        int q = url.IndexOfAny(new[] { '?', '#' });
        return q >= 0 ? url[..q] : url;
    }

    /// <summary>For a Bearer JWT: shows only who it is for (aud / scp / appid / ver), never the token itself.</summary>
    private static string DescribeSecret(string v)
    {
        try
        {
            string token = v.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? v[7..] : v;
            string[] parts = token.Split('.');
            if (parts.Length >= 2 && token.StartsWith("eyJ"))
            {
                string p = parts[1].Replace('-', '+').Replace('_', '/');
                p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
                using JsonDocument d = JsonDocument.Parse(Convert.FromBase64String(p));
                string Get(string n) => d.RootElement.TryGetProperty(n, out JsonElement e) ? e.ToString() : "";
                return $"<JWT aud={Get("aud")} scp={Get("scp")} appid={Get("appid")} ver={Get("ver")}>";
            }
        }
        catch { /* fall through */ }
        return v.Length > 18 ? v[..18] + "…<masked>" : "<masked>";
    }

    private static readonly Regex NetSecret = new(
        @"eyJ[\w\-\.]{10,}|(?i)(token|password|skypetoken)""?\s*[:=]\s*""?[\w\-\.]{8,}", RegexOptions.Compiled);

    private static readonly Regex SignalSecret = new(
        @"eyJ[\w\-\.]{20,}|(?<=a=ice-(?:pwd|ufrag):)[^\\""\s]+|(?<=a=fingerprint:)[^\\""]+|(?<=""(?:passcode|meetingCode)"":"")[^""]+",
        RegexOptions.Compiled);

    private void NetLog(string line)
    {
        if (_diagDir == null) return;
        try
        {
            line = NetSecret.Replace(line, "<secret>");
            lock (_diagLock)
                File.AppendAllText(Path.Combine(_diagDir, "net.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {line}\n", Encoding.UTF8);
        }
        catch { /* logging must never break the meeting */ }
    }

    private void SignalLog(string text)
    {
        if (_diagDir == null) return;
        try
        {
            // tokens: show who they are for (aud / scp), never the token itself
            text = Regex.Replace(text, @"eyJ[\w\-\.]{20,}", m => DescribeSecret(m.Value));
            text = SignalSecret.Replace(text, "<removed>");
            lock (_diagLock)
                File.AppendAllText(Path.Combine(_diagDir, "signal.log"), text + "\n", Encoding.UTF8);
        }
        catch { /* ignore */ }
    }

    #endregion
}

/// <summary>Collects the numbers for report.txt from the WebRTC statistics lines and other events.</summary>
internal sealed class DiagAggregate
{
    private readonly object _lock = new();
    private int _offers, _answers, _peerConnections;
    private string _iceState = "", _connState = "", _transport = "", _pair = "";
    private readonly Dictionary<string, long> _maxBytes = new();
    private readonly Dictionary<string, string> _lastVideo = new();
    private readonly HashSet<string> _codecs = new(), _resolutions = new(), _apiCalls = new(), _wsEvents = new(), _media = new(), _channels = new(), _tracks = new();
    private readonly Dictionary<string, string> _cands = new();
    private int _wsSent, _wsRecv, _snapshots;
    private string _lastOfferSummary = "";
    private double _maxFps;
    private long _maxInVideoLost;

    public void ApiCall(string url)
    {
        int cut = url.LastIndexOf('/');
        string name = cut >= 0 ? url[(cut + 1)..] : url;
        if (name.Length == 0 || name.Length > 40) name = "(controller)";
        lock (_lock) _apiCalls.Add(name);
    }

    public void WsFrame(bool sent, string payload)
    {
        lock (_lock)
        {
            if (sent) _wsSent++; else _wsRecv++;
            Match m = Regex.Match(payload.Length > 600 ? payload[..600] : payload, "\"name\"\\s*:\\s*\"([\\w\\.\\-]+)\"");
            if (m.Success) _wsEvents.Add(m.Groups[1].Value);
        }
    }

    public void Rtc(string text)
    {
        lock (_lock)
        {
            string first = text.Split('\n', 2)[0];
            if (first.StartsWith("media ")) { _media.Add(first.Length > 160 ? first[..160] : first); return; }
            if (first.Contains(" new ")) { _peerConnections++; return; }
            if (first.Contains("iceConnectionState=")) { _iceState = first[(first.IndexOf('#'))..]; return; }
            if (first.Contains("connectionState=") && !first.Contains("iceConnectionState")) { _connState = first[(first.IndexOf('#'))..]; return; }
            if (first.Contains("datachannel")) { _channels.Add(first.Length > 120 ? first[..120] : first); return; }
            if (first.Contains(" track kind=")) { _tracks.Add(first[(first.IndexOf(' ') + 1)..]); return; }
            if (first.Contains(" setLocalDescription offer")) { _offers++; _lastOfferSummary = Summarize(text); return; }
            if (first.Contains(" setRemoteDescription answer")) { _answers++; return; }
            if (first.Contains(" stats")) Stats(text);
        }
    }

    private static string Summarize(string sdp)
    {
        int audio = 0, video = 0;
        var dirs = new Dictionary<string, int>();
        foreach (string l in sdp.Split('\n'))
        {
            if (l.StartsWith("m=audio")) audio++;
            else if (l.StartsWith("m=video")) video++;
            else if (l is "a=sendrecv" or "a=recvonly" or "a=sendonly" or "a=inactive") dirs[l[2..]] = dirs.GetValueOrDefault(l[2..]) + 1;
        }
        return $"{audio} audio + {video} video sections; " + string.Join(", ", dirs.Select(k => $"{k.Key}={k.Value}"));
    }

    private void Stats(string text)
    {
        _snapshots++;
        var sums = new Dictionary<string, long>();
        string pairLine = "";
        double lostVideo = 0;
        foreach (string raw in text.Split('\n').Skip(1))
        {
            string l = raw.Trim();
            if (l.StartsWith("codec "))
            {
                string[] p = l.Split(' ', 3);
                if (p.Length == 3) _codecs.Add(p[2]);
            }
            else if (l.StartsWith("cand "))
            {
                string[] p = l.Split(' ', 3);
                if (p.Length == 3) _cands[p[1]] = p[2];
            }
            else if (l.StartsWith("pair ")) pairLine = l;
            else if (l.StartsWith("transport ")) _transport = l;
            else if (l.StartsWith("in ") || l.StartsWith("out "))
            {
                string[] w = l.Split(' ');
                string key = w[0] + " " + w[1];
                long bytes = Num(l, "bytes=");
                sums[key] = sums.GetValueOrDefault(key) + bytes;
                if (w[1] == "video")
                {
                    string res = Str(l, "res=");
                    if (res.Length > 0 && res != "0x0") _resolutions.Add($"{w[0]} {res}");
                    double fps = Num(l, "fps=");
                    if (fps > _maxFps) _maxFps = fps;
                    if (w[0] == "in") lostVideo += Num(l, "lost=");
                    if (bytes > 0) _lastVideo[w[0]] = l.Length > 230 ? l[..230] : l;
                }
            }
        }
        foreach (var (k, v) in sums)
            if (v > _maxBytes.GetValueOrDefault(k)) _maxBytes[k] = v;
        if (lostVideo > _maxInVideoLost) _maxInVideoLost = (long)lostVideo;

        if (pairLine.Length > 0)
        {
            string local = Str(pairLine, "local="), remote = Str(pairLine, "remote=");
            _pair = $"{pairLine.Split(' ')[1]} | local: {_cands.GetValueOrDefault(local, local)} -> remote: {_cands.GetValueOrDefault(remote, remote)} | rtt {Str(pairLine, "rtt=")} s";
        }
    }

    private static string Str(string line, string key)
    {
        int i = line.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return "";
        i += key.Length;
        int e = line.IndexOf(' ', i);
        return e < 0 ? line[i..] : line[i..e];
    }

    private static long Num(string line, string key)
        => double.TryParse(Str(line, key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? (long)d : 0;

    public string Build(DateTime start, DateTime now, string webView2, bool final)
    {
        lock (_lock)
        {
            long inVideo = _maxBytes.GetValueOrDefault("in video"), outVideo = _maxBytes.GetValueOrDefault("out video");
            var sb = new StringBuilder();
            sb.AppendLine($"Meeting diagnostics report ({(final ? "FINAL" : "running")}) - read this first");
            sb.AppendLine($"started   : {start:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"updated   : {now:yyyy-MM-dd HH:mm:ss}  (length {(now - start):hh\\:mm\\:ss})");
            sb.AppendLine($"WebView2  : {webView2}");
            sb.AppendLine();
            sb.AppendLine("VERDICT");
            sb.AppendLine(inVideo > 0 ? $"  * INBOUND VIDEO SEEN ({inVideo:N0} bytes max). Look at the 'in video' lines below." : "  * no inbound video seen (nobody sent video, or nobody was asked to)");
            sb.AppendLine(outVideo > 0 ? $"  * outbound video seen ({outVideo:N0} bytes)" : "  * no outbound video seen");
            sb.AppendLine();
            sb.AppendLine("PEER CONNECTION");
            sb.AppendLine($"  connections created : {_peerConnections}   offers: {_offers}   answers: {_answers}   renegotiations: {Math.Max(0, _offers - 1)}");
            sb.AppendLine($"  last ice state      : {_iceState}");
            sb.AppendLine($"  last connection     : {_connState}");
            sb.AppendLine($"  transport           : {_transport}");
            sb.AppendLine($"  selected pair       : {_pair}");
            sb.AppendLine($"  last offer          : {_lastOfferSummary}");
            sb.AppendLine($"  stats snapshots     : {_snapshots}");
            sb.AppendLine();
            sb.AppendLine("MEDIA (largest total seen, bytes)");
            foreach (var k in _maxBytes.OrderBy(x => x.Key)) sb.AppendLine($"  {k.Key,-10} {k.Value,14:N0}");
            sb.AppendLine($"  max video fps seen  : {_maxFps}");
            sb.AppendLine($"  inbound video lost  : {_maxInVideoLost} packets");
            sb.AppendLine($"  video resolutions   : {(_resolutions.Count == 0 ? "-" : string.Join(", ", _resolutions.OrderBy(x => x)))}");
            foreach (var v in _lastVideo) sb.AppendLine($"  last {v.Key} video line: {v.Value}");
            sb.AppendLine($"  codecs in use       : {(_codecs.Count == 0 ? "-" : string.Join(", ", _codecs.OrderBy(x => x)))}");
            sb.AppendLine($"  camera / screen asks: {(_media.Count == 0 ? "-" : string.Join(" ; ", _media))}");
            sb.AppendLine($"  tracks              : {(_tracks.Count == 0 ? "-" : string.Join(" ; ", _tracks))}");
            sb.AppendLine($"  data channels       : {(_channels.Count == 0 ? "-" : string.Join(" ; ", _channels))}");
            sb.AppendLine();
            sb.AppendLine("SIGNALING");
            sb.AppendLine($"  call API calls      : {(_apiCalls.Count == 0 ? "-" : string.Join(", ", _apiCalls.OrderBy(x => x)))}");
            sb.AppendLine($"  trouter frames      : sent {_wsSent}, received {_wsRecv}");
            sb.AppendLine($"  trouter event names : {(_wsEvents.Count == 0 ? "-" : string.Join(", ", _wsEvents.OrderBy(x => x)))}");
            sb.AppendLine();
            sb.AppendLine("Files in this folder: net.log (all traffic + stats), signal.log (call API bodies incl. SDP). See INFO.md.");
            return sb.ToString();
        }
    }
}
