using System.Text;
using System.Text.Json;

namespace GTA.Tools.Impl.Teams.Native;

/// <summary>
/// The tokens and ids the native (no web view) Teams calling client needs. They come from the SAME login the chat / calendar tools already use
/// (no extra sign-in): the ic3 token is the one the Teams web client uses for Trouter, the registrar and the call API.
/// See GTA.App.Teams\Ui\Meeting\NATIVE.md.
/// </summary>
public sealed class NativeTokens
{
    /// <summary>Entra token, aud = https://ic3.teams.office.com, scp = Teams.AccessAsUser.All. Used for Trouter, registrar, flightproxy call API.</summary>
    public string ChatToken { get; init; } = "";

    /// <summary>Entra token, aud = https://api.spaces.skype.com. Used for the middle tier (create a Meet-now meeting).</summary>
    public string SpacesToken { get; init; } = "";

    public string Region { get; init; } = "";          // "apac"
    public string Partition { get; init; } = "";       // "apac01"
    public string MiddleTierBaseUrl { get; init; } = ""; // "https://teams.cloud.microsoft/api/mt/apac"
    public string ObjectId { get; init; } = "";
    public string TenantId { get; init; } = "";
    public string DisplayName { get; init; } = "";
}

public static class TeamsNativeAuth
{
    /// <summary>Logs in (token cache first, password last) and returns the tokens. Never prints a token.</summary>
    public static Task<NativeTokens> GetAsync()
        => TeamsSession.RunAsync(c =>
        {
            if (c.Region == null || string.IsNullOrEmpty(c.ChatSvcAccessToken) || string.IsNullOrEmpty(c.SpacesAccessToken))
                throw new InvalidOperationException("Teams is signed in, but the chat or spaces token is missing (token cache without spaces token?). Delete Credentials\\teams_token_cache.json and try again.");

            return Task.FromResult(new NativeTokens
            {
                ChatToken = c.ChatSvcAccessToken!,
                SpacesToken = c.SpacesAccessToken!,
                Region = c.Region.Region,
                Partition = c.Region.Partition,
                MiddleTierBaseUrl = c.Region.MiddleTierBaseUrl,
                ObjectId = c.ObjectId ?? Claim(c.SpacesAccessToken!, "oid"),
                TenantId = c.TenantId ?? Claim(c.SpacesAccessToken!, "tid"),
                DisplayName = Claim(c.SpacesAccessToken!, "name"),
            });
        });

    private static string Claim(string jwt, string name)
    {
        try
        {
            string p = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
            p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
            using JsonDocument d = JsonDocument.Parse(Convert.FromBase64String(p));
            return d.RootElement.TryGetProperty(name, out JsonElement v) ? v.ToString() : "";
        }
        catch { return ""; }
    }
}
