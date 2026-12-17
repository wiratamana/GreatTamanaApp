using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GTA.Core;
using GTA.Tools.Impl.Common;

namespace GTA.Tools.Impl.Teams.Native;

/// <summary>One HTTP-like request that Teams pushed to us through Trouter (for example "call/mediaRenegotiation").</summary>
public sealed class TrouterPush
{
    public long Id { get; init; }
    public string Method { get; init; } = "";
    public string Url { get; init; } = "";
    public Dictionary<string, string> Headers { get; init; } = new();
    public string Body { get; init; } = "";

    /// <summary>The body as text. Teams sends it as base64 of gzip (starts with "H4sI"); this decodes that, otherwise returns the body as it is.</summary>
    public string DecodedBody
    {
        get
        {
            if (!Body.StartsWith("H4sI", StringComparison.Ordinal)) return Body;
            try
            {
                using var gz = new System.IO.Compression.GZipStream(new MemoryStream(Convert.FromBase64String(Body)), System.IO.Compression.CompressionMode.Decompress);
                using var rd = new StreamReader(gz, Encoding.UTF8);
                return rd.ReadToEnd();
            }
            catch { return Body; }
        }
    }

    /// <summary>The part after "/callAgent/{agent}/{callbackId}/", e.g. "call/mediaRenegotiation/".</summary>
    public string Name
    {
        get
        {
            int i = Url.IndexOf("/callAgent/", StringComparison.Ordinal);
            if (i < 0) return Url;
            string[] parts = Url[(i + 11)..].Split('/', 3);
            return parts.Length == 3 ? parts[2] : Url;
        }
    }
}

/// <summary>The answer to a pushed request. Default (null from the responder) = status 200 with an empty body.</summary>
public sealed class TrouterAnswer
{
    public int Status { get; init; } = 200;
    public string Body { get; init; } = "";
}

/// <summary>
/// Trouter = Microsoft's push channel for Teams. The Teams web client keeps one web socket open; the call service sends its call events
/// (roster, media offers, end ...) to callback URLs on it. Protocol (socket.io 0.9 framing) learned from a real capture:
///   wss://go.trouter.teams.microsoft.com/v4/c?tc=..&amp;timeout=40&amp;epid={guid}&amp;ccid=&amp;dom=teams.cloud.microsoft&amp;cor_id={guid}&amp;con_num={ms}_0
///   server  "1::"                                   connected (transport)
///   client  5:::{"name":"user.authenticate","args":[{"headers":{"Authorization":"Bearer {ic3 token}","X-MS-Migration":"True"}}]}
///   server  5:1::{"name":"trouter.connected","args":[{"url":"https://.../v4/f/{id}/", ...}]}
///   then    POST https://teams.cloud.microsoft/registrar/prod/V2/registrations  (path = that url)
///   server  5:N::{"name":"trouter.message_loss",...}  client 5:K+::{"name":"trouter.processed_message_loss",...}
///   client  5:K+::{"name":"ping"} about every 15 s;  server answers 6:::K+["pong"]
///   server  3:::{"id":N,"method":"POST","url":"/v4/f/{id}/callAgent/..","headers":{..},"body":".."}   client 3:::{"id":N,"status":200,"headers":{..},"body":""}
/// </summary>
public sealed class TrouterClient : IAsyncDisposable
{
    private const string Origin = "https://teams.cloud.microsoft";
    private const string ClientVersion = "1415/26113008715";

    private readonly NativeTokens _tokens;
    private readonly Action<string> _log;
    private readonly ClientWebSocket _ws = new();
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _clientAckId;
    private Task? _loop, _pinger;
    private readonly TaskCompletionSource<string> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Registration id and "epid" of this endpoint.</summary>
    public string EndpointId { get; } = Guid.NewGuid().ToString();

    /// <summary>The Trouter base url of this connection, e.g. https://pub-ent-xxx.trouter.teams.microsoft.com:3443/v4/f/{id}/ (after Connect).</summary>
    public string? BaseUrl { get; private set; }

    /// <summary>Raised for every pushed request, BEFORE the 200 answer is sent.</summary>
    public event Action<TrouterPush>? Push;

    /// <summary>
    /// Decides the answer of a push. Some pushes need a real body: the answer to "call/acceptance" IS the call acknowledgement
    /// (without it the call service ends the call after about 30 s: "Call Controller timed out while waiting for acknowledgement").
    /// </summary>
    public Func<TrouterPush, TrouterAnswer?>? PushResponder { get; set; }

    public TrouterClient(NativeTokens tokens, Action<string> log)
    {
        _tokens = tokens;
        _log = log;
        _http = CorporateNet.CreateClient(new HttpClientHandler(), null);
    }

    /// <summary>Connects, authenticates and registers. Throws with a clear text if a step fails.</summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        Uri? proxy = SystemProxy.GetProxyUri(new Uri("https://go.trouter.teams.microsoft.com"));
        if (proxy != null) _ws.Options.Proxy = new WebProxy(proxy) { Credentials = CredentialCache.DefaultCredentials };
        _ws.Options.SetRequestHeader("Origin", Origin);
        _ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0");

        string tc = Uri.EscapeDataString("{\"cv\":\"2026.47.01.1\",\"ua\":\"SkypeSpaces\",\"hr\":\"\",\"v\":\"" + ClientVersion + "\"}");
        var url = new Uri("wss://go.trouter.teams.microsoft.com/v4/c?tc=" + tc + "&timeout=40&epid=" + EndpointId + "&ccid=&dom=teams.cloud.microsoft" +
                          "&cor_id=" + Guid.NewGuid() + "&con_num=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_0");
        _log("[trouter] connecting web socket ...");
        await _ws.ConnectAsync(url, ct);
        _log("[trouter] web socket open");

        _loop = Task.Run(() => ReceiveLoopAsync(_cts.Token));

        await SendRawAsync("5:::" + JsonSerializer.Serialize(new
        {
            name = "user.authenticate",
            args = new[] { new { headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + _tokens.ChatToken, ["X-MS-Migration"] = "True" } } },
        }), ct);

        BaseUrl = await _connected.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        _log("[trouter] connected: " + BaseUrl);

        await RegisterAsync(ct);
        _pinger = Task.Run(() => PingLoopAsync(_cts.Token));
    }

    /// <summary>Tells the registrar that call events for this endpoint go to our Trouter url (ttl 3600 s).</summary>
    private async Task RegisterAsync(CancellationToken ct)
    {
        var body = new
        {
            clientDescription = new
            {
                appId = "SkypeSpacesWeb", aesKey = "", languageId = "en-US", platform = "edgeChromium",
                templateKey = "SkypeSpacesWeb_2.6", platformUIVersion = ClientVersion,
            },
            registrationId = EndpointId,
            nodeId = "",
            transports = new { TROUTER = new[] { new { context = "", path = BaseUrl, ttl = 3600 } } },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://teams.cloud.microsoft/registrar/prod/V2/registrations")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.ChatToken);
        req.Headers.Add("X-MS-Migration", "True");
        req.Headers.Accept.ParseAdd("application/json, text/javascript");
        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        _log($"[trouter] registrar -> HTTP {(int)resp.StatusCode} {(text.Length > 200 ? text[..200] : text)}");
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Trouter registration failed: HTTP {(int)resp.StatusCode} {text}");
    }

    /// <summary>A fresh callback url, like the web client makes: {base}callAgent/{agent}/{8 hex}/{name}/ .</summary>
    public string NewCallback(string agentId, string name)
        => $"{BaseUrl}callAgent/{agentId}/{Convert.ToHexString(Guid.NewGuid().ToByteArray()[..4]).ToLowerInvariant()}/{name}/";

    #region Socket loop

    private async Task SendRawAsync(string frame, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { await _ws.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                await SendRawAsync($"5:{Interlocked.Increment(ref _clientAckId)}+::{{\"name\":\"ping\"}}", ct);
            }
        }
        catch { /* closing */ }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var sb = new StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                sb.Clear();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer, ct);
                    if (r.MessageType == WebSocketMessageType.Close) { _log("[trouter] closed by server"); return; }
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                } while (!r.EndOfMessage);
                await HandleFrameAsync(sb.ToString(), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log("[trouter] receive loop ended: " + ex.Message); }
    }

    private async Task HandleFrameAsync(string f, CancellationToken ct)
    {
        if (f.Length < 3) return;
        char type = f[0];
        try
        {
            switch (type)
            {
                case '1': return;                                            // transport connected
                case '2': await SendRawAsync("2::", ct); return;             // heartbeat
                case '6': return;                                            // ack (pong ...)
                case '5': await HandleEventAsync(f, ct); return;
                case '3': await HandlePushAsync(f, ct); return;
                default: _log("[trouter] unknown frame: " + (f.Length > 80 ? f[..80] : f)); return;
            }
        }
        catch (Exception ex)
        {
            _log("[trouter] frame handler error: " + ex.Message);
        }
    }

    private async Task HandleEventAsync(string f, CancellationToken ct)
    {
        // 5:{id}[+]::{json}
        int json = f.IndexOf("::", StringComparison.Ordinal);
        if (json < 0) return;
        string head = f[2..json];                 // "1" or "2+" or ""
        string payload = f[(json + 2)..];
        using JsonDocument doc = JsonDocument.Parse(payload);
        string name = doc.RootElement.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";

        if (name == "trouter.connected")
        {
            string url = doc.RootElement.GetProperty("args")[0].GetProperty("url").GetString() ?? "";
            _connected.TrySetResult(url);
        }
        else if (name == "trouter.message_loss")
        {
            string args = doc.RootElement.GetProperty("args").GetRawText();
            await SendRawAsync($"5:{Interlocked.Increment(ref _clientAckId)}+::{{\"name\":\"trouter.processed_message_loss\",\"args\":{args}}}", ct);
        }
        else
        {
            _log($"[trouter] event {name}");
        }
        if (head.EndsWith('+')) await SendRawAsync($"6:::{head}[]", ct);
    }

    private async Task HandlePushAsync(string f, CancellationToken ct)
    {
        // 3:::{json}
        int json = f.IndexOf(":::", StringComparison.Ordinal);
        if (json < 0) return;
        using JsonDocument doc = JsonDocument.Parse(f[(json + 3)..]);
        JsonElement r = doc.RootElement;
        if (!r.TryGetProperty("url", out JsonElement urlEl)) return; // not a request (for example a response to us)

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (r.TryGetProperty("headers", out JsonElement hs) && hs.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty h in hs.EnumerateObject()) headers[h.Name] = h.Value.ToString();

        var push = new TrouterPush
        {
            Id = r.GetProperty("id").GetInt64(),
            Method = r.TryGetProperty("method", out JsonElement m) ? m.GetString() ?? "" : "",
            Url = urlEl.GetString() ?? "",
            Headers = headers,
            Body = r.TryGetProperty("body", out JsonElement b) ? b.ToString() : "",
        };

        try { Push?.Invoke(push); }
        catch (Exception ex) { _log("[trouter] push handler error: " + ex.Message); }

        TrouterAnswer? answer = null;
        try { answer = PushResponder?.Invoke(push); }
        catch (Exception ex) { _log("[trouter] push responder error: " + ex.Message); }

        var answerHeaders = new Dictionary<string, string> { ["trouter-client"] = "{\"cd\":11}" };
        if (headers.TryGetValue("x-microsoft-skype-chain-id", out string? chain)) answerHeaders["X-Microsoft-Skype-Chain-ID"] = chain;
        answerHeaders["X-Microsoft-Skype-Message-ID"] = Guid.NewGuid().ToString();
        if (headers.TryGetValue("ms-cv", out string? cv)) answerHeaders["MS-CV"] = cv;
        if (headers.TryGetValue("trouter-request", out string? tr)) answerHeaders["trouter-request"] = tr;
        await SendRawAsync("3:::" + JsonSerializer.Serialize(new { id = push.Id, status = answer?.Status ?? 200, headers = answerHeaders, body = answer?.Body ?? "" }), ct);
    }

    #endregion

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", new CancellationTokenSource(2000).Token);
        }
        catch { /* ignore */ }
        _ws.Dispose();
        _http.Dispose();
    }
}
