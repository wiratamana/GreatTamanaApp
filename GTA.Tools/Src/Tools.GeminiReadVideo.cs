using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace GTA.Tools
{
    /// <summary>
    /// read_video — lets the GEMINI model watch a local video file. Gemini only: for Claude / GPT the tool refuses
    /// (and it is never in their tool array: see [NotFindableByAi], the tag that no agent uses, and the provider check below).
    ///
    /// How it works: the file is uploaded with the Gemini Files API (resumable upload, wait until ACTIVE) and the tool returns
    ///   [ { type:"video", source:{ type:"file_uri", media_type, uri, fps?, start_offset_sec?, end_offset_sec? } }, { type:"text", ... } ]
    /// Two consumers turn that block into the right request:
    ///   • GeminiTranslator (Gemini as the main chat, generateContent API)  → a fileData part + videoMetadata
    ///   • GeminiSummon     (summon_gemini sessions, Interactions API)      → a { type:"video", uri, processing } block
    /// The video block is removed from the chat history after the model has seen it (see AgenticLoop.RedactProcessedImages).
    /// Local files only. No URLs.
    /// </summary>
    internal static class ToolsGeminiReadVideo
    {
        private const long MaxVideoBytes = 2L * 1024 * 1024 * 1024;          // Files API: 2 GB per file
        private const int  MaxWaitActiveMs = 300_000;                         // wait for "ACTIVE" (video indexing)
        private static readonly TimeSpan UploadReuse = TimeSpan.FromHours(47); // the server keeps a file for 48 hours

        // Same unchanged file asked again (another question, another fps, parallel Gemini sessions) → no second upload.
        private static readonly ConcurrentDictionary<string, (string Uri, DateTime At)> Uploaded = new();

        /// <summary>MIME type by extension (spellings of Google's video guide). Null = not supported.</summary>
        private static string? MimeFor(string ext) => ext.ToLowerInvariant() switch
        {
            ".mp4"            => "video/mp4",
            ".webm"           => "video/webm",
            ".mov"            => "video/quicktime",
            ".mpeg"           => "video/mpeg",
            ".mpg"            => "video/mpg",
            ".avi"            => "video/avi",
            ".wmv"            => "video/wmv",
            ".flv"            => "video/x-flv",
            ".3gp" or ".3gpp" => "video/3gpp",
            _                 => null,
        };

        [ToolTag("gemini_video")]   // no agent has this tag: the Gemini chat adds the tool itself (LlmChatWindow.RunLlmAsync)
        [NotFindableByAi]
        [ToolInfo(
            name: "read_video",
            description:
                "Watch a LOCAL video file (no URLs). The video is attached to the conversation so you can see the frames and hear " +
                "the audio. Supported: .mp4 .webm .mov .mpeg .mpg .avi .wmv .flv .3gp, up to 2 GB (a big file takes a while to " +
                "upload). By default frames are sampled at 1 FPS plus audio, so fast motion can be missed: for fast action pass a " +
                "higher 'fps' (max 24, costs more tokens); for a long video pass a lower 'fps' or only a short clip with " +
                "'start_offset' / 'end_offset'. Refer to moments as MM:SS. The video may be dropped from the conversation " +
                "after your next step: write down what you need from it, or call read_video again later.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the video file (e.g. C:\\videos\\demo.mp4).",
            required: true)]
        [Parameter(index: 1, name: "fps",
            type: "number",
            description: "Optional. Frames per second to look at: greater than 0 and at most 24. Default 1.",
            required: false)]
        [Parameter(index: 2, name: "start_offset",
            type: "number",
            description: "Optional. Watch only from this second of the video.",
            required: false)]
        [Parameter(index: 3, name: "end_offset",
            type: "number",
            description: "Optional. Watch only until this second of the video (must be greater than start_offset).",
            required: false)]
        public static object ReadVideo(JsonObject input)
        {
            if (!string.Equals(GTA.Tools.ToolRegistry.CurrentProvider, "Gemini", StringComparison.OrdinalIgnoreCase))
                return "Error: read_video works only with the Gemini model. It is not available for " +
                       $"{GTA.Tools.ToolRegistry.CurrentProvider ?? "this model"}. " +
                       "To have a video watched, use the summon_gemini tool and give the video path in its task.";

            string path = (input["path"]?.GetValue<string>() ?? "").Trim().Trim('"');
            if (path.Length == 0)
                return "Error: 'path' is missing.";
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return "Error: read_video reads local files only. URLs are not supported.";
            if (Directory.Exists(path))
                return $"Error: '{path}' is a directory, not a video file.";
            if (!File.Exists(path))
                return $"Error: Video file not found at '{path}'.";

            string ext  = Path.GetExtension(path);
            string? mime = MimeFor(ext);
            if (mime == null)
                return $"Error: '{ext}' is not a supported video format. Supported: mp4, webm, mov, mpeg, mpg, avi, wmv, flv, 3gp.";

            var info = new FileInfo(path);
            if (info.Length == 0)
                return $"Error: '{path}' is an empty file (0 bytes).";
            if (info.Length > MaxVideoBytes)
                return $"Error: '{path}' is {info.Length / (1024 * 1024)} MB. The limit is 2 GB.";

            double? fps   = OptionalNumber(input, "fps");
            double? start = OptionalNumber(input, "start_offset");
            double? end   = OptionalNumber(input, "end_offset");
            if (fps is not null && !(fps > 0 && fps <= 24))
                return $"Error: 'fps' must be greater than 0 and at most 24, got {fps.Value.ToString(CultureInfo.InvariantCulture)}.";
            if (start is < 0) return "Error: 'start_offset' must be 0 or more.";
            if (end   is < 0) return "Error: 'end_offset' must be 0 or more.";
            if (start is not null && end is not null && end <= start)
                return "Error: 'end_offset' must be greater than 'start_offset'.";

            string apiKey = GeminiVideoHelper.DefaultApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
                return "Error: read_video needs 'gemini_api_key' in Config\\init.ini, but it is empty.";

            string uri;
            try
            {
                uri = UploadOrReuse(path, info, mime, apiKey);
            }
            catch (Exception ex)
            {
                return $"Error: the video could not be uploaded to Gemini: {ex.Message}";
            }

            var source = new JsonObject
            {
                ["type"]       = "file_uri",
                ["media_type"] = mime,
                ["uri"]        = uri,
            };
            if (fps   is { } f) source["fps"]              = f;
            if (start is { } s) source["start_offset_sec"] = s;
            if (end   is { } e) source["end_offset_sec"]   = e;

            string clip = start is null && end is null
                ? ""
                : $", only seconds {(start ?? 0).ToString("0.###", CultureInfo.InvariantCulture)} to " +
                  (end is { } en ? en.ToString("0.###", CultureInfo.InvariantCulture) : "the end");

            return new JsonArray
            {
                new JsonObject { ["type"] = "video", ["source"] = source },
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"[read_video: '{Path.GetFileName(path)}' ({info.Length / 1024.0 / 1024.0:F1} MB) is attached to this message " +
                               $"as a video. Frames are sampled at {(fps ?? 1).ToString("0.###", CultureInfo.InvariantCulture)} FPS{clip}. " +
                               "If you miss detail in fast motion, call read_video again with a higher fps (max 24) and/or a short clip.]",
                },
            };
        }

        private static string UploadOrReuse(string path, FileInfo info, string mime, string apiKey)
        {
            string key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{mime}";
            if (Uploaded.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < UploadReuse)
                return hit.Uri;

            GTA.Tools.ToolRegistry.ReportProgress($"Uploading {Path.GetFileName(path)} ({info.Length / 1024.0 / 1024.0:F1} MB) to Gemini…");

            var (fileUri, fileName) = GeminiVideoHelper.UploadAsync(path, mime, apiKey).GetAwaiter().GetResult();

            GTA.Tools.ToolRegistry.ReportProgress("Waiting until Gemini has processed the video…");
            GeminiVideoHelper.WaitForActiveAsync(fileName, apiKey, MaxWaitActiveMs).GetAwaiter().GetResult();

            Uploaded[key] = (fileUri, DateTime.UtcNow);
            return fileUri;
        }

        /// <summary>The input was already converted by ToolRegistry.CoerceInput ("number" parameters). Null = not given.</summary>
        private static double? OptionalNumber(JsonObject input, string name)
        {
            if (input[name] is not JsonValue v) return null;
            if (v.TryGetValue(out double d)) return d;
            if (v.TryGetValue(out int i))    return i;      // a number made in code is not always a double
            if (v.TryGetValue(out long l))   return l;
            if (v.TryGetValue(out string? s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)) return p;
            return null;
        }
    }
}
