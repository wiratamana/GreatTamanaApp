#if !CO_WORKER_USE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// Local HTTP + JSON API to drive the chat window from a script or the command line (see tools\gta-cli.ps1).
///
/// Security model (read this before changing anything):
///  - Listens on 127.0.0.1 ONLY.
///  - Every call (except GET /health) needs the random per-run token: "Authorization: Bearer &lt;token&gt;".
///    The token is written to %LOCALAPPDATA%\GTA\api\&lt;pid&gt;.json (your user profile). A web page in a browser can not
///    read it, so it can not drive the app (CSRF / DNS rebinding). Calls that carry an Origin header are refused.
///  - Anyone who can read that file can make the agent run its tools. Treat the file like a password.
///
/// Port: first free port from 9877 (env GTA_HTTP_PORT or --http-port N changes the start). Disable: --no-http or GTA_HTTP=0.
/// </summary>
public sealed class HttpApiServer : IDisposable
{
    public const int DefaultPort = 9877;
    private const int PortTries = 20;
    private const long MaxBodyBytes = 8 * 1024 * 1024;
    private const int DefaultWaitSeconds = 600;
    private const int MaxWaitSeconds = 6 * 3600;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = false,
        Encoder       = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // keep Japanese etc. readable
    };

    private readonly LlmChatWindow _window;
    private HttpListener?          _listener;
    private CancellationTokenSource? _cts;
    private string?                _discoveryFile;
    private bool                   _disposed;

    public int    Port  { get; private set; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public HttpApiServer(LlmChatWindow window) => _window = window ?? throw new ArgumentNullException(nameof(window));

    /// <summary>True when the user turned the API off (--no-http or GTA_HTTP=0).</summary>
    public static bool IsDisabled()
    {
        if (Environment.GetEnvironmentVariable("GTA_HTTP") == "0") return true;
        return Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--no-http", StringComparison.OrdinalIgnoreCase));
    }

    private static int StartPort()
    {
        string? fromArg = null;
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--http-port", StringComparison.OrdinalIgnoreCase)) fromArg = args[i + 1];

        string? text = fromArg ?? Environment.GetEnvironmentVariable("GTA_HTTP_PORT");
        return int.TryParse(text, out int p) && p is > 1023 and < 65500 ? p : DefaultPort;
    }

    /// <summary>Starts listening. Returns false (and logs why) when no port could be bound.</summary>
    public bool Start()
    {
        int first = StartPort();
        Exception? lastError = null;

        for (int p = first; p < first + PortTries; p++)
        {
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{p}/");
            try
            {
                l.Start();
                _listener = l;
                Port      = p;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { l.Close(); } catch { /* best effort */ }
            }
        }

        if (_listener == null)
        {
            SessionFileLogger.LogException(
                $"HttpApiServer could not listen on 127.0.0.1:{first}-{first + PortTries - 1}. Continuing without the HTTP API", lastError!);
            return false;
        }

        WriteDiscoveryFile();
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { /* best effort */ }
        try { _listener?.Close(); } catch { /* best effort */ }
        try { if (_discoveryFile != null) File.Delete(_discoveryFile); } catch { /* best effort */ }
        _cts?.Dispose();
    }

    // ── Discovery file (how the CLI finds port + token) ──────────────────────

    /// <summary>%LOCALAPPDATA%\GTA\api — one json file per running instance.</summary>
    public static string DiscoveryDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GTA", "api");

    private void WriteDiscoveryFile()
    {
        try
        {
            Directory.CreateDirectory(DiscoveryDir);
            int pid = Environment.ProcessId;
            _discoveryFile = Path.Combine(DiscoveryDir, $"{pid}.json");

            var info = new JsonObject
            {
                ["pid"]       = pid,
                ["port"]      = Port,
                ["token"]     = Token,
                ["exe"]       = Environment.ProcessPath ?? string.Empty,
                ["startedAt"] = DateTimeOffset.Now.ToString("O"),
            };
            File.WriteAllText(_discoveryFile, info.ToJsonString(JsonOut), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException("HttpApiServer could not write its discovery file (the CLI will not find this instance)", ex);
        }
    }

    // ── Accept / dispatch ─────────────────────────────────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener!.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { break; }
            catch (HttpListenerException) when (ct.IsCancellationRequested || _listener is not { IsListening: true }) { break; }
            catch
            {
                try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }

            _ = Task.Run(() => HandleAsync(ctx, ct));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        string method = ctx.Request.HttpMethod.ToUpperInvariant();
        string path   = ctx.Request.Url?.AbsolutePath ?? "/";
        int    status = 500;

        try
        {
            (status, JsonNode body) = await RouteAsync(ctx, method, path, ct).ConfigureAwait(false);
            await WriteJsonAsync(ctx.Response, status, body).ConfigureAwait(false);
        }
        catch (RemoteApiException ex)
        {
            status = ex.Status;
            await TryWriteErrorAsync(ctx.Response, status, ex.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            status = 503;
            await TryWriteErrorAsync(ctx.Response, status, "server is shutting down").ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            status = 400;
            await TryWriteErrorAsync(ctx.Response, status, "invalid JSON: " + ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status = 500;
            SessionFileLogger.LogException($"HttpApiServer: {method} {path} failed", ex);
            await TryWriteErrorAsync(ctx.Response, status, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            try { ctx.Response.Close(); } catch { /* client already gone */ }
            if (path != "/health")
                _window.AppendLog($"[API] {method} {path} -> {status}", toFile: false);
        }
    }

    private static async Task TryWriteErrorAsync(HttpListenerResponse res, int status, string message)
    {
        try { await WriteJsonAsync(res, status, new JsonObject { ["ok"] = false, ["error"] = message }).ConfigureAwait(false); }
        catch { /* client already gone */ }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int status, JsonNode body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body.ToJsonString(JsonOut));
        res.StatusCode      = status;
        res.ContentType     = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    // ── Auth ──────────────────────────────────────────────────────────────────

    private void Authorize(HttpListenerRequest req)
    {
        // A browser page always sends Origin on cross-site calls. The CLI never does. Refuse.
        if (!string.IsNullOrEmpty(req.Headers["Origin"]))
            throw new RemoteApiException(403, "calls from a browser origin are not allowed");

        string host = req.Headers["Host"] ?? string.Empty;
        if (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}")
            throw new RemoteApiException(403, "bad Host header");

        string auth = req.Headers["Authorization"] ?? string.Empty;
        const string prefix = "Bearer ";
        string given = auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? auth[prefix.Length..].Trim() : string.Empty;

        bool ok = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(Token));
        if (!ok) throw new RemoteApiException(401, "missing or wrong token (see the discovery file in %LOCALAPPDATA%\\GTA\\api)");
    }

    // ── Small JSON helpers ────────────────────────────────────────────────────

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out string? s) ? s : null;

    private static bool Bool(JsonObject o, string key, bool def = false) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out bool b) ? b : def;

    private static double? Num(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<double>(out double d) ? d : null;

    /// <summary>Accepts a JSON array of strings, or one single string. null when the key is missing.</summary>
    private static List<string>? StrList(JsonObject o, string key)
    {
        JsonNode? n = o[key];
        if (n == null) return null;
        if (n is JsonValue v && v.TryGetValue<string>(out string? one)) return new List<string> { one };
        if (n is JsonArray arr)
        {
            var list = new List<string>();
            foreach (JsonNode? item in arr)
            {
                if (item is JsonValue iv && iv.TryGetValue<string>(out string? s)) list.Add(s);
                else throw new RemoteApiException(400, $"'{key}' must be an array of strings");
            }
            return list;
        }
        throw new RemoteApiException(400, $"'{key}' must be an array of strings");
    }

    private static async Task<JsonObject> ReadBodyAsync(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return new JsonObject();
        if (req.ContentLength64 > MaxBodyBytes) throw new RemoteApiException(413, "request body too large");

        using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
        string text = await reader.ReadToEndAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();

        return JsonNode.Parse(text) as JsonObject
               ?? throw new RemoteApiException(400, "body must be a JSON object");
    }

    private static int QueryInt(HttpListenerRequest req, string key, int def) =>
        int.TryParse(req.QueryString[key], out int v) ? v : def;

    private static bool QueryBool(HttpListenerRequest req, string key, bool def = false)
    {
        string? t = req.QueryString[key];
        if (t == null) return def;
        return t.Equals("1") || t.Equals("true", StringComparison.OrdinalIgnoreCase) || t.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan ClampWait(double? seconds) =>
        TimeSpan.FromSeconds(Math.Clamp(seconds ?? DefaultWaitSeconds, 1, MaxWaitSeconds));

    // ── UI thread bridge ──────────────────────────────────────────────────────

    private static Task<T> Ui<T>(Func<T> f) => Dispatcher.UIThread.InvokeAsync<T>(f).GetTask();

    // ── Routing ───────────────────────────────────────────────────────────────

    private async Task<(int status, JsonNode body)> RouteAsync(
        HttpListenerContext ctx, string method, string path, CancellationToken ct)
    {
        var req = ctx.Request;
        string[] seg = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (seg.Length == 1 && seg[0] == "health" && method == "GET")
            return (200, new JsonObject { ["ok"] = true, ["pid"] = Environment.ProcessId });

        Authorize(req);

        if (seg.Length == 0)
            throw new RemoteApiException(404, "see README: /info /tools /chats /tasks");

        switch (seg[0])
        {
            case "info" when seg.Length == 1 && method == "GET":
                return (200, await Ui(() => _window.Api_Info()).ConfigureAwait(false));

            case "tools" when seg.Length == 1 && method == "GET":
            {
                string? q = req.QueryString["q"];
                return (200, await Ui(() => _window.Api_ListTools(q)).ConfigureAwait(false));
            }

            case "chats":
                return await RouteChatsAsync(req, method, seg, ct).ConfigureAwait(false);

            case "tasks":
                return await RouteTasksAsync(req, method, seg).ConfigureAwait(false);
        }

        throw new RemoteApiException(404, $"unknown route: {method} {path}");
    }

    private async Task<(int, JsonNode)> RouteChatsAsync(HttpListenerRequest req, string method, string[] seg, CancellationToken ct)
    {
        // GET /chats
        if (seg.Length == 1 && method == "GET")
        {
            bool all = QueryBool(req, "all");
            return (200, await Ui(() => _window.Api_ListChats(all)).ConfigureAwait(false));
        }

        // POST /chats
        if (seg.Length == 1 && method == "POST")
        {
            JsonObject body = await ReadBodyAsync(req).ConfigureAwait(false);
            string? title    = Str(body, "title");
            var     tools    = StrList(body, "tools");
            bool    activate = Bool(body, "activate");
            string? message  = Str(body, "message");

            // Create + (optional) first message in ONE UI-thread call: nothing can slip in between.
            var (created, handle) = await Ui(() =>
            {
                var s = _window.Api_CreateChat(title, tools, activate);
                RemoteSendHandle? h = null;
                if (!string.IsNullOrWhiteSpace(message))
                {
                    try
                    {
                        h = _window.Api_Send(s.Id, message, StrList(body, "files"), Str(body, "agent"), Str(body, "backend"), null);
                    }
                    catch (RemoteApiException ex)
                    {
                        // The chat is already created (empty). Say so, so the caller can reuse it.
                        throw new RemoteApiException(ex.Status, $"{ex.Message} (the empty chat {s.Id} WAS created; send to it again)");
                    }
                }
                return (s.Id, h);
            }).ConfigureAwait(false);

            var result = new JsonObject { ["ok"] = true, ["id"] = created };
            if (handle != null)
                await FinishSendAsync(result, created, handle, body, ct).ConfigureAwait(false);
            else
                result["status"] = await Ui(() => _window.Api_StatusOf(created)).ConfigureAwait(false);
            return (handle != null ? 202 : 201, result);
        }

        if (seg.Length >= 2)
        {
            string id = Uri.UnescapeDataString(seg[1]);

            // GET /chats/{id}
            if (seg.Length == 2 && method == "GET")
                return (200, await Ui(() => _window.Api_GetChat(id)).ConfigureAwait(false));

            if (seg.Length == 3)
            {
                switch (seg[2])
                {
                    case "history" when method == "GET":
                    {
                        int  last     = QueryInt(req, "last", 0);
                        bool tools    = QueryBool(req, "tools");
                        bool thinking = QueryBool(req, "thinking");
                        int  maxChars = QueryInt(req, "maxToolChars", 2000);
                        return (200, await Ui(() => _window.Api_GetHistory(id, last, tools, thinking, maxChars)).ConfigureAwait(false));
                    }

                    case "messages" when method == "POST":
                    {
                        JsonObject body = await ReadBodyAsync(req).ConfigureAwait(false);
                        var handle = await Ui(() => _window.Api_Send(
                            id, Str(body, "text"), StrList(body, "files"), Str(body, "agent"), Str(body, "backend"), StrList(body, "tools")))
                            .ConfigureAwait(false);

                        var result = new JsonObject { ["ok"] = true, ["id"] = handle.Session.Id };
                        await FinishSendAsync(result, handle.Session.Id, handle, body, ct).ConfigureAwait(false);
                        return (202, result);
                    }

                    case "status" when method == "GET":
                    {
                        var chat = await Ui(() => _window.Api_GetChat(id)).ConfigureAwait(false);
                        return (200, chat);
                    }

                    case "wait" when method == "GET":
                    {
                        double? waitSecs = int.TryParse(req.QueryString["timeout"], out int t) ? (double)t : (double?)null;
                        var timeout = ClampWait(waitSecs);
                        string fullId = (await Ui(() => _window.Api_GetChat(id)).ConfigureAwait(false))["id"]!.GetValue<string>();
                        var (status, timedOut) = await WaitStatusAsync(fullId, timeout, ct).ConfigureAwait(false);
                        string? answer = status == "idle" ? await Ui(() => _window.Api_LastAnswer(fullId)).ConfigureAwait(false) : null;
                        string? error  = status == "error" ? await Ui(() => _window.Api_LastTurnError(fullId)).ConfigureAwait(false) : null;
                        return (200, new JsonObject { ["ok"] = true, ["id"] = fullId, ["status"] = status, ["timedOut"] = timedOut, ["answer"] = answer, ["error"] = error });
                    }

                    case "stop" when method == "POST":
                        return (200, await Ui(() => _window.Api_Stop(id)).ConfigureAwait(false));

                    case "tools" when method == "GET":
                        return (200, await Ui(() => _window.Api_GetPreload(id)).ConfigureAwait(false));

                    case "tools" when method == "POST":
                    {
                        JsonObject body = await ReadBodyAsync(req).ConfigureAwait(false);
                        var set = StrList(body, "set");
                        var add = StrList(body, "add");
                        var rem = StrList(body, "remove");
                        return (200, await Ui(() => _window.Api_Preload(id, set, add, rem)).ConfigureAwait(false));
                    }
                }
            }
        }

        throw new RemoteApiException(404, $"unknown route: {method} {req.Url?.AbsolutePath}");
    }

    private async Task<(int, JsonNode)> RouteTasksAsync(HttpListenerRequest req, string method, string[] seg)
    {
        // GET /tasks/{id}  (same data as GET /chats/{id}, with the "task" block)
        if (seg.Length == 2 && method == "GET")
        {
            string id = Uri.UnescapeDataString(seg[1]);
            return (200, await Ui(() => _window.Api_GetChat(id)).ConfigureAwait(false));
        }

        // POST /tasks
        if (seg.Length == 1 && method == "POST")
        {
            JsonObject body = await ReadBodyAsync(req).ConfigureAwait(false);

            if (body["units"] is not JsonArray unitsJson)
                throw new RemoteApiException(400, "'units' (array of steps) is required");

            var units = ParseUnits(unitsJson);

            DateTimeOffset? when = null;
            string? whenText = Str(body, "scheduledAt");
            if (!string.IsNullOrWhiteSpace(whenText))
            {
                if (!DateTimeOffset.TryParse(whenText, out DateTimeOffset parsed))
                    throw new RemoteApiException(400, $"scheduledAt is not a valid date/time: '{whenText}'");
                when = parsed;
            }

            string? title    = Str(body, "title");
            string? backend  = Str(body, "backend");
            bool    activate = Bool(body, "activate");

            string newId = await Ui(() => _window.Api_CreateTask(units, backend, title, when, activate).Id).ConfigureAwait(false);
            var chat = await Ui(() => _window.Api_GetChat(newId)).ConfigureAwait(false);
            chat["ok"] = true;
            return (201, chat);
        }

        throw new RemoteApiException(404, $"unknown route: {method} {req.Url?.AbsolutePath}");
    }

    /// <summary>
    /// kind = "prompt" (default) | "wait".
    /// prompt: { prompt, files[], tools[], effort, subAgentEffort, workerEffort }.   wait: { waitSeconds } or { waitUntil: ISO date/time (local) }.
    /// </summary>
    private static List<TaskUnit> ParseUnits(JsonArray arr)
    {
        var list = new List<TaskUnit>();
        int i = 0;
        foreach (JsonNode? node in arr)
        {
            i++;
            if (node is not JsonObject o) throw new RemoteApiException(400, $"unit {i}: must be an object");

            string kind = (Str(o, "kind") ?? "prompt").Trim().ToLowerInvariant();
            var u = new TaskUnit();

            if (kind == "prompt")
            {
                u.Kind       = TaskUnitKind.Prompt;
                u.PromptText = (Str(o, "prompt") ?? Str(o, "text") ?? string.Empty).Trim();
                if (u.PromptText.Length == 0) throw new RemoteApiException(400, $"unit {i}: 'prompt' is required");
                u.Attachments        = StrList(o, "files") ?? new List<string>();
                u.PreloadedToolNames = StrList(o, "tools") ?? new List<string>();
                u.Effort             = TaskUnit.NormalizeEffort(Str(o, "effort"));
                u.SubAgentEffort     = TaskUnit.NormalizeEffort(Str(o, "subAgentEffort"), TaskUnit.DefaultSubAgentEffort);
                u.WorkerEffort       = TaskUnit.NormalizeEffort(Str(o, "workerEffort"), TaskUnit.DefaultWorkerEffort);
            }
            else if (kind == "wait")
            {
                u.Kind = TaskUnitKind.Wait;
                double? secs = Num(o, "waitSeconds");
                if (secs.HasValue) u.WaitSeconds = secs.Value;
                else u.WaitSeconds = 0;

                string? until = Str(o, "waitUntil");
                if (!string.IsNullOrWhiteSpace(until))
                {
                    if (!DateTime.TryParse(until, out DateTime dt))
                        throw new RemoteApiException(400, $"unit {i}: waitUntil is not a valid date/time");
                    u.WaitUntil = dt;
                }
            }
            else
            {
                throw new RemoteApiException(400, $"unit {i}: kind must be 'prompt' or 'wait'");
            }

            list.Add(u);
        }
        return list;
    }

    // ── Waiting ───────────────────────────────────────────────────────────────

    /// <summary>
    /// After a message was sent: optionally (body.wait = true) waits until the answer is complete and adds it to
    /// <paramref name="result"/>. Without wait, returns at once with status "running".
    /// </summary>
    private async Task FinishSendAsync(JsonObject result, string chatId, RemoteSendHandle handle, JsonObject body, CancellationToken ct)
    {
        if (!Bool(body, "wait"))
        {
            result["status"] = "running";
            result["note"]   = "Message accepted. Poll GET /chats/{id}/wait or /history to get the answer.";
            return;
        }

        var timeout  = ClampWait(Num(body, "timeoutSeconds"));
        var deadline = DateTime.UtcNow + timeout;

        // 1. The turn's own task ends when the agent loop has ended ...
        var finished = await Task.WhenAny(handle.Completion, Task.Delay(timeout, ct)).ConfigureAwait(false);
        bool timedOut = finished != handle.Completion;

        // 2. ... but the window saves + closes the turn a moment later on the UI thread. Wait for that too.
        while (!timedOut && await Ui(() => _window.Api_TurnOpen(chatId)).ConfigureAwait(false))
        {
            if (DateTime.UtcNow > deadline) { timedOut = true; break; }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        result["timedOut"] = timedOut;
        result["status"]   = await Ui(() => _window.Api_StatusOf(chatId)).ConfigureAwait(false);
        result["answer"]   = timedOut ? null : await Ui(() => _window.Api_LastAnswer(chatId)).ConfigureAwait(false);
        result["error"]    = timedOut ? null : await Ui(() => _window.Api_LastTurnError(chatId)).ConfigureAwait(false);
    }

    /// <summary>Polls until the chat is not running/paused any more (idle, interrupted or scheduled), or the timeout is over.</summary>
    private async Task<(string status, bool timedOut)> WaitStatusAsync(string chatId, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            string status = await Ui(() => _window.Api_StatusOf(chatId)).ConfigureAwait(false);
            if (status != "running" && status != "paused") return (status, false);
            if (sw.Elapsed >= timeout) return (status, true);
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }
}
#endif
