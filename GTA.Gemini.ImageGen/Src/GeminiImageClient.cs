using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using GTA.Core;

namespace GTA.Gemini.ImageGen;

/// <summary>One in-memory WebP q80 reference image ready to upload to Gemini.</summary>
public sealed record ReferenceImagePayload(
    string FileName,
    byte[] WebpBytes,
    int    Width,
    int    Height,
    int    OriginalBytesLength);

/// <summary>Result of a single image generation call (purely in memory — nothing written to disk).</summary>
public sealed record ImageGenResult(
    bool              Success,
    EncodedWebpImage? WebpImage,
    string?           RawMimeType,
    string?           ModelText,
    double            ElapsedSeconds,
    string?           Error);

/// <summary>
/// Self-contained Gemini Image Generation client using the REST v1beta generateContent endpoint.
/// Uses GTA.Core's AppConfig.GEMINI_API_KEY and SystemProxy (Windows SSO + VPN-aware + fast TCP race).
/// </summary>
public static class GeminiImageClient
{
    public const string ModelId              = "gemini-nano-banana-3";
    public const string ModelDisplayName     = "nano banana 3";
    public const string AspectRatioApi       = "1:1";
    public const string AspectRatioDisplay   = "1x1";
    public const string ImageSize            = "1K";
    public const int    ReferenceWebpQuality = 80;
    public const int    OutputWebpQuality    = 90;

    private const string EndpointTemplate =
        "https://generativelanguage.googleapis.com/v1beta/models/{0}:generateContent";

    public static async Task<ImageGenResult> GenerateAsync(
        string                               prompt,
        IReadOnlyList<ReferenceImagePayload> references,
        CancellationToken                    ct = default)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(prompt))
            return Fail(sw, "Prompt cannot be empty.");

        string apiKey = AppConfig.GEMINI_API_KEY;
        if (string.IsNullOrWhiteSpace(apiKey))
            return Fail(sw, "gemini_api_key is empty in Config\\init.ini.");

        // Build request parts: WebP q80 reference images FIRST, text prompt AFTER.
        var parts = new JsonArray();
        foreach (ReferenceImagePayload r in references)
        {
            parts.Add(new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = "image/webp",
                    ["data"]     = Convert.ToBase64String(r.WebpBytes),
                }
            });
        }
        parts.Add(new JsonObject { ["text"] = prompt.Trim() });

        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["parts"] = parts }),
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("IMAGE"),
                ["imageConfig"] = new JsonObject
                {
                    ["aspectRatio"] = AspectRatioApi,
                    ["imageSize"]   = ImageSize,
                }
            }
        };

        string url = string.Format(EndpointTemplate, ModelId);
        SessionFileLogger.Log($"[ImageGen] Requesting {ModelId} ({AspectRatioApi}, refs={references.Count}, promptLen={prompt.Trim().Length})");

        using var handler = new SocketsHttpHandler
        {
            Proxy                   = SystemProxy.CreateWebProxy(),
            UseProxy                = true,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            ConnectTimeout          = TimeSpan.FromSeconds(AppConfig.CONNECT_TIMEOUT_SECONDS),
            ConnectCallback         = (ctx, token) => SystemProxy.RaceConnectAsync(ctx.DnsEndPoint, token),
        };

        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(300),
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

        string rawJson;
        int statusCode;
        try
        {
            using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            statusCode = (int)resp.StatusCode;
            rawJson    = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail(sw, "Generation cancelled.");
        }
        catch (Exception ex)
        {
            string msg = ex.InnerException?.Message ?? ex.Message;
            SessionFileLogger.Log($"[ImageGen] HTTP error: {msg}");
            return Fail(sw, $"Network error: {msg}");
        }

        JsonNode? root = null;
        try { root = JsonNode.Parse(rawJson); }
        catch { /* handled below */ }

        if (statusCode < 200 || statusCode >= 300 || root is null)
        {
            string apiMsg = root?["error"]?["message"]?.GetValue<string>()
                            ?? Clip(rawJson, 500);
            SessionFileLogger.Log($"[ImageGen] API failed HTTP {statusCode}: {apiMsg}");
            return Fail(sw, $"Gemini API error (HTTP {statusCode}): {apiMsg}");
        }

        byte[]? rawImageBytes = null;
        string? rawMime       = null;
        string? modelText     = null;

        JsonArray? respParts = root["candidates"]?[0]?["content"]?["parts"]?.AsArray();
        if (respParts != null)
        {
            foreach (JsonNode? part in respParts)
            {
                if (part is null) continue;
                JsonNode? inl = part["inlineData"] ?? part["inline_data"];
                string? b64   = inl?["data"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(b64) && rawImageBytes == null)
                {
                    try { rawImageBytes = Convert.FromBase64String(b64); }
                    catch { /* malformed base64 */ }
                    rawMime = inl?["mimeType"]?.GetValue<string>()
                           ?? inl?["mime_type"]?.GetValue<string>();
                }
                else if (part["text"]?.GetValue<string>() is { Length: > 0 } t)
                {
                    modelText = string.IsNullOrEmpty(modelText) ? t : modelText + "\n" + t;
                }
            }
        }

        if (rawImageBytes == null || rawImageBytes.Length == 0)
        {
            string? finish   = root["candidates"]?[0]?["finishReason"]?.GetValue<string>();
            string? feedback = root["promptFeedback"]?.ToJsonString();
            var details = new StringBuilder("No image was returned by Gemini.");
            if (!string.IsNullOrWhiteSpace(finish))    details.Append($" FinishReason: {finish}.");
            if (!string.IsNullOrWhiteSpace(modelText)) details.Append($" Model text: {Clip(modelText, 300)}");
            if (!string.IsNullOrWhiteSpace(feedback))  details.Append($" Feedback: {Clip(feedback, 300)}");
            SessionFileLogger.Log($"[ImageGen] Empty image response: {details}");
            return Fail(sw, details.ToString());
        }

        // Convert strictly in memory to WebP quality 90 (never write to disk).
        EncodedWebpImage webp;
        try
        {
            webp = WebpImageConverter.ConvertToWebp(rawImageBytes, OutputWebpQuality);
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log($"[ImageGen] WebP q90 conversion failed: {ex.Message}");
            return Fail(sw, $"Image received ({rawImageBytes.Length / 1024.0:F1} KB), but WebP q90 conversion failed: {ex.Message}");
        }

        sw.Stop();
        SessionFileLogger.Log(
            $"[ImageGen] OK in {sw.Elapsed.TotalSeconds:F1}s — {webp.Width}x{webp.Height}, " +
            $"raw {rawImageBytes.Length / 1024.0:F1} KB ({rawMime ?? "?"}) -> WebP q{OutputWebpQuality} {webp.WebpBytes.Length / 1024.0:F1} KB");

        return new ImageGenResult(
            Success:        true,
            WebpImage:      webp,
            RawMimeType:    rawMime,
            ModelText:      modelText,
            ElapsedSeconds: sw.Elapsed.TotalSeconds,
            Error:          null);
    }

    private static ImageGenResult Fail(Stopwatch sw, string error)
    {
        sw.Stop();
        return new ImageGenResult(false, null, null, null, sw.Elapsed.TotalSeconds, error);
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "(empty)" : (s.Length <= max ? s : s[..max] + "…");
}
