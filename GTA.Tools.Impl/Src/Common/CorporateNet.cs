
using System.Net;
using System.Text.RegularExpressions;
using GTA.Core;

namespace GTA.Tools.Impl.Common;

/// <summary>
/// Network setup for the clients that talk to Microsoft 365 (Teams, Outlook) through the corporate proxy.
///
/// WHY THIS EXISTS (measured on the company network, 2026-11):
///   1. .NET reads the HTTPS_PROXY env var BEFORE the Windows proxy settings. A local NTLM bridge
///      (127.0.0.1:random port) sets that var and answered "502 Bad Gateway". So the clients now use the corporate
///      proxy from the Windows settings DIRECTLY (NTLM with the current Windows login).
///   2. The corporate proxy resets many TCP connections to Microsoft hosts at random, in bursts ("connection forcibly
///      closed by the remote host"). One try is not enough, so every request goes through <see cref="ResilientHandler"/>
///      (retries + host failover + one log line per HTTP call).
///
/// Switches (environment variables):  GTA_ENV_PROXY=1  = old behaviour (use HTTPS_PROXY / system default proxy).
///                                    GTA_NO_TLS12=1   = do not force TLS 1.2.
/// </summary>
internal static class CorporateNet
{
    /// <summary>The two host names of the Teams web service. They serve the same API; the proxy resets one or the other at different times.</summary>
    public static readonly string[] TeamsHosts = { "teams.cloud.microsoft", "teams.microsoft.com" };

    /// <summary>Two host names of Exchange Online (Outlook). The existing EWS code already uses outlook.office365.com with the same token.</summary>
    public static readonly string[] OutlookHosts = { "outlook.office.com", "outlook.office365.com" };

    private static bool _proxyLogged;

    /// <summary>Sets TLS 1.2 and the proxy on <paramref name="handler"/> (see the class comment).</summary>
    public static void Configure(HttpClientHandler handler, Action<string>? log = null)
    {
        if (Environment.GetEnvironmentVariable("GTA_NO_TLS12") != "1")
        {
#pragma warning disable SYSLIB0039
            handler.SslProtocols = System.Security.Authentication.SslProtocols.Tls12;
#pragma warning restore SYSLIB0039
        }

        string? proxyUrl = null;
        string? overrideList = null;
        if (Environment.GetEnvironmentVariable("GTA_ENV_PROXY") != "1")
            proxyUrl = ReadWindowsFixedProxy(out overrideList);

        if (proxyUrl == null)
        {
            // Old behaviour: .NET default proxy (env vars, then Windows settings) + the Windows login for NTLM.
            handler.UseProxy = true;
            handler.DefaultProxyCredentials = CredentialCache.DefaultCredentials;
            LogProxyOnce(log, "· Proxy: .NET default (env HTTPS_PROXY / Windows settings)");
            return;
        }

        var bypass = new List<string>();
        if (overrideList != null)
        {
            foreach (string part in overrideList.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Equals("<local>", StringComparison.OrdinalIgnoreCase)) continue;
                bypass.Add("^" + Regex.Escape(part).Replace(@"\*", ".*") + "$"); // "10.*" -> ^10\..*$
            }
        }
        // VPN-aware: while a VPN is connected and this fixed proxy can not be reached, requests go direct (see GTA.Core.VpnRouting).
        handler.Proxy = SystemProxy.WithVpnRouting(new WebProxy(new Uri(proxyUrl))
        {
            Credentials = CredentialCache.DefaultCredentials,
            BypassProxyOnLocal = true,
            BypassList = bypass.ToArray(),
        });
        handler.UseProxy = true;
        LogProxyOnce(log, $"· Proxy: {proxyUrl} directly (NTLM with the Windows login). Env HTTPS_PROXY ignored.");
    }

    /// <summary>
    /// Creates the HttpClient used by a client class: configures <paramref name="handler"/> and wraps it in <see cref="ResilientHandler"/>.
    /// </summary>
    /// <param name="hostGroup">Equivalent host names to alternate between on retries (null = none).</param>
    /// <param name="retryAllMethods">true = also repeat POSTs after an unclear error (only for flows that are safe to repeat, like logins).</param>
    public static HttpClient CreateClient(HttpClientHandler handler, Action<string>? log, string[]? hostGroup = null,
        bool retryAllMethods = false, bool configureProxy = true)
    {
        if (configureProxy) Configure(handler, log);
        return new HttpClient(new ResilientHandler(handler, log, hostGroup, retryAllMethods))
        {
            // Whole call incl. all retries. Every single try has its own, shorter limit inside ResilientHandler.
            Timeout = TimeSpan.FromMinutes(5),
        };
    }

    /// <summary>Marks a POST as safe to repeat after an unclear network error (the server sees the same request again).</summary>
    public static HttpRequestMessage Repeatable(this HttpRequestMessage request)
    {
        request.Options.Set(ResilientHandler.RepeatableKey, true);
        return request;
    }

    private static void LogProxyOnce(Action<string>? log, string text)
    {
        if (_proxyLogged) return;
        _proxyLogged = true;
        log?.Invoke(text);
    }

    /// <summary>The fixed proxy of the Windows settings (not a PAC script), e.g. "http://proxy.example:13128", or null.</summary>
    private static string? ReadWindowsFixedProxy(out string? overrideList)
    {
        overrideList = null;
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key == null) return null;
            if (key.GetValue("AutoConfigURL") is string pac && pac.Length > 0) return null; // PAC script: let .NET/Windows evaluate it
            if (key.GetValue("ProxyEnable") is not int enabled || enabled != 1) return null;
            if (key.GetValue("ProxyServer") is not string server || string.IsNullOrWhiteSpace(server)) return null;
            if (server.Contains('=')) return null; // per-protocol list ("http=..;https=..") -> let .NET handle it
            overrideList = key.GetValue("ProxyOverride") as string;
            server = server.Trim();
            return server.Contains("://") ? server : "http://" + server;
        }
        catch
        {
            return null;
        }
    }

    // ---- error text ---------------------------------------------------------------------

    /// <summary>Short, plain-English reason of a network exception (looks at the inner socket error, not at the Windows language).</summary>
    public static string Describe(Exception ex)
    {
        var tunnel = Regex.Match(ex.Message, @"proxy tunnel.*status code '(\d+)'");
        if (tunnel.Success) return $"proxy refused the tunnel (HTTP {tunnel.Groups[1].Value})";
        string stage = ex.Message.Contains("SSL connection") ? " during TLS handshake" : "";
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException se)
            {
                return se.SocketErrorCode switch
                {
                    System.Net.Sockets.SocketError.ConnectionReset => "connection reset by proxy/remote" + stage,
                    System.Net.Sockets.SocketError.TimedOut => "connection timed out",
                    System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData => "DNS: host not found",
                    System.Net.Sockets.SocketError.ConnectionRefused => "connection refused",
                    _ => $"socket error {se.SocketErrorCode}" + stage,
                };
            }
        }
        return ex is TaskCanceledException ? "request timed out" : ex.Message;
    }
}

/// <summary>
/// Retry handler for the flaky corporate proxy. Every HTTP call of Teams / Outlook goes through it.
///   • Retries up to <see cref="MaxAttempts"/> times (about 90 s) when the connection is reset / refused / times out, or
///     the proxy answers 502/503/504.
///   • Which requests may be repeated: GET, HEAD, OPTIONS, PUT, DELETE (repeating them changes nothing), every POST to
///     login.microsoftonline.com, every request when <c>retryAllMethods</c> is set (login flows), and POSTs marked with
///     <see cref="CorporateNet.Repeatable"/>. Any OTHER POST is repeated ONLY when the connection could not be opened at all
///     (the request never left this PC). Reason: .NET reports these proxy resets as "Unknown", so after a reset we cannot know
///     whether the server already got the request; repeating a "send message" POST could post it twice.
///   • Host failover: for names in <c>hostGroup</c> every retry switches to the other host (Origin / Referer are rewritten too).
///   • One log line per HTTP call:  "→ GET host/path 200 123ms",  and per retry:  "↻ host: reason · retry 2/19 in 2s → next on other-host".
///   • At the end it throws an HttpRequestException with a readable message (the inner exception is the original).
/// </summary>
internal sealed class ResilientHandler : DelegatingHandler
{
    public const int MaxAttempts = 20;

    /// <summary>Longest time one single try may take until the response headers arrive (a hanging connection is retried).</summary>
    private static readonly TimeSpan PerTryTimeout = TimeSpan.FromSeconds(45);

    /// <summary>Bodies bigger than this are not buffered in memory, so those requests are sent once (no retry).</summary>
    private const long MaxBufferedBody = 8L * 1024 * 1024;

    public static readonly HttpRequestOptionsKey<bool> RepeatableKey = new("GTA.Repeatable");

    /// <summary>Per host group (key = its first host): index of the host that answered last. Shared by all clients of the process.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> s_preferredHost = new();

    private readonly Action<string>? _log;
    private readonly string[]? _hostGroup;
    private readonly bool _retryAllMethods;

    public ResilientHandler(HttpMessageHandler inner, Action<string>? log, string[]? hostGroup, bool retryAllMethods) : base(inner)
    {
        _log = log;
        _hostGroup = hostGroup is { Length: > 1 } ? hostGroup : null;
        _retryAllMethods = retryAllMethods;
    }

    private static bool IsIdempotentMethod(HttpMethod m)
        => m == HttpMethod.Get || m == HttpMethod.Head || m == HttpMethod.Options || m == HttpMethod.Put || m == HttpMethod.Delete;

    private static bool IsConnectPhaseError(HttpRequestException ex)
        => ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
            or HttpRequestError.ProxyTunnelError or HttpRequestError.NameResolutionError;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Uri originalUri = request.RequestUri ?? throw new InvalidOperationException("Request has no URI.");
        string origHost = originalUri.Host;

        bool repeatable = _retryAllMethods
            || IsIdempotentMethod(request.Method)
            || (request.Options.TryGetValue(RepeatableKey, out bool marked) && marked)
            || origHost.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase);

        long? bodyLength = request.Content?.Headers.ContentLength;
        if (request.Content != null && (bodyLength == null || bodyLength > MaxBufferedBody))
        {
            // Big / streamed body: send once, no retry (the stream can only be read once).
            return await SendOnceLoggedAsync(request, ct);
        }

        byte[]? bodyBytes = request.Content != null ? await request.Content.ReadAsByteArrayAsync(ct) : null;
        int groupIdx = _hostGroup == null ? -1 : Array.IndexOf(_hostGroup, origHost);
        // Start with the host that worked last (default: the first of the group), then alternate on every retry.
        int startIdx = groupIdx >= 0 && s_preferredHost.TryGetValue(_hostGroup![0], out int pref) ? pref : 0;

        for (int attempt = 1; ; attempt++)
        {
            string host = groupIdx >= 0 ? _hostGroup![(startIdx + attempt - 1) % _hostGroup.Length] : origHost;
            Uri uri = host == origHost ? originalUri : new UriBuilder(originalUri) { Host = host }.Uri;

            using var clone = new HttpRequestMessage(request.Method, uri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
            foreach (var h in request.Headers)
                clone.Headers.TryAddWithoutValidation(h.Key, host == origHost ? h.Value : h.Value.Select(v => v.Replace(origHost, host)));
            if (bodyBytes != null)
            {
                clone.Content = new ByteArrayContent(bodyBytes);
                foreach (var h in request.Content!.Headers) clone.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }

            string failure;
            bool connectPhase = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var tryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tryCts.CancelAfter(PerTryTimeout);
            try
            {
                HttpResponseMessage resp = await base.SendAsync(clone, tryCts.Token);
                LogRequest(request.Method, host, uri, (int)resp.StatusCode, sw.ElapsedMilliseconds);
                bool gatewayError = (int)resp.StatusCode is 502 or 503 or 504;
                // Remember the host that just worked: the next request (of any client) starts with it.
                if (groupIdx >= 0 && !gatewayError) s_preferredHost[_hostGroup![0]] = Array.IndexOf(_hostGroup, host);
                if (!gatewayError || !repeatable || attempt >= MaxAttempts) return resp;
                failure = $"proxy/gateway answered HTTP {(int)resp.StatusCode}";
                resp.Dispose();
            }
            catch (HttpRequestException ex)
            {
                connectPhase = IsConnectPhaseError(ex);
                failure = CorporateNet.Describe(ex);
                if (!(repeatable || connectPhase) || attempt >= MaxAttempts)
                    throw Wrap(ex, attempt, repeatable || connectPhase);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Our own per-try timeout (the whole-call timeout of HttpClient cancels 'ct' and is NOT caught here).
                failure = $"no answer within {PerTryTimeout.TotalSeconds:0} s";
                if (!repeatable || attempt >= MaxAttempts)
                    throw new HttpRequestException(HttpRequestError.Unknown,
                        $"Network error: {failure} ({host}). " + (repeatable ? $"Gave up after {attempt} attempt(s)." : "Not repeated, because the server may already have received the request."));
            }

            int delaySec = Math.Min(attempt, 5);
            string? next = groupIdx >= 0 ? _hostGroup![(startIdx + attempt) % _hostGroup.Length] : null;
            // On screen/log: the first 3 retries, then every 5th (a burst can be 15+ lines of the same text).
            if (attempt <= 3 || attempt % 5 == 0)
                _log?.Invoke($"↻ {host}: {failure}  ·  retry {attempt}/{MaxAttempts - 1} in {delaySec}s" + (next != null ? $"  →  next on {next}" : ""));
            await Task.Delay(TimeSpan.FromSeconds(delaySec), ct);
        }
    }

    private async Task<HttpResponseMessage> SendOnceLoggedAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            HttpResponseMessage resp = await base.SendAsync(request, ct);
            LogRequest(request.Method, request.RequestUri!.Host, request.RequestUri, (int)resp.StatusCode, sw.ElapsedMilliseconds);
            return resp;
        }
        catch (HttpRequestException ex)
        {
            throw Wrap(ex, 1, false);
        }
    }

    private void LogRequest(HttpMethod method, string host, Uri uri, int status, long ms)
    {
        if (_log == null) return;
        string path = uri.AbsolutePath;
        if (path.Length > 56) path = path[..55] + "…";
        _log($"→ {method.Method,-4} {host}{path}  {status}  {ms}ms");
    }

    private static HttpRequestException Wrap(HttpRequestException ex, int attempts, bool wasRepeatable)
    {
        string text = $"Network error: {CorporateNet.Describe(ex)}.";
        if (attempts > 1) text = $"Network error after {attempts} attempts: {CorporateNet.Describe(ex)}.";
        text += wasRepeatable
            ? " Typical cause: the corporate proxy resets connections to Microsoft hosts at random. Try again in a minute."
            : " Not repeated, because the server may already have received the request (this avoids sending it twice). Check, then try again.";
        return new HttpRequestException(ex.HttpRequestError, text, ex);
    }
}

/// <summary>
/// Turns the many different log strings of the Teams / Outlook clients into one readable style
/// ("▌ step", "✔ ok", "! warning", "→ HTTP call", "↻ retry", "· detail") and writes them to the session log file
/// (GTA.Core SessionFileLogger, folder "logs" next to the exe) and to stderr (visible when started from a console).
/// </summary>
internal static class PrettyLog
{
    private const string Icons = "→↻✔!✖·▌";

    /// <summary>One styled line (icon + text) for any raw message.</summary>
    public static string Format(string? raw)
    {
        string t = (raw ?? "").Trim();
        if (t.Length == 0) return "·";
        if (Icons.Contains(t[0])) return t; // already styled (the HTTP handler does this itself)

        var step = Regex.Match(t, @"^===\s*(.*?)\s*===\.?$");
        if (step.Success)
        {
            string s = step.Groups[1].Value;
            return (s.StartsWith("Login complete", StringComparison.OrdinalIgnoreCase) ? "✔ " : "▌ ") + s;
        }

        string l = t.ToLowerInvariant();
        if (l.Contains("failed") || l.Contains("could not") || l.Contains("ignoring") || l.Contains("falling back")
            || l.Contains("answered 401") || l.Contains("expired") || l.Contains("rejected"))
            return "! " + t;
        if (l.Contains("succeeded") || l.Contains("cache hit") || l.Contains("loaded cached") || l.Contains("acquired")
            || l.Contains("cached to") || l.Contains("cache saved") || l.Contains("login complete"))
            return "✔ " + t;
        return "· " + t;
    }

    /// <summary>A logger for <c>TeamsSession.SetLogger</c> / <c>OutlookSession.SetLogger</c> style callbacks.</summary>
    public static Action<string> Sink(string tag) => raw =>
    {
        string line = Format(raw);
        try { Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {tag,-7}│ {line}"); } catch { /* no console (WinExe) */ }
        try
        {
            // Successful HTTP calls and the cookie-jar dumps of the login are only written when verbose logging is on
            // (GTA_VERBOSE_LOG=1); everything else always.
            bool okCall = line.StartsWith("→") && Regex.IsMatch(line, @"\s[23]\d\d\s+\d+ms$");
            bool cookieDump = raw.Contains("[cookie jar @") || raw.Contains("HttpOnly=");
            if (okCall || cookieDump) SessionFileLogger.LogVerbose(tag.ToUpperInvariant(), line);
            else SessionFileLogger.Log(tag.ToUpperInvariant(), line);
        }
        catch { /* logging must never break a call */ }
    };
}
