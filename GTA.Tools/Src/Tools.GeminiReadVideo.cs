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
    /// How it works: normally the file is uploaded with the Gemini Files API (resumable upload, wait until ACTIVE) and the tool returns
    ///   [ { type:"video", source:{ type:"file_uri", media_type, uri, fps?, start_offset_sec?, end_offset_sec? } }, { type:"text", ... } ]
    /// For small valid videos (&lt;= 12 MB) that Gemini's Files API indexer rejects (e.g. WebM clips shorter than 0.5 s),
    /// it falls back to inline base64 ({ type:"base64", media_type, data, ... }), which Gemini's direct decoder handles cleanly.
    /// Two consumers turn that block into the right request:
    ///   • GeminiTranslator (Gemini as the main chat, generateContent API)  → fileData or inlineData + videoMetadata
    ///   • GeminiSummon     (summon_gemini sessions, Interactions API)      → { type:"video", uri|data, processing }
    /// The video block is removed from the chat history after the model has seen it (see AgenticLoop.RedactProcessedImages),
    /// and inline base64 video payloads are stripped before display/persistence (see ImageEvidenceStore.SaveAndRedact).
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

            // Sniff container header: fix unambiguous extension/container mismatches and detect sub-0.5 s WebM clips
            // (Gemini's Files API indexer rejects WebM clips shorter than 0.5 s with state=FAILED, while inline
            // base64 video decoding handles them cleanly).
            bool hasValidMagic = SniffVideoContainer(path, mime, out string effectiveMime);
            mime = effectiveMime;

            JsonObject source;
            string     attachNote = "";

            if (mime == "video/webm" &&
                info.Length <= GeminiVideoHelper.MaxInlineVideoBytes &&
                TryInspectWebmDuration(File.ReadAllBytes(path), out int webmFrames, out long webmSpanMs, out byte[]? webmBytes))
            {
                if (webmFrames == 0)
                    return $"Error: '{path}' is a WebM container with 0 video frames.";

                if (webmSpanMs < 500)
                {
                    source = new JsonObject
                    {
                        ["type"]       = "base64",
                        ["media_type"] = mime,
                        ["data"]       = Convert.ToBase64String(webmBytes!),
                    };
                    attachNote = $" (sent inline: WebM clip is only {webmSpanMs / 1000.0:0.##} s / {webmFrames} frame(s); " +
                                 "Gemini Files API rejects WebM clips under 0.5 s)";
                    goto BuildResult;
                }
            }

            try
            {
                string uri = UploadOrReuse(path, info, mime, apiKey);
                source = new JsonObject
                {
                    ["type"]       = "file_uri",
                    ["media_type"] = mime,
                    ["uri"]        = uri,
                };
            }
            catch (GeminiFileProcessingFailedException ex)
            {
                // Fallback: if Gemini's Files API indexer rejected a small, valid video container, send it inline
                // so Gemini's direct decoder can still watch it instead of failing the turn.
                if (info.Length <= GeminiVideoHelper.MaxInlineVideoBytes && hasValidMagic)
                {
                    byte[] rawBytes = File.ReadAllBytes(path);
                    source = new JsonObject
                    {
                        ["type"]       = "base64",
                        ["media_type"] = mime,
                        ["data"]       = Convert.ToBase64String(rawBytes),
                    };
                    attachNote = " (sent inline after Gemini Files API rejected server-side indexing)";
                }
                else
                {
                    string hint = !hasValidMagic
                        ? " The file header does not match a recognized video container — check that the file is not corrupted or another format."
                        : $" The file is {info.Length / 1_048_576.0:F1} MB (too large for inline fallback, max {GeminiVideoHelper.MaxInlineVideoBytes / 1_048_576} MB). Check duration (>= 0.5 s) and codec/container.";
                    return $"Error: the video could not be uploaded to Gemini: {ex.Message}{hint}";
                }
            }
            catch (Exception ex)
            {
                return $"Error: the video could not be uploaded to Gemini: {ex.Message}";
            }

        BuildResult:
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
                               $"as a video{attachNote}. Frames are sampled at {(fps ?? 1).ToString("0.###", CultureInfo.InvariantCulture)} FPS{clip}. " +
                               "If you miss detail in fast motion, call read_video again with a higher fps (max 24) and/or a short clip.]",
                },
            };
        }

        /// <summary>
        /// Checks the leading container magic bytes of a video file. Returns true when the header matches a supported
        /// video container, and corrects <paramref name="effectiveMime"/> when the container unambiguously disagrees
        /// with the file extension (e.g. an MP4 file saved with a .webm extension).
        /// </summary>
        internal static bool SniffVideoContainer(string path, string expectedMime, out string effectiveMime)
        {
            effectiveMime = expectedMime;
            try
            {
                byte[] hdr = new byte[200];
                int n;
                using (var fs = File.OpenRead(path))
                    n = fs.Read(hdr, 0, hdr.Length);
                if (n < 12) return false;

                // EBML / WebM / Matroska: 1A 45 DF A3
                if (hdr[0] == 0x1A && hdr[1] == 0x45 && hdr[2] == 0xDF && hdr[3] == 0xA3)
                {
                    effectiveMime = "video/webm";
                    return true;
                }

                // ISO BMFF (MP4 / MOV / 3GP): box type at offset 4
                if ((hdr[4] == 'f' && hdr[5] == 't' && hdr[6] == 'y' && hdr[7] == 'p') ||
                    (hdr[4] == 'm' && hdr[5] == 'o' && hdr[6] == 'o' && hdr[7] == 'v') ||
                    (hdr[4] == 'm' && hdr[5] == 'd' && hdr[6] == 'a' && hdr[7] == 't') ||
                    (hdr[4] == 'w' && hdr[5] == 'i' && hdr[6] == 'd' && hdr[7] == 'e') ||
                    (hdr[4] == 'f' && hdr[5] == 'r' && hdr[6] == 'e' && hdr[7] == 'e'))
                {
                    if (expectedMime is not ("video/mp4" or "video/quicktime" or "video/3gpp"))
                        effectiveMime = "video/mp4";
                    return true;
                }

                // RIFF .... AVI
                if (hdr[0] == 'R' && hdr[1] == 'I' && hdr[2] == 'F' && hdr[3] == 'F' &&
                    hdr[8] == 'A' && hdr[9] == 'V' && hdr[10] == 'I' && hdr[11] == ' ')
                {
                    effectiveMime = "video/avi";
                    return true;
                }

                // ASF / WMV: 30 26 B2 75 8E 66 CF 11
                if (hdr[0] == 0x30 && hdr[1] == 0x26 && hdr[2] == 0xB2 && hdr[3] == 0x75 &&
                    hdr[4] == 0x8E && hdr[5] == 0x66 && hdr[6] == 0xCF && hdr[7] == 0x11)
                {
                    effectiveMime = "video/wmv";
                    return true;
                }

                // FLV: "FLV"
                if (hdr[0] == 'F' && hdr[1] == 'L' && hdr[2] == 'V')
                {
                    effectiveMime = "video/x-flv";
                    return true;
                }

                // MPEG-PS (00 00 01 BA / B3) or MPEG-TS (0x47 sync byte at 0 and 188)
                if ((hdr[0] == 0x00 && hdr[1] == 0x00 && hdr[2] == 0x01 && (hdr[3] == 0xBA || hdr[3] == 0xB3)) ||
                    (n >= 189 && hdr[0] == 0x47 && hdr[188] == 0x47))
                {
                    if (expectedMime is not ("video/mpeg" or "video/mpg"))
                        effectiveMime = "video/mpeg";
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Fast, bounds-checked EBML scan of a WebM buffer to count frames and measure timestamp span.
        /// Stops early as soon as the span reaches 500 ms (the threshold above which Gemini Files API succeeds).
        /// Returns false if the buffer is not a parseable EBML/Segment structure.
        /// </summary>
        private static bool TryInspectWebmDuration(byte[] data, out int frameCount, out long spanMs, out byte[]? buffer)
        {
            frameCount = 0;
            spanMs     = 0;
            buffer     = data;

            if (data.Length < 12 || data[0] != 0x1A || data[1] != 0x45 || data[2] != 0xDF || data[3] != 0xA3)
                return false;

            try
            {
                int pos = 0;
                if (!TryReadVintId(data, ref pos, out uint ebmlId) || ebmlId != 0x1A45DFA3u) return false;
                if (!TryReadVintSize(data, ref pos, out long ebmlSize) || ebmlSize < 0) return false;
                pos = (int)Math.Min((long)data.Length, pos + ebmlSize);

                // Find Segment (0x18538067)
                int segEnd = data.Length;
                bool foundSegment = false;
                while (pos < data.Length)
                {
                    if (!TryReadVintId(data, ref pos, out uint id)) return false;
                    if (!TryReadVintSize(data, ref pos, out long sz)) return false;
                    if (id == 0x18538067u)
                    {
                        segEnd = sz < 0 ? data.Length : (int)Math.Min((long)data.Length, pos + sz);
                        foundSegment = true;
                        break;
                    }
                    if (sz < 0) return false;
                    pos = (int)Math.Min((long)data.Length, pos + sz);
                }
                if (!foundSegment) return false;

                long timestampScale = 1_000_000; // default 1 ms per tick
                long minTs = long.MaxValue;
                long maxTs = long.MinValue;

                while (pos < segEnd)
                {
                    if (!TryReadVintId(data, ref pos, out uint id)) break;
                    if (!TryReadVintSize(data, ref pos, out long sz)) break;
                    int elemEnd = sz < 0 ? segEnd : (int)Math.Min((long)segEnd, pos + sz);

                    if (id == 0x1549A966u) // Info
                    {
                        int p = pos;
                        while (p < elemEnd)
                        {
                            if (!TryReadVintId(data, ref p, out uint cid)) break;
                            if (!TryReadVintSize(data, ref p, out long csz) || csz < 0) break;
                            int cend = (int)Math.Min((long)elemEnd, p + csz);
                            if (cid == 0x2AD7B1u && cend - p is > 0 and <= 8) // TimestampScale
                                timestampScale = ReadBigEndianUInt(data, p, cend - p);
                            p = cend;
                        }
                        pos = elemEnd;
                    }
                    else if (id == 0x1F43B675u) // Cluster (may have unknown size -1)
                    {
                        long clusterTs = 0;
                        int p = pos;
                        while (p < elemEnd)
                        {
                            int saved = p;
                            if (!TryReadVintId(data, ref p, out uint cid)) { p = elemEnd; break; }
                            if (sz < 0 && IsTopLevelSegmentChild(cid))
                            {
                                elemEnd = saved;
                                break;
                            }
                            if (!TryReadVintSize(data, ref p, out long csz) || csz < 0) { p = elemEnd; break; }
                            int cend = (int)Math.Min((long)elemEnd, p + csz);

                            if (cid == 0xE7u && cend - p is > 0 and <= 8) // Cluster Timestamp
                            {
                                clusterTs = ReadBigEndianUInt(data, p, cend - p);
                            }
                            else if (cid == 0xA3u) // SimpleBlock
                            {
                                if (TryReadBlockRelTs(data, p, cend, out short relTs))
                                {
                                    long ts = clusterTs + relTs;
                                    if (ts < minTs) minTs = ts;
                                    if (ts > maxTs) maxTs = ts;
                                    frameCount++;
                                }
                            }
                            else if (cid == 0xA0u) // BlockGroup
                            {
                                int gp = p;
                                while (gp < cend)
                                {
                                    if (!TryReadVintId(data, ref gp, out uint gid)) break;
                                    if (!TryReadVintSize(data, ref gp, out long gsz) || gsz < 0) break;
                                    int gend = (int)Math.Min((long)cend, gp + gsz);
                                    if (gid == 0xA1u && TryReadBlockRelTs(data, gp, gend, out short relTs))
                                    {
                                        long ts = clusterTs + relTs;
                                        if (ts < minTs) minTs = ts;
                                        if (ts > maxTs) maxTs = ts;
                                        frameCount++;
                                    }
                                    gp = gend;
                                }
                            }

                            if (frameCount > 0 && timestampScale > 0)
                            {
                                long curSpan = (long)((maxTs - minTs) * (double)timestampScale / 1_000_000.0);
                                if (curSpan >= 500)
                                {
                                    spanMs = curSpan;
                                    return true;
                                }
                            }

                            p = cend;
                        }
                        pos = elemEnd;
                    }
                    else
                    {
                        if (sz < 0) break;
                        pos = elemEnd;
                    }
                }

                spanMs = frameCount > 0 && timestampScale > 0
                    ? Math.Max(0, (long)((maxTs - minTs) * (double)timestampScale / 1_000_000.0))
                    : 0;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsTopLevelSegmentChild(uint id) => id is
            0x1F43B675u or // Cluster
            0x1C53BB6Bu or // Cues
            0x114D9B74u or // SeekHead
            0x1549A966u or // Info
            0x1654AE6Bu or // Tracks
            0x1254C367u or // Tags
            0x1941A469u or // Attachments
            0x1043A770u;   // Chapters

        private static bool TryReadBlockRelTs(byte[] data, int start, int end, out short relTs)
        {
            relTs = 0;
            int p = start;
            if (!TryReadVintSize(data, ref p, out _)) return false; // track number vint
            if (p + 2 > end) return false;
            relTs = unchecked((short)((data[p] << 8) | data[p + 1]));
            return true;
        }

        private static long ReadBigEndianUInt(byte[] data, int start, int len)
        {
            long v = 0;
            for (int i = 0; i < len; i++) v = (v << 8) | data[start + i];
            return v;
        }

        private static bool TryReadVintId(byte[] data, ref int pos, out uint id)
        {
            id = 0;
            if (pos >= data.Length) return false;
            byte b = data[pos];
            if (b == 0) return false;
            int mask = 0x80;
            int len = 1;
            while (len <= 4 && (b & mask) == 0) { mask >>= 1; len++; }
            if (len > 4 || pos + len > data.Length) return false;
            uint v = 0;
            for (int i = 0; i < len; i++) v = (v << 8) | data[pos + i];
            pos += len;
            id = v;
            return true;
        }

        private static bool TryReadVintSize(byte[] data, ref int pos, out long size)
        {
            size = 0;
            if (pos >= data.Length) return false;
            byte b = data[pos];
            if (b == 0) return false;
            int mask = 0x80;
            int len = 1;
            while (len <= 8 && (b & mask) == 0) { mask >>= 1; len++; }
            if (len > 8 || pos + len > data.Length) return false;
            long v = b & (mask - 1);
            for (int i = 1; i < len; i++) v = (v << 8) | data[pos + i];
            pos += len;
            long allOnes = (1L << (7 * len)) - 1;
            size = (v == allOnes) ? -1 : v;
            return true;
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
