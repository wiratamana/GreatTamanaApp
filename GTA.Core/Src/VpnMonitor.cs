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
    /// this class only decides, while a VPN is connected, whether that proxy can be reached at all.
    ///   • setting OFF, or no VPN connected  → nothing changes (exactly the old behaviour).
    ///   • VPN connected, proxy reachable    → use the proxy (NTLM with the Windows login, as before).
    ///   • VPN connected, proxy NOT reachable → go DIRECT (the VPN adapter carries the traffic).
    /// </summary>
    public static class VpnRouting
    {
        private const int ProbeTimeoutMs = 2500;
        private const int ReachableTtlMs = 60_000;
        private const int UnreachableTtlMs = 10_000;

        private sealed class ProbeEntry
        {
            public readonly object Lock = new();
            public volatile bool Known;
            public volatile bool Reachable;
            public long CheckedAtMs;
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
            return !IsProxyReachable(proxy);
        }

        /// <summary>Forget all cached probe results (called when the network changed). The next request probes again.</summary>
        public static void ForgetProxyProbes() => _probes.Clear();

        public static bool IsProxyReachable(Uri proxy)
        {
            string key = proxy.Host.ToLowerInvariant() + ":" + proxy.Port;
            ProbeEntry entry = _probes.GetOrAdd(key, _ => new ProbeEntry());

            if (!entry.Known)
            {
                // First look at this proxy: the caller waits (at most about 5 seconds), later calls never wait.
                lock (entry.Lock)
                {
                    if (!entry.Known) RunProbe(entry, proxy.Host, proxy.Port, key);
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
                    try { RunProbe(entry, proxy.Host, proxy.Port, key); }
                    finally { Volatile.Write(ref entry.Revalidating, 0); }
                });
            }
            return entry.Reachable;
        }

        private static void RunProbe(ProbeEntry entry, string host, int port, string key)
        {
            bool wasKnown = entry.Known;
            bool before = entry.Reachable;

            bool ok = TryConnect(host, port) || TryConnect(host, port); // two tries: single SYNs stall on this network

            entry.Reachable = ok;
            Interlocked.Exchange(ref entry.CheckedAtMs, Environment.TickCount64);
            entry.Known = true;

            if (!wasKnown || before != ok)
            {
                SessionFileLogger.Log("VPN", ok
                    ? $"VPN connected, proxy {key} is reachable -> traffic goes through the proxy."
                    : $"VPN connected, proxy {key} is NOT reachable -> traffic goes DIRECT through the VPN tunnel.");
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
            Uri? proxy = _inner.GetProxy(destination);
            return VpnRouting.ShouldGoDirect(proxy, destination) ? null : proxy;
        }

        public bool IsBypassed(Uri host)
        {
            if (_inner.IsBypassed(host)) return true;
            if (!VpnRouting.IsArmed) return false; // fast path: no VPN, nothing to decide
            return VpnRouting.ShouldGoDirect(_inner.GetProxy(host), host);
        }
    }
}
