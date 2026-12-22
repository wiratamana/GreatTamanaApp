using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GTA.Core
{
    /// <summary>One snapshot of the VPN state of this PC.</summary>
    public sealed record VpnStatus(bool Active, string Kind, string AdapterName, string AdapterDescription, string Address)
    {
        public static readonly VpnStatus None = new(false, "", "", "", "");

        public override string ToString() =>
            Active ? $"{Kind} connected: {AdapterName} ({AdapterDescription}), IP {Address}" : "no VPN detected";
    }

    /// <summary>
    /// PASSIVE VPN detection (GlobalProtect first, other VPN clients too). Nothing is started, nothing is installed.
    /// It only reads the Windows network adapter list: a VPN is "connected" when its virtual adapter is Up and has a real IP.
    /// GlobalProtect shows up as the adapter "PANGP Virtual Ethernet Adapter ..." (Up only while the tunnel is connected).
    /// The result is cached for a few seconds and is refreshed at once when Windows reports a network change
    /// (so connect / disconnect of the VPN is noticed within about 2 seconds, without polling).
    /// Event <see cref="Changed"/> fires when the VPN goes up, goes down, or the adapter / IP changes.
    /// </summary>
    public static class VpnMonitor
    {
        private static readonly string[] GlobalProtectMarkers = { "pangp", "globalprotect", "palo alto" };

        private static readonly string[] OtherVpnMarkers =
        {
            "vpn", "anyconnect", "forticlient", "fortinet", "wireguard", "openvpn", "tap-windows",
            "pulse secure", "juniper", "nordlynx", "zscaler",
        };

        private const int MaxAgeMs = 5_000;

        private static readonly object _gate = new();
        private static VpnStatus _current = VpnStatus.None;
        private static long _checkedAtMs = long.MinValue / 2;
        private static bool _hooked;
        private static int _debounceCounter;

        /// <summary>Raised (on a thread-pool thread) when the VPN state changed. Handlers must not throw (exceptions are swallowed).</summary>
        public static event Action<VpnStatus>? Changed;

        /// <summary>Starts listening to Windows network-change events. Safe to call many times. Also done lazily by <see cref="Current"/>.</summary>
        public static void Start()
        {
            lock (_gate)
            {
                if (_hooked) return;
                _hooked = true;
            }

            try
            {
                NetworkChange.NetworkAddressChanged      += (_, _) => OnNetworkChanged();
                NetworkChange.NetworkAvailabilityChanged += (_, _) => OnNetworkChanged();
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogVerbose("VPN", "could not hook network change events (TTL polling still works): " + ex.Message);
            }

            Refresh();
        }

        /// <summary>The VPN state (cached for a few seconds). Cheap enough to call on every HTTP request.</summary>
        public static VpnStatus Current
        {
            get
            {
                if (!_hooked) Start();
                if (Environment.TickCount64 - Volatile.Read(ref _checkedAtMs) > MaxAgeMs) Refresh();
                return _current;
            }
        }

        /// <summary>Reads the adapters now, updates the cache, raises <see cref="Changed"/> when something changed.</summary>
        public static VpnStatus Refresh()
        {
            VpnStatus fresh = Detect();
            VpnStatus old;
            lock (_gate)
            {
                old = _current;
                _current = fresh;
                Volatile.Write(ref _checkedAtMs, Environment.TickCount64);
            }

            bool changed = old.Active != fresh.Active
                           || (fresh.Active && (old.AdapterName != fresh.AdapterName || old.Address != fresh.Address));
            if (changed)
            {
                SessionFileLogger.Log("VPN", fresh.Active ? "VPN UP: " + fresh : "VPN DOWN (was: " + old + ")");
                VpnRouting.ForgetProxyProbes();
                Action<VpnStatus>? handlers = Changed;
                if (handlers != null)
                {
                    _ = Task.Run(() =>
                    {
                        try { handlers(fresh); } catch { /* a listener must never break the network layer */ }
                    });
                }
            }
            return fresh;
        }

        private static void OnNetworkChanged()
        {
            // Windows sends bursts of events while a VPN connects. Wait until it is quiet, then look once.
            int ticket = Interlocked.Increment(ref _debounceCounter);
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500).ConfigureAwait(false);
                if (ticket != Volatile.Read(ref _debounceCounter)) return;
                VpnRouting.ForgetProxyProbes();
                Refresh();
            });
        }

        private static VpnStatus Detect()
        {
            VpnStatus? other = null;
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    string text = (nic.Description + " " + nic.Name).ToLowerInvariant();
                    bool isGp = ContainsAny(text, GlobalProtectMarkers);
                    bool isOther = !isGp && (ContainsAny(text, OtherVpnMarkers) || nic.NetworkInterfaceType == NetworkInterfaceType.Ppp);
                    if (!isGp && !isOther) continue;

                    string? address = FirstRealAddress(nic);
                    if (address == null) continue; // adapter is "Up" but has no IP yet: tunnel is not ready

                    var status = new VpnStatus(true, isGp ? "GlobalProtect" : "VPN", nic.Name, nic.Description, address);
                    if (isGp) return status;   // GlobalProtect wins
                    other ??= status;
                }
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogVerbose("VPN", "adapter scan failed: " + ex.Message);
            }
            return other ?? VpnStatus.None;
        }

        private static bool ContainsAny(string text, string[] markers)
        {
            foreach (string m in markers)
                if (text.Contains(m, StringComparison.Ordinal)) return true;
            return false;
        }

        private static string? FirstRealAddress(NetworkInterface nic)
        {
            foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
            {
                IPAddress a = ua.Address;
                if (IPAddress.IsLoopback(a)) continue;
                if (a.AddressFamily == AddressFamily.InterNetworkV6 && (a.IsIPv6LinkLocal || a.IsIPv6Multicast)) continue;
                if (a.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] b = a.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue; // APIPA = no real address
                }
                return a.ToString();
            }
            return null;
        }
    }

    /// <summary>
    /// The routing decision "through the corporate proxy, or straight through the VPN tunnel", made per request.
    /// Same idea as Chrome's proxy fallback ("PROXY x; DIRECT"): Windows still decides WHICH proxy (static / PAC / auto-detect),
    /// this class only decides, while a VPN is connected, whether that proxy really WORKS for the destination host.
    ///   • setting OFF, or no VPN connected  → nothing changes (exactly the old behaviour).
    ///   • VPN connected, proxy works        → use the proxy (NTLM with the Windows login, as before).
    ///   • VPN connected, proxy does NOT work → go DIRECT (the VPN adapter carries the traffic).
    /// "Works" is tested END TO END, per destination host: a real HEAD request through the proxy (CONNECT tunnel + NTLM login).
    /// A plain TCP connect to the proxy port is NOT enough: over a VPN the proxy port is often open, but the proxy answers
    /// "503 Service Unavailable" to the CONNECT of an outside host. That was the old bug (VPN detected, LLM call still got 503).
    /// If the proxy fails AND a direct connection to the host also fails, the proxy is kept (nothing better to try).
    /// A real failure of a call ("proxy tunnel ... 503", see <see cref="VpnFailoverHandler"/>) switches that host to direct for a while.
    /// </summary>
    public static class VpnRouting
    {
        private const int ProbeTimeoutMs      = 2500;   // TCP connect
        private const int EndToEndTimeoutMs   = 8000;   // HEAD through the proxy
        private const int ReachableTtlMs      = 60_000;
        private const int UnreachableTtlMs    = 10_000;
        private const int ManualReachableTtlMs   = 60_000;
        private const int ManualUnreachableTtlMs = 30_000;
        private const int AfterFailurePenaltyMs = 60_000; // after a real proxy failure: no proxy for this host for this long

        private sealed class ProbeEntry
        {
            public readonly object Lock = new();
            public volatile bool Known;
            public volatile bool Reachable;   // true = "use the proxy"
            public long CheckedAtMs;
            public long BadUntilMs;           // real failure seen: do not use the proxy until this tick
            public volatile string Why = "";  // last probe result in words (for the log / Features window)
            public int Revalidating;
        }

        private static readonly ConcurrentDictionary<string, ProbeEntry> _probes = new();

        /// <summary>True when the VPN-aware routing is switched ON in Settings AND a VPN is connected right now.</summary>
        public static bool IsArmed => FeatureFlags.VpnAwareProxyEnabled && VpnMonitor.Current.Active;

        /// <summary>Decision for one request: true = ignore the proxy and connect directly.</summary>
        public static bool ShouldGoDirect(Uri? proxy, Uri destination)
        {
            if (proxy == null || proxy.Equals(destination)) return false; // already direct
            if (!IsArmed) return false;
            if (proxy.IsLoopback) return false;                          // local relay / local tool: never override
            return !IsProxyUsable(proxy, destination);
        }

        // ───────────── MANUAL PROXY (Settings): route number 1 ─────────────

        /// <summary>
        /// True (and the proxy) when the user's MANUAL proxy must carry this request: it is enabled in Settings, the host is not on the
        /// Windows bypass list (internal hosts stay direct), and a real test request through it works. Otherwise false, and the caller
        /// continues with the normal order (Windows proxy auto lookup, then the VPN rules). Works with or without a VPN.
        /// </summary>
        internal static bool TryUseManualProxy(IWebProxy windows, Uri destination, out Uri proxy)
        {
            proxy = null!;
            try
            {
                Uri? manual = VpnFallbackProxyStore.GetUri();
                if (manual == null || destination.IsLoopback) return false;
                if (InWindowsBypassList(destination)) return false;   // NOT windows.IsBypassed(): that is also true when Windows has no proxy at all
                if (!IsManualProxyWorking(manual, destination)) return false;
                proxy = manual;
                return true;
            }
            catch { return false; }
        }

        /// <summary>One sentence for the Settings / Features window.</summary>
        public static string DescribeManual()
        {
            Uri? manual = VpnFallbackProxyStore.GetUri();
            return manual == null ? "Manual proxy: off." : $"Manual proxy: ON ({manual.Host}:{manual.Port}), used first.";
        }

        // The Windows "do not use a proxy for these addresses" list (Internet Options > Connections > LAN settings > Advanced).
        // IWebProxy.IsBypassed cannot be used for this: HttpWindowsProxy answers true for EVERY host when Windows has no proxy configured.
        private static string[] _bypassList = Array.Empty<string>();
        private static long _bypassLoadedMs = long.MinValue / 2;

        private static bool InWindowsBypassList(Uri destination)
        {
            if (Environment.TickCount64 - Volatile.Read(ref _bypassLoadedMs) > 30_000)
            {
                var list = new List<string>();
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                        if (key?.GetValue("ProxyOverride") is string v)
                            list.AddRange(v.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    }
                }
                catch { }
                _bypassList = list.ToArray();
                Volatile.Write(ref _bypassLoadedMs, Environment.TickCount64);
            }

            string host = destination.Host.ToLowerInvariant();
            foreach (string raw in _bypassList)
            {
                string e = raw.ToLowerInvariant();
                if (e == "<local>")
                {
                    if (!host.Contains('.') && !host.Contains(':')) return true;
                    continue;
                }
                int scheme = e.IndexOf("://", StringComparison.Ordinal);
                if (scheme >= 0) e = e[(scheme + 3)..];
                e = System.Text.RegularExpressions.Regex.Replace(e, @":\d+$", "");
                if (e.Length == 0) continue;
                string pattern = "^" + System.Text.RegularExpressions.Regex.Escape(e).Replace("\\*", ".*") + "$";
                try { if (System.Text.RegularExpressions.Regex.IsMatch(host, pattern)) return true; } catch { }
            }
            return false;
        }

        private static bool IsManualProxyWorking(Uri proxy, Uri destination)
        {
            string key = "M|" + KeyOf(proxy, destination);
            ProbeEntry entry = _probes.GetOrAdd(key, _ => new ProbeEntry());

            if (Environment.TickCount64 < Interlocked.Read(ref entry.BadUntilMs)) return false; // a real call just failed through it

            if (!entry.Known)
            {
                lock (entry.Lock)
                {
                    if (!entry.Known) RunManualProbe(entry, proxy, destination);
                }
                return entry.Reachable;
            }

            long age = Environment.TickCount64 - Interlocked.Read(ref entry.CheckedAtMs);
            long ttl = entry.Reachable ? ManualReachableTtlMs : ManualUnreachableTtlMs;
            if (age > ttl && Interlocked.CompareExchange(ref entry.Revalidating, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    try { RunManualProbe(entry, proxy, destination); }
                    finally { Volatile.Write(ref entry.Revalidating, 0); }
                });
            }
            return entry.Reachable;
        }

        // One TCP check per proxy (not per host), cached for 20 s: a dead manual proxy must not cost 5 s for EVERY new host.
        private static readonly ConcurrentDictionary<string, (bool Ok, long AtMs)> _manualPort = new();

        private static bool ManualPortOpen(Uri proxy)
        {
            string key = proxy.Host.ToLowerInvariant() + ":" + proxy.Port;
            if (_manualPort.TryGetValue(key, out var c) && Environment.TickCount64 - c.AtMs < 20_000) return c.Ok;
            bool ok = TryConnect(proxy.Host, proxy.Port) || TryConnect(proxy.Host, proxy.Port);
            _manualPort[key] = (ok, Environment.TickCount64);
            return ok;
        }

        private static void RunManualProbe(ProbeEntry entry, Uri proxy, Uri destination)
        {
            bool wasKnown = entry.Known;
            bool before = entry.Reachable;

            string why;
            bool ok = ManualPortOpen(proxy);
            if (!ok) why = "proxy port is not reachable from this PC (name not found, no route, or blocked)";
            else ok = ProbeViaProxy(proxy, destination, out why);

            entry.Reachable = ok;
            entry.Why = (ok ? "manual proxy used: " : "manual proxy NOT used: ") + why;
            Interlocked.Exchange(ref entry.CheckedAtMs, Environment.TickCount64);
            entry.Known = true;

            if (!wasKnown || before != ok)
            {
                SessionFileLogger.Log("VPN", ok
                    ? $"Manual proxy {proxy.Host}:{proxy.Port} works for {destination.Host} ({why}) -> calls go through it (priority 1)."
                    : $"Manual proxy {proxy.Host}:{proxy.Port} does NOT work for {destination.Host} ({why}) -> falling back to the Windows proxy lookup.");
            }
        }

        /// <summary>Forget all cached probe results (called when the network changed). The next request probes again.</summary>
        public static void ForgetProxyProbes() { _probes.Clear(); _overrides.Clear(); _manualPort.Clear(); }

        private static string KeyOf(Uri proxy, Uri destination) =>
            proxy.Host.ToLowerInvariant() + ":" + proxy.Port + ">" + destination.Host.ToLowerInvariant() + ":" + destination.Port;

        /// <summary>Proxy port only (plain TCP connect). Kept for callers that have no destination. Prefer <see cref="IsProxyUsable"/>.</summary>
        public static bool IsProxyReachable(Uri proxy) => TryConnect(proxy.Host, proxy.Port) || TryConnect(proxy.Host, proxy.Port);

        /// <summary>True when <paramref name="proxy"/> really carries traffic to <paramref name="destination"/> (end-to-end test, cached).</summary>
        public static bool IsProxyUsable(Uri proxy, Uri destination)
        {
            string key = KeyOf(proxy, destination);
            ProbeEntry entry = _probes.GetOrAdd(key, _ => new ProbeEntry());

            if (Environment.TickCount64 < Interlocked.Read(ref entry.BadUntilMs)) return false; // a real call just failed through this proxy

            if (!entry.Known)
            {
                // First look at this proxy + host: the caller waits (once), later calls never wait.
                lock (entry.Lock)
                {
                    if (!entry.Known) RunProbe(entry, proxy, destination, key);
                }
                return entry.Reachable;
            }

            long age = Environment.TickCount64 - Interlocked.Read(ref entry.CheckedAtMs);
            long ttl = entry.Reachable ? ReachableTtlMs : UnreachableTtlMs;
            if (age > ttl && Interlocked.CompareExchange(ref entry.Revalidating, 1, 0) == 0)
            {
                // Old answer is still returned at once; a fresh one is fetched in the background.
                _ = Task.Run(() =>
                {
                    try { RunProbe(entry, proxy, destination, key); }
                    finally { Volatile.Write(ref entry.Revalidating, 0); }
                });
            }
            return entry.Reachable;
        }

        /// <summary>
        /// A real call through the proxy failed (e.g. "The proxy tunnel request ... failed with status code '503'").
        /// While a VPN is armed and a direct connection to the host works, this host goes DIRECT for the next minute,
        /// so the retry of the caller does not hit the same broken proxy again.
        /// </summary>
        public static void NoteProxyFailure(Uri destination, string reason)
        {
            try
            {
                Uri? manual = VpnFallbackProxyStore.GetUri();
                if (manual != null)
                {
                    Uri? current = SystemProxy.GetProxyUri(destination);
                    if (current != null && current.Host.Equals(manual.Host, StringComparison.OrdinalIgnoreCase) && current.Port == manual.Port)
                    {
                        // The manual proxy refused a real call: leave it for a minute, the Windows proxy lookup takes over.
                        ProbeEntry me = _probes.GetOrAdd("M|" + KeyOf(manual, destination), _ => new ProbeEntry());
                        Interlocked.Exchange(ref me.BadUntilMs, Environment.TickCount64 + AfterFailurePenaltyMs);
                        SessionFileLogger.Log("VPN", $"Manual proxy {manual.Host}:{manual.Port} FAILED a call to {destination.Host} ({reason}) -> the Windows proxy lookup is used for the next minute.");
                        return;
                    }
                }

                if (!IsArmed) return;
                Uri? proxy = SystemProxy.GetProxyUri(destination);
                if (proxy == null || proxy.IsLoopback) return; // already direct

                string key = KeyOf(proxy, destination);
                ProbeEntry entry = _probes.GetOrAdd(key, _ => new ProbeEntry());
                if (Environment.TickCount64 < Interlocked.Read(ref entry.BadUntilMs)) return; // already marked

                if (!TryConnect(destination.Host, destination.Port))
                {
                    SessionFileLogger.Log("VPN", $"proxy {proxy.Host}:{proxy.Port} failed for {destination.Host} ({reason}), but a direct connection fails too -> staying on the proxy.");
                    return;
                }

                entry.Reachable = false;
                entry.Known = true;
                Interlocked.Exchange(ref entry.CheckedAtMs, Environment.TickCount64);
                Interlocked.Exchange(ref entry.BadUntilMs, Environment.TickCount64 + AfterFailurePenaltyMs);
                SessionFileLogger.Log("VPN", $"VPN connected, call through proxy {proxy.Host}:{proxy.Port} to {destination.Host} FAILED ({reason}) -> next calls go DIRECT through the VPN tunnel.");
            }
            catch { /* never break the caller */ }
        }

        // host -> proxy that must be used for it (found after the direct VPN route answered with a firewall block page)
        private static readonly ConcurrentDictionary<string, (Uri Proxy, long Until)> _overrides = new(StringComparer.OrdinalIgnoreCase);
        private const int OverrideTtlMs = 60 * 60 * 1000;

        /// <summary>True (and the proxy) when this host was switched to a proxy because the direct VPN route is blocked. Only while a VPN is armed.</summary>
        public static bool TryGetOverride(Uri destination, out Uri proxy)
        {
            proxy = null!;
            if (_overrides.IsEmpty) return false;
            if (!_overrides.TryGetValue(destination.Host, out var o) || Environment.TickCount64 >= o.Until) return false;
            if (!IsArmed) return false;
            proxy = o.Proxy;
            return true;
        }

        /// <summary>
        /// A call that went DIRECT through the VPN got a firewall "Web Page Blocked" page (HTML) instead of an answer from the API.
        /// A TCP connect cannot see this (the firewall blocks at HTTP level). So: look for a proxy that can carry the call
        /// (the one Windows says for this host; if Windows says "no proxy" while on the VPN: init.ini "vpn_fallback_proxy", the proxy
        /// still stored in the Windows Internet settings even when switched off, or the proxies named in the PAC file),
        /// TEST each one end to end, and switch this host to the first one that works (for 1 hour, or until the network changes).
        /// Returns true when the answer was such a block page.
        /// </summary>
        public static bool NoteBlockPage(Uri destination, string? contentType, string body, out string outcome)
        {
            outcome = "";
            try
            {
                bool html = (contentType ?? "").Contains("html", StringComparison.OrdinalIgnoreCase) || body.TrimStart().StartsWith("<", StringComparison.Ordinal);
                bool blocked = body.Contains("blocked", StringComparison.OrdinalIgnoreCase) || body.Contains("access denied", StringComparison.OrdinalIgnoreCase)
                               || body.Contains("not allowed", StringComparison.OrdinalIgnoreCase) || body.Contains("forbidden", StringComparison.OrdinalIgnoreCase);
                if (!html || !blocked) return false;
                if (!IsArmed) { outcome = "no VPN is armed, so no route change"; return true; }
                if (TryGetOverride(destination, out Uri already)) { outcome = $"already switched to proxy {already.Host}:{already.Port}"; return true; } // this answer was in flight

                SessionFileLogger.Log("VPN", $"{destination.Host}: the answer is a firewall block page, not the API. Route was: {Explain(destination)}. Looking for a proxy that works ...");

                var candidates = new List<Uri>();
                Uri? configured = SystemProxy.GetConfiguredProxyUri(destination);
                if (configured != null) candidates.Add(configured);
                foreach (Uri c in DiscoverFallbackProxies())
                    if (!candidates.Any(x => x.Host.Equals(c.Host, StringComparison.OrdinalIgnoreCase) && x.Port == c.Port)) candidates.Add(c);

                var tried = new List<string>();
                foreach (Uri proxy in candidates)
                {
                    if (proxy.IsLoopback) continue;
                    string label = proxy.Host + ":" + proxy.Port;
                    if (!(TryConnect(proxy.Host, proxy.Port) || TryConnect(proxy.Host, proxy.Port))) { tried.Add(label + " (port not reachable)"); continue; }
                    if (!ProbeViaProxy(proxy, destination, out string why)) { tried.Add(label + " (" + why + ")"); continue; }

                    _overrides[destination.Host] = (proxy, Environment.TickCount64 + OverrideTtlMs);
                    SessionFileLogger.Log("VPN", $"{destination.Host}: the direct VPN route is BLOCKED by a firewall; proxy {label} works -> next calls go through the proxy.");
                    outcome = $"switched to proxy {label} (it carried a test request)";
                    return true;
                }

                string triedText = tried.Count == 0 ? "no proxy known: Windows has none, Settings / init.ini have no fallback proxy, no saved proxy / PAC found" : "tried: " + string.Join("; ", tried);
                outcome = "NO proxy works from here (" + triedText + ")";
                SessionFileLogger.Log("VPN", $"{destination.Host} is blocked by the network firewall on the direct VPN route, and no proxy works from here ({triedText}). " +
                                             "Ask the network team to allow this host over the VPN, or enter a fallback proxy in Settings (or vpn_fallback_proxy in init.ini).");
                return true;
            }
            catch { return false; }
        }

        /// <summary>Proxy addresses that Windows does not use right now but that may be the corporate proxy (never hard-coded).</summary>
        private static List<Uri> DiscoverFallbackProxies()
        {
            var list = new List<Uri>();
            void Add(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string v = part;
                    int eq = v.IndexOf('=');
                    if (eq > 0)
                    {
                        if (v.StartsWith("socks", StringComparison.OrdinalIgnoreCase)) continue;
                        v = v[(eq + 1)..];
                    }
                    if (!v.Contains("://", StringComparison.Ordinal)) v = "http://" + v;
                    if (Uri.TryCreate(v, UriKind.Absolute, out Uri? u) && !u.IsLoopback && u.Port > 0
                        && !list.Any(x => x.Host.Equals(u.Host, StringComparison.OrdinalIgnoreCase) && x.Port == u.Port))
                        list.Add(u);
                }
            }

            try { Add(VpnFallbackProxyStore.Get()); } catch { }                 // typed in Settings (co-worker build)
            try { Add(InitSettings.Get("vpn_fallback_proxy")); } catch { }      // init.ini

            if (OperatingSystem.IsWindows())
            {
                string? pac = null;
                foreach (var (hive, path) in new[]
                {
                    (Microsoft.Win32.Registry.CurrentUser,  @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"),
                    (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings"),
                    (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings"),
                })
                {
                    try
                    {
                        using var key = hive.OpenSubKey(path);
                        if (key == null) continue;
                        // ProxyServer stays in the registry even when "ProxyEnable" is 0 (typical on the VPN / at home).
                        Add(key.GetValue("ProxyServer") as string);
                        pac ??= key.GetValue("AutoConfigURL") as string;
                    }
                    catch { }
                }

                if (!string.IsNullOrWhiteSpace(pac) && pac.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string script = Task.Run(async () =>
                        {
                            using var h = new HttpClientHandler { UseProxy = false };
                            using var http = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(5) };
                            return await http.GetStringAsync(pac).ConfigureAwait(false);
                        }).GetAwaiter().GetResult();
                        int n = 0;
                        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(script, @"\bPROXY\s+([A-Za-z0-9._\-]+:\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        {
                            Add(m.Groups[1].Value);
                            if (++n >= 6) break;
                        }
                    }
                    catch { /* PAC not reachable from here: the other sources still count */ }
                }
            }
            return list;
        }

        /// <summary>Settings "Test" button: does <paramref name="proxy"/> carry a real request to <paramref name="destination"/> (tunnel + Windows login)?</summary>
        public static bool TestProxy(Uri proxy, Uri destination, out string detail)
        {
            if (!(TryConnect(proxy.Host, proxy.Port) || TryConnect(proxy.Host, proxy.Port)))
            {
                detail = $"cannot open {proxy.Host}:{proxy.Port} from this PC (name not found, no route, or blocked)";
                return false;
            }
            return ProbeViaProxy(proxy, destination, out detail);
        }

        /// <summary>One line: why this host goes through the proxy or direct right now (for logs).</summary>
        public static string Explain(Uri destination)
        {
            try
            {
                if (VpnFallbackProxyStore.GetUri() is Uri man && _probes.TryGetValue("M|" + KeyOf(man, destination), out ProbeEntry? me) && me.Known)
                    return me.Reachable ? $"manual proxy {man.Host}:{man.Port} (priority 1)" : $"manual proxy not used ({me.Why}); then the Windows lookup";
                if (TryGetOverride(destination, out Uri forced)) return $"proxy {forced.Host}:{forced.Port} (direct VPN route is blocked by a firewall)";
                Uri? proxy = SystemProxy.GetConfiguredProxyUri(destination);
                if (proxy == null) return "Windows has no proxy for this host -> direct";
                if (!_probes.TryGetValue(KeyOf(proxy, destination), out ProbeEntry? e) || !e.Known)
                    return $"Windows proxy {proxy.Host}:{proxy.Port}, not tested yet" + (IsArmed ? "" : " (no VPN armed -> proxy)");
                return $"Windows proxy {proxy.Host}:{proxy.Port}; {e.Why}";
            }
            catch (Exception ex) { return "route unknown: " + ex.Message; }
        }

        private static void RunProbe(ProbeEntry entry, Uri proxy, Uri destination, string key)
        {
            bool wasKnown = entry.Known;
            bool before = entry.Reachable;

            string why = "";
            bool useProxy = TryConnect(proxy.Host, proxy.Port) || TryConnect(proxy.Host, proxy.Port); // two tries: single SYNs stall on this network
            if (!useProxy) why = "proxy port is not reachable";
            else useProxy = ProbeViaProxy(proxy, destination, out why);

            if (!useProxy && !TryConnect(destination.Host, destination.Port))
            {
                // Direct does not work either: going direct would not help. Keep the proxy.
                useProxy = true;
                why += "; a direct connection to the host fails too, so the proxy is kept";
            }

            entry.Reachable = useProxy;
            entry.Why = (useProxy ? "proxy used: " : "direct used: ") + why;
            Interlocked.Exchange(ref entry.CheckedAtMs, Environment.TickCount64);
            entry.Known = true;

            if (!wasKnown || before != useProxy)
            {
                SessionFileLogger.Log("VPN", useProxy
                    ? $"VPN connected, proxy {key} works ({why}) -> traffic goes through the proxy."
                    : $"VPN connected, proxy {key} does NOT work ({why}) -> traffic goes DIRECT through the VPN tunnel.");
            }
        }

        /// <summary>One real HEAD request through the proxy (CONNECT tunnel + NTLM). True when the proxy carried it (any answer from the host counts).</summary>
        private static bool ProbeViaProxy(Uri proxy, Uri destination, out string detail)
        {
            try
            {
                string result = Task.Run(async () =>
                {
                    using var handler = new SocketsHttpHandler
                    {
                        Proxy                    = new WebProxy(proxy) { Credentials = CredentialCache.DefaultCredentials },
                        UseProxy                 = true,
                        DefaultProxyCredentials  = CredentialCache.DefaultCredentials,
                        ConnectTimeout           = TimeSpan.FromMilliseconds(ProbeTimeoutMs),
                        PooledConnectionLifetime = TimeSpan.FromSeconds(1),
                    };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(EndToEndTimeoutMs) };
                    var target = new UriBuilder(destination.Scheme, destination.Host, destination.Port).Uri;
                    using var req = new HttpRequestMessage(HttpMethod.Head, target);
                    try
                    {
                        using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                        int code = (int)resp.StatusCode;
                        // https: a CONNECT failure throws, so any response is the HOST answering. http: the proxy itself may answer 5xx.
                        if (destination.Scheme == Uri.UriSchemeHttp && code is 502 or 503 or 504)
                            return "FAIL:proxy answered HTTP " + code;
                        return "OK:HTTP " + code;
                    }
                    catch (Exception ex)
                    {
                        for (Exception? e = ex; e != null; e = e.InnerException)
                        {
                            if (e is HttpRequestException hre)
                            {
                                // The tunnel was built and the host answered badly (TLS inspection, protocol): the PROXY works.
                                if (hre.HttpRequestError is HttpRequestError.SecureConnectionError or HttpRequestError.HttpProtocolError
                                    or HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded)
                                    return "OK:" + hre.HttpRequestError;
                                return "FAIL:" + (hre.StatusCode.HasValue ? $"proxy tunnel HTTP {(int)hre.StatusCode.Value}" : hre.HttpRequestError.ToString()) + " (" + hre.Message + ")";
                            }
                        }
                        return "FAIL:" + ex.GetType().Name + " (" + ex.Message + ")";
                    }
                }).GetAwaiter().GetResult();

                detail = result[(result.IndexOf(':') + 1)..];
                return result.StartsWith("OK:", StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static bool TryConnect(string host, int port)
        {
            try
            {
                return Task.Run(async () =>
                {
                    using var cts = new CancellationTokenSource(ProbeTimeoutMs);
                    using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                    return socket.Connected;
                }).GetAwaiter().GetResult();
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Put around the SocketsHttpHandler of a client that uses <see cref="SystemProxy.CreateWebProxy"/>.
    /// When a call fails because the PROXY refused the tunnel (e.g. "503 Service Unavailable" on CONNECT) while a VPN is connected,
    /// it tells <see cref="VpnRouting"/>, so the retry of the caller goes direct through the VPN instead of hitting the same proxy again.
    /// The exception is rethrown unchanged (the caller keeps its own retry logic).
    /// </summary>
    public sealed class VpnFailoverHandler : DelegatingHandler
    {
        public VpnFailoverHandler(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (request.RequestUri != null &&
                                                  (ex.HttpRequestError == HttpRequestError.ProxyTunnelError ||
                                                   ex.Message.Contains("proxy tunnel", StringComparison.OrdinalIgnoreCase)))
            {
                VpnRouting.NoteProxyFailure(request.RequestUri,
                    ex.StatusCode.HasValue ? $"proxy tunnel HTTP {(int)ex.StatusCode.Value}" : "proxy tunnel error");
                throw;
            }
        }
    }

    /// <summary>
    /// Wraps another IWebProxy (Windows system proxy, PAC, or a fixed proxy) and adds the VPN routing of <see cref="VpnRouting"/>.
    /// When the VPN routing is not armed it is a pure pass-through.
    /// </summary>
    internal sealed class VpnAwareProxy : IWebProxy
    {
        private readonly IWebProxy _inner;

        public VpnAwareProxy(IWebProxy inner) => _inner = inner;

        public IWebProxy Inner => _inner;

        public ICredentials? Credentials
        {
            get => _inner.Credentials;
            set => _inner.Credentials = value;
        }

        public Uri? GetProxy(Uri destination)
        {
            if (VpnRouting.TryUseManualProxy(_inner, destination, out Uri manual)) return manual;   // priority 1 (Settings)
            if (VpnRouting.TryGetOverride(destination, out Uri forced)) return forced;
            Uri? proxy = _inner.GetProxy(destination);
            return VpnRouting.ShouldGoDirect(proxy, destination) ? null : proxy;
        }

        public bool IsBypassed(Uri host)
        {
            if (VpnRouting.TryUseManualProxy(_inner, host, out _)) return false;
            if (VpnRouting.TryGetOverride(host, out _)) return false;
            if (_inner.IsBypassed(host)) return true;
            if (!VpnRouting.IsArmed) return false; // fast path: no VPN, nothing to decide
            return VpnRouting.ShouldGoDirect(_inner.GetProxy(host), host);
        }
    }
}
