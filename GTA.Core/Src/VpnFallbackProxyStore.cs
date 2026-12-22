using System;
using System.IO;
using System.Text;

namespace GTA.Core;

/// <summary>
/// The MANUAL PROXY a user can set in Settings (co-worker build): an address and an "enabled" tick.
///
/// When enabled it is the NUMBER 1 route for the network calls of the app (see <see cref="VpnRouting.TryUseManualProxy"/>):
/// the app tests it per host, and if it works the calls go through it. If it does not work (port closed, name not found, 503 ...)
/// the app drops to the normal order: Windows proxy auto lookup, then the VPN rules. Hosts on the Windows bypass list stay direct.
/// The same address is also tried as "fallback proxy" when the direct VPN route is answered by a firewall block page.
///
/// File: Credentials\vpn_fallback_proxy.txt  (plain text, NOT encrypted: a proxy address is not a secret).
///   line 1 = address ("" = none),  line 2 = "enabled=1" or "enabled=0".
/// It lives in the Credentials folder on purpose: that folder is kept when a PC is updated to a new release.
/// No file = the defaults below.
/// </summary>
public static class VpnFallbackProxyStore
{
    public const string FileName = "vpn_fallback_proxy.txt";

    /// <summary>Default address shown in Settings when nothing was saved yet. (The company proxy. Change it HERE if it ever moves.)</summary>
    public const string DefaultAddress = "http://proxy.hhq.suzuki.co.jp:13128";

#if CO_WORKER_USE
    /// <summary>Co-worker build: the manual proxy is used first by default (the VPN PCs have no Windows proxy).</summary>
    public const bool DefaultEnabled = true;
#else
    /// <summary>Developer build: no Settings window, so the manual proxy is off unless the file says otherwise.</summary>
    public const bool DefaultEnabled = false;
#endif

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "Credentials", FileName);

    private static readonly object _lock = new();
    private static long   _stamp = long.MinValue;
    private static string _address = DefaultAddress;
    private static bool   _enabled = DefaultEnabled;

    /// <summary>True when the manual proxy is switched on AND has a usable address.</summary>
    public static bool Enabled { get { Load(); return _enabled && _address.Length > 0; } }

    /// <summary>The ticked state only (for the Settings checkbox).</summary>
    public static bool EnabledFlag { get { Load(); return _enabled; } }

    /// <summary>The saved address as "http://host:port" ("" = none). Shown in Settings whether enabled or not.</summary>
    public static string Address { get { Load(); return _address; } }

    /// <summary>The saved address when the manual proxy is enabled, else null.</summary>
    public static Uri? GetUri()
    {
        Load();
        return _enabled && TryParse(_address, out Uri? u, out _) ? u : null;
    }

    /// <summary>Address used as fallback proxy for firewall-blocked VPN routes: "" when the manual proxy is switched off.</summary>
    public static string Get() => Enabled ? Address : "";

    private static void Load()
    {
        lock (_lock)
        {
            long stamp = 0;
            try { if (File.Exists(FilePath)) stamp = File.GetLastWriteTimeUtc(FilePath).Ticks; } catch { }
            if (stamp == _stamp) return;
            _stamp = stamp;

            _address = DefaultAddress;
            _enabled = DefaultEnabled;
            if (stamp == 0) return;

            try
            {
                string[] lines = File.ReadAllText(FilePath, Encoding.UTF8).Replace("\r", "").Split('\n');
                string first = lines.Length > 0 ? lines[0].Trim() : "";
                _address = first.Length == 0 ? "" : (TryParse(first, out Uri? u, out _) ? Format(u!) : "");
                for (int i = 1; i < lines.Length; i++)
                {
                    string l = lines[i].Trim();
                    if (l.StartsWith("enabled=", StringComparison.OrdinalIgnoreCase))
                        _enabled = l.Substring("enabled=".Length).Trim() == "1";
                }
            }
            catch
            {
                // unreadable file: keep the defaults
            }
        }
    }

    /// <summary>
    /// Accepts "host:port", "http://host:port" (and a trailing slash). Port is required.
    /// Returns false with a short reason when the text is not a usable proxy address.
    /// </summary>
    public static bool TryParse(string? text, out Uri? proxy, out string error)
    {
        proxy = null;
        error = "";
        string t = (text ?? "").Trim();
        if (t.Length == 0) { error = "empty"; return false; }
        if (!t.Contains("://", StringComparison.Ordinal)) t = "http://" + t;

        if (!Uri.TryCreate(t, UriKind.Absolute, out Uri? u) || string.IsNullOrEmpty(u.Host))
        {
            error = "not an address. Example: http://proxy.example.co.jp:13128";
            return false;
        }
        if (u.Scheme != Uri.UriSchemeHttp) { error = "only http:// proxies are supported (the proxy address, not the target)"; return false; }
        if (!t.Substring("http://".Length).Split('/')[0].Contains(':')) { error = "the port is missing. Example: proxy.example.co.jp:13128"; return false; }
        if (u.Port < 1 || u.Port > 65535) { error = "the port must be 1-65535"; return false; }
        if (u.IsLoopback) { error = "a local address cannot be the corporate proxy"; return false; }

        proxy = u;
        return true;
    }

    public static string Format(Uri u) => $"http://{u.Host}:{u.Port}";

    /// <summary>Saves address + enabled tick (the address already checked with <see cref="TryParse"/>, or empty). Throws on IO errors.</summary>
    public static void Save(string? address, bool enabled)
    {
        string t = (address ?? "").Trim();
        string normalized = "";
        if (t.Length > 0)
        {
            if (!TryParse(t, out Uri? u, out string error))
                throw new ArgumentException("Not a usable proxy address: " + error);
            normalized = Format(u!);
        }

        string path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, normalized + "\n" + "enabled=" + (enabled ? "1" : "0") + "\n", new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);

        lock (_lock) { _stamp = long.MinValue; }   // read the new file at the next access
    }
}
