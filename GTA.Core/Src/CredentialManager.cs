using System.Text.Json.Nodes;

namespace GTA.Core;

/// <summary>
/// Known account kinds. Values are resolved from init.ini (cred_&lt;kind&gt;_id / _password) first.
/// Every service has its OWN account. An account can optionally reuse another one through the "usesame" link (see CredentialManager).
/// </summary>
public enum AccountKind
{
    /// <summary>The Outlook mailbox login (key name "primaryaccount"). Also read by IBM Cloud to get its one-time-password e-mails.</summary>
    PrimaryAccount,

    /// <summary>Old "mail account" (cloud login). Only a fallback for <see cref="IbmCloud"/> now.</summary>
    MailAccount,

    /// <summary>IBM Cloud login (e-mail + password). Falls back to <see cref="MailAccount"/> when not set.</summary>
    IbmCloud,

    /// <summary>OLD shared Teams + Box login. Only a migration fallback for <see cref="Teams"/> and <see cref="Box"/>.</summary>
    TeamsBox,

    /// <summary>Microsoft Teams login (own e-mail + password). Falls back to the old <see cref="TeamsBox"/> entry when not set.</summary>
    Teams,

    /// <summary>Box login (own e-mail + password). Falls back to the old <see cref="TeamsBox"/> entry when not set.</summary>
    Box,

    /// <summary>SMC login (own ID + password).</summary>
    Smc,
}

/// <summary>One loaded (Id, Password) pair. ToString() never prints the password.</summary>
public sealed class AccountCredential
{
    public string Id { get; set; } = "";
    public string Password { get; set; } = "";

    public override string ToString() => $"{Id} (password redacted)";
}

/// <summary>
/// Loads account credentials: init.ini first, then a JSON file in the Credentials folder next to the exe.
///
/// "Reuse" link: if the key cred_&lt;name&gt;_usesame is set (for example cred_teamsbox_usesame = "primaryaccount"),
/// the account does not have its own id/password. It uses the id/password of the account named in the link.
/// The link is followed at load time, so a later change of the source account is used automatically.
/// </summary>
public static class CredentialManager
{
    private const string FolderName = "Credentials";

    /// <summary>Longest chain of links we follow (A reuses B, B reuses C ...). Protects against a loop in a hand-edited file.</summary>
    private const int MaxLinkDepth = 5;

    /// <summary>AppContext.BaseDirectory\Credentials (runtime session/token cache folder).</summary>
    public static string CredentialsFolder => Path.Combine(AppContext.BaseDirectory, FolderName);

    /// <summary>Settings key that holds the link of an account, e.g. cred_teamsbox_usesame.</summary>
    public static string LinkKey(string accountName) => "cred_" + accountName.ToLowerInvariant() + "_usesame";

    public static AccountCredential Load(AccountKind kind)
    {
        string name = kind.ToString();
        string? fallback = kind switch
        {
            AccountKind.IbmCloud => nameof(AccountKind.MailAccount),
            // Teams and Box no longer fall back to the Outlook account. Only the OLD shared "teamsbox" entry is
            // used when the new own entry is empty, so an existing setup keeps working until the user re-enters it.
            AccountKind.Teams => nameof(AccountKind.TeamsBox),
            AccountKind.Box   => nameof(AccountKind.TeamsBox),
            _ => null,
        };

        // Old setups (init.ini of the developer, or a .dat from an older release) only know the old accounts.
        if (fallback != null && !IsConfigured(name))
            name = fallback;

        return Load(name);
    }

    /// <summary>Load an account by name.</summary>
    public static AccountCredential Load(string accountFileName) => Load(accountFileName, 0);

    /// <summary>True when the account has an own id/password, a reuse link, or a credential file. Never throws.</summary>
    public static bool IsConfigured(string accountFileName)
    {
        string lower = accountFileName.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(InitSettings.Get(LinkKey(lower)))) return true;

        string prefix = "cred_" + lower + "_";
        if (!string.IsNullOrWhiteSpace(InitSettings.Get(prefix + "id")) &&
            !string.IsNullOrWhiteSpace(InitSettings.Get(prefix + "password")))
            return true;

        try { return File.Exists(Path.Combine(CredentialsFolder, accountFileName + ".json")); }
        catch { return false; }
    }

    private static AccountCredential Load(string accountFileName, int depth)
    {
        string prefix = "cred_" + accountFileName.ToLowerInvariant() + "_";

        // Reuse link: take the credential of another account.
        string link = InitSettings.Get(LinkKey(accountFileName)).Trim();
        if (link.Length > 0 && !string.Equals(link, accountFileName, StringComparison.OrdinalIgnoreCase))
        {
            if (depth >= MaxLinkDepth)
                throw new InvalidOperationException(
                    $"Credential \"{accountFileName}\" reuses \"{link}\", but the links go around in a circle. " +
                    "Open Settings and choose \"Enter manually\" for one of them.");
            try
            {
                return Load(link, depth + 1);
            }
            catch (FileNotFoundException ex)
            {
                throw new FileNotFoundException(
                    $"Credential \"{accountFileName}\" is set to reuse \"{link}\", but \"{link}\" is not set. " +
                    "Open Settings (left side, under \"Task\") and enter it.",
                    ex.FileName, ex);
            }
        }

        string iniId = InitSettings.Get(prefix + "id");
        string iniPw = InitSettings.Get(prefix + "password");
        if (!string.IsNullOrWhiteSpace(iniId) && !string.IsNullOrWhiteSpace(iniPw))
            return new AccountCredential { Id = iniId, Password = iniPw };

        string path = Path.Combine(CredentialsFolder, accountFileName + ".json");

        if (!File.Exists(path))
        {
#if CO_WORKER_USE
            throw new FileNotFoundException(
                $"Credential for \"{accountFileName}\" is not set. Open Settings (left side, under \"Task\") and enter it.",
                path);
#else
            throw new FileNotFoundException(
                $"Credential not found: set \"{prefix}id\" and \"{prefix}password\" in Config\\init.ini, " +
                $"or create \"{path}\" shaped like: {{ \"Id\": \"user@example.com\", \"Password\": \"...\" }}",
                path);
#endif
        }

        string json;
        try { json = File.ReadAllText(path); }
        catch (Exception ex) { throw new IOException($"Could not read credential file \"{path}\": {ex.Message}", ex); }

        // JsonNode instead of JsonSerializer.Deserialize<T>: no reflection needed.
        AccountCredential? cred;
        try
        {
            var obj = JsonNode.Parse(json) as JsonObject;
            cred = obj is null ? null : new AccountCredential
            {
                Id       = ReadCaseInsensitive(obj, "Id"),
                Password = ReadCaseInsensitive(obj, "Password"),
            };
        }
        catch (Exception ex) { throw new InvalidDataException($"Credential file \"{path}\" is not valid JSON: {ex.Message}", ex); }

        if (cred is null || string.IsNullOrWhiteSpace(cred.Id) || string.IsNullOrWhiteSpace(cred.Password))
            throw new InvalidDataException($"Credential file \"{path}\" is missing a non-empty \"Id\" and/or \"Password\" field.");

        return cred;
    }

    private static string ReadCaseInsensitive(JsonObject obj, string name)
    {
        foreach (var kv in obj)
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value?.ToString() ?? "";
        return "";
    }
}
