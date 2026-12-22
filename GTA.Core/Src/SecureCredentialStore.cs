#if CO_WORKER_USE
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace GTA.Core;

/// <summary>Result of loading one of the two encrypted credential files.</summary>
public enum SecureStoreStatus
{
    /// <summary>Load() was not called yet.</summary>
    NotLoaded,
    /// <summary>File read, authenticated and decrypted.</summary>
    Ok,
    /// <summary>The file does not exist.</summary>
    Missing,
    /// <summary>File exists but is damaged, was changed, or was built with a different key.</summary>
    Corrupt,
}

/// <summary>
/// CO_WORKER_USE only. Holds the two encrypted credential files in memory. Both use the same format and key.
///
///   Credentialspp_credentials.dat   Written by the BUILD (tools\Pack-CoWorkerConfig.ps1). READ-ONLY for the app.
///                                     Holds the keys the app itself needs: azure_key, azure_anthropic_endpoint, gemini_api_key.
///                                     The LLM works from this file alone.
///   Credentials\my_credentials.dat    Written by the APP (Settings window). The login of each service the user types in.
///                                     OPTIONAL: if it does not exist the app still works. It is created on the first Save.
///                                     It is never shipped to co-workers.
///
/// File format (written by tools\Pack-CoWorkerConfig.ps1 AND by this class - keep both in sync):
///   "GTAC" (4 bytes) | version = 1 (1 byte) | IV (16 bytes) | AES-256-CBC/PKCS7 ciphertext | HMAC-SHA256 tag (32 bytes)
///   The tag covers every byte before it (encrypt-then-MAC). Plain text inside = UTF-8 JSON object { "key": "value", ... }.
///   encKey = HMAC-SHA256(masterKey, "GTA|enc|v1"), macKey = HMAC-SHA256(masterKey, "GTA|mac|v1").
///
/// HONEST LIMIT: masterKey is compiled into the exe (build_secrets\CoWorkerKey.g.cs). That keeps the secrets
/// out of plain text, away from casual copy/paste, grep, and file-share leaks. It does NOT stop someone who
/// reverse-engineers the exe: the key must be inside the exe for the app to decrypt without user input.
/// </summary>
public static class SecureCredentialStore
{
    /// <summary>The USER file (Settings window writes it). Optional.</summary>
    public const string FileName = "my_credentials.dat";

    /// <summary>The APP file (the build writes it). Holds the API keys. The app never writes it.</summary>
    public const string AppFileName = "app_credentials.dat";

    /// <summary>
    /// Every service has its own login fields: Jira, Outlook ("primaryaccount"), Teams, IBM Cloud, Box.
    /// Each one can optionally REUSE the login of another one (cred_&lt;name&gt;_usesame).
    /// </summary>
    public static readonly string[] UserAccountNames =
    {
        "jiraapitoken", "primaryaccount", "teams", "ibmcloud", "box",
    };

    /// <summary>
    /// Keys the user types in the Settings window (my_credentials.dat). Only these keys are read from / written to that file:
    /// anything else inside it (for example the azure_key of an OLD release, or the removed SMC account) is ignored and dropped on the next Save.
    /// The *_usesame keys are the "Same as ..." choice of each account in Settings.
    /// cred_teamsbox_* is the OLD shared Teams + Box login, kept only as a migration fallback.
    /// </summary>
    public static readonly string[] UserCredentialKeys =
    {
        "cred_jiraapitoken_id",    "cred_jiraapitoken_password",    "cred_jiraapitoken_usesame",
        "cred_primaryaccount_id",  "cred_primaryaccount_password",  "cred_primaryaccount_usesame",
        "cred_teams_id",           "cred_teams_password",           "cred_teams_usesame",
        "cred_ibmcloud_id",        "cred_ibmcloud_password",        "cred_ibmcloud_usesame",
        "cred_box_id",             "cred_box_password",             "cred_box_usesame",
        "cred_teamsbox_id",        "cred_teamsbox_password",        "cred_teamsbox_usesame",
    };

    /// <summary>
    /// Keys of app_credentials.dat. Keep this list in sync with $AppCredentialKeys in tools\Pack-CoWorkerConfig.ps1.
    /// gemini_api_key is optional (may be empty); azure_* are required by the build.
    /// </summary>
    public static readonly string[] AppCredentialKeys =
    {
        "azure_key", "azure_anthropic_endpoint", "gemini_api_key",
    };

    private static readonly byte[] Magic = { (byte)'G', (byte)'T', (byte)'A', (byte)'C' };
    private const byte FormatVersion = 1;
    private const int IvLength = 16;
    private const int TagLength = 32;

    private static readonly object _lock = new();

    // my_credentials.dat (user)
    private static Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private static SecureStoreStatus _status = SecureStoreStatus.NotLoaded;
    private static string _statusMessage = "Not loaded.";

    // app_credentials.dat (build)
    private static Dictionary<string, string> _appValues = new(StringComparer.OrdinalIgnoreCase);
    private static SecureStoreStatus _appStatus = SecureStoreStatus.NotLoaded;
    private static string _appStatusMessage = "Not loaded.";

    private static long _version;

    /// <summary>Credentials\my_credentials.dat</summary>
    public static string FilePath => Path.Combine(CredentialManager.CredentialsFolder, FileName);

    /// <summary>Credentials\app_credentials.dat</summary>
    public static string AppFilePath => Path.Combine(CredentialManager.CredentialsFolder, AppFileName);

    /// <summary>State of my_credentials.dat (the USER file). Missing is normal: the file is optional.</summary>
    public static SecureStoreStatus Status { get { EnsureLoaded(); return _status; } }

    /// <summary>Human-readable result of loading my_credentials.dat (safe to show or log; never contains secrets).</summary>
    public static string StatusMessage { get { EnsureLoaded(); return _statusMessage; } }

    /// <summary>State of app_credentials.dat (the APP file). Anything but Ok means the AI cannot be called.</summary>
    public static SecureStoreStatus AppStatus { get { EnsureLoaded(); return _appStatus; } }

    /// <summary>Human-readable result of loading app_credentials.dat (never contains secrets).</summary>
    public static string AppStatusMessage { get { EnsureLoaded(); return _appStatusMessage; } }

    /// <summary>Changes every time the in-memory values change. InitSettings uses it to refresh its cache.</summary>
    public static long Version { get { EnsureLoaded(); return _version; } }

    /// <summary>
    /// True when any account of the Settings window has no credential yet.
    /// An account that reuses another account (cred_&lt;name&gt;_usesame) counts as filled.
    /// </summary>
    public static bool UserCredentialsIncomplete()
    {
        EnsureLoaded();
        lock (_lock)
        {
            foreach (string name in UserAccountNames)
            {
                if (_values.TryGetValue(CredentialManager.LinkKey(name), out string? link) && !string.IsNullOrWhiteSpace(link))
                    continue;
                if (!_values.TryGetValue("cred_" + name + "_id", out string? id) || string.IsNullOrWhiteSpace(id) ||
                    !_values.TryGetValue("cred_" + name + "_password", out string? pw) || string.IsNullOrWhiteSpace(pw))
                    return true;
            }
            return false;
        }
    }

    /// <summary>Value of a USER credential (my_credentials.dat) or an APP key (app_credentials.dat). "" when not set.</summary>
    public static string Get(string key)
    {
        EnsureLoaded();
        lock (_lock)
        {
            if (_values.TryGetValue(key, out string? v) && v.Length > 0) return v;
            return _appValues.TryGetValue(key, out string? a) ? a : "";
        }
    }

    /// <summary>Copy of all values of both files. Used by InitSettings to overlay them on init.ini. App keys win over user-file keys.</summary>
    public static Dictionary<string, string> Snapshot()
    {
        EnsureLoaded();
        lock (_lock)
        {
            var all = new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _appValues)
                if (kv.Value.Length > 0 || !all.ContainsKey(kv.Key))
                    all[kv.Key] = kv.Value;
            return all;
        }
    }

    private static void EnsureLoaded()
    {
        if (_status == SecureStoreStatus.NotLoaded) Load();
    }

    /// <summary>Reads, authenticates and decrypts both files. Never throws.</summary>
    public static void Load()
    {
        lock (_lock)
        {
            // Set first: nothing below may recurse into EnsureLoaded().
            _status = SecureStoreStatus.Corrupt;
            _appStatus = SecureStoreStatus.Corrupt;
            _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _appValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _version++;

            // ── app_credentials.dat ──
            string appPath = AppFilePath;
            if (!File.Exists(appPath))
            {
                _appStatus = SecureStoreStatus.Missing;
                _appStatusMessage = $"App credential file not found: {appPath}. The AI cannot be called without it.";
            }
            else if (TryReadFile(appPath, out var appTable, out string appError))
            {
                foreach (var kv in appTable)
                    if (Array.Exists(AppCredentialKeys, k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase)))
                        _appValues[kv.Key] = kv.Value;
                _appStatus = SecureStoreStatus.Ok;
                _appStatusMessage = $"Loaded {_appValues.Count} app key(s) from {appPath}";
            }
            else
            {
                _appStatus = SecureStoreStatus.Corrupt;
                _appStatusMessage = $"App credential file \"{appPath}\" could not be read: {appError}";
            }

            // ── my_credentials.dat (optional) ──
            string path = FilePath;
            if (!File.Exists(path))
            {
                _status = SecureStoreStatus.Missing;
                _statusMessage = $"No personal credential file yet ({path}). It is created when you save credentials in Settings.";
            }
            else if (TryReadFile(path, out var table, out string error))
            {
                foreach (var kv in table)
                    if (Array.Exists(UserCredentialKeys, k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase)))
                        _values[kv.Key] = kv.Value;
                _status = SecureStoreStatus.Ok;
                _statusMessage = $"Loaded {_values.Count} value(s) from {path}";
            }
            else
            {
                _status = SecureStoreStatus.Corrupt;
                _statusMessage = $"Credential file \"{path}\" could not be read: {error}";
            }
        }
    }

    private static bool TryReadFile(string path, out Dictionary<string, string> table, out string error)
    {
        table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = "";
        try
        {
            byte[] blob = File.ReadAllBytes(path);
            byte[] plain = Decrypt(blob);
            try { table = ParseJson(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Merges <paramref name="updates"/> into the user values, re-encrypts everything and replaces
    /// Credentials\my_credentials.dat (created if it does not exist). Keys that are not user-credential keys are ignored:
    /// the app keys live in app_credentials.dat and are never written here.
    /// A file that cannot be read is first copied to my_credentials.dat.&lt;time&gt;.bak, then replaced
    /// (it holds only what the user typed, so the user can re-enter it).
    /// </summary>
    public static void Save(IReadOnlyDictionary<string, string> updates)
    {
        lock (_lock)
        {
            EnsureLoaded();
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            if (_status == SecureStoreStatus.Corrupt && File.Exists(path))
            {
                string backup = $"{path}.{DateTime.Now:yyyyMMdd-HHmmss}.bak";
                File.Copy(path, backup, overwrite: true);
            }

            var merged = new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in updates)
                if (Array.Exists(UserCredentialKeys, k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase)))
                    merged[kv.Key] = kv.Value ?? "";

            var obj = new JsonObject();
            foreach (var kv in merged)
                obj[kv.Key] = kv.Value;

            byte[] plain = Encoding.UTF8.GetBytes(obj.ToJsonString());
            byte[] blob;
            try { blob = Encrypt(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }

            // Write to a temp file first, then replace: a crash can never leave a half-written .dat behind.
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, blob);
            File.Move(tmp, path, overwrite: true);

            _values = merged;
            _status = SecureStoreStatus.Ok;
            _version++;
            _statusMessage = $"Saved {merged.Count} value(s) to {path}";
        }
    }

    // ── Crypto ────────────────────────────────────────────────────────────────

    private static (byte[] enc, byte[] mac) DeriveKeys()
    {
        byte[] master = CoWorkerKeyMaterial.Get();
        try
        {
            return (HMACSHA256.HashData(master, Encoding.UTF8.GetBytes("GTA|enc|v1")),
                    HMACSHA256.HashData(master, Encoding.UTF8.GetBytes("GTA|mac|v1")));
        }
        finally { CryptographicOperations.ZeroMemory(master); }
    }

    private static byte[] Encrypt(byte[] plain)
    {
        var (encKey, macKey) = DeriveKeys();
        try
        {
            byte[] iv = RandomNumberGenerator.GetBytes(IvLength);
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Key = encKey;
            byte[] cipher = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);

            int bodyLen = Magic.Length + 1 + IvLength + cipher.Length;
            byte[] blob = new byte[bodyLen + TagLength];
            Buffer.BlockCopy(Magic, 0, blob, 0, Magic.Length);
            blob[Magic.Length] = FormatVersion;
            Buffer.BlockCopy(iv, 0, blob, Magic.Length + 1, IvLength);
            Buffer.BlockCopy(cipher, 0, blob, Magic.Length + 1 + IvLength, cipher.Length);

            byte[] tag = HMACSHA256.HashData(macKey, new ReadOnlySpan<byte>(blob, 0, bodyLen));
            Buffer.BlockCopy(tag, 0, blob, bodyLen, TagLength);
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    private static byte[] Decrypt(byte[] blob)
    {
        int minLength = Magic.Length + 1 + IvLength + 16 + TagLength;
        if (blob.Length < minLength)
            throw new InvalidDataException("file is too short.");
        for (int i = 0; i < Magic.Length; i++)
            if (blob[i] != Magic[i])
                throw new InvalidDataException("not a GTA credential file.");
        if (blob[Magic.Length] != FormatVersion)
            throw new InvalidDataException($"unsupported file version {blob[Magic.Length]}.");

        var (encKey, macKey) = DeriveKeys();
        try
        {
            int bodyLen = blob.Length - TagLength;
            byte[] expected = HMACSHA256.HashData(macKey, new ReadOnlySpan<byte>(blob, 0, bodyLen));
            if (!CryptographicOperations.FixedTimeEquals(expected, new ReadOnlySpan<byte>(blob, bodyLen, TagLength)))
                throw new InvalidDataException("integrity check failed (file was changed, damaged, or built with a different key).");

            int cipherStart = Magic.Length + 1 + IvLength;
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Key = encKey;
            return aes.DecryptCbc(
                new ReadOnlySpan<byte>(blob, cipherStart, bodyLen - cipherStart),
                new ReadOnlySpan<byte>(blob, Magic.Length + 1, IvLength),
                PaddingMode.PKCS7);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    // JsonNode only (no reflection serializer).
    private static Dictionary<string, string> ParseJson(byte[] utf8)
    {
        var node = JsonNode.Parse(utf8) as JsonObject
                   ?? throw new InvalidDataException("decrypted content is not a JSON object.");
        var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in node)
            table[kv.Key] = kv.Value?.ToString() ?? "";
        return table;
    }
}
#endif
