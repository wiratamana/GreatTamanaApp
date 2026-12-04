using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GTA.Core;

namespace GTA.Builder
{
    /// <summary>
    /// CONTEXT SHRINK — how a very long agent run gets its history small again. Works for the main chat, Sub Agents and Workers.
    ///
    /// The flow (all of it is driven by <see cref="AgenticLoop"/>):
    ///   1. A model call has a prompt of 500,000 tokens or more (FeatureFlags.ContextShrinkThresholdTokens) for the first time.
    ///      The NEXT round starts with a system notice (<see cref="BuildSuggestion"/>) that is appended to the last user
    ///      message: it suggests the tool "context_shrink".
    ///   2. The agent calls context_shrink ALONE, with one parameter: 'handover' (a brief it writes itself).
    ///   3. The loop intercepts the call (the tool body is never run). The whole history is replaced by ONE user message
    ///      (<see cref="BuildNewHistoryText"/>) = a short explanation + the handover + the ORIGINAL words of the user (or, for a
    ///      Sub Agent / Worker, its dispatch message with the task), word for word, taken from the OLD history by the app, not by
    ///      the agent. The tool array and the system prompt are NOT touched, so that part of the prompt cache stays valid.
    ///   4. The round counter goes on (round N+1). The chat window keeps showing everything; the context_shrink tool card
    ///      is the "context shrunk" marker.
    ///   5. The next model call reads only tools + system prompt from the cache and WRITES the new small history once.
    ///
    /// NOTHING IS KEPT ONLY IN MEMORY. Everything a later run needs is in the history itself, which is saved with the chat:
    ///   - the new history is ONE ordinary user message (a string): it serializes and loads like any other message;
    ///   - the user's words are carried INSIDE that message between two markers, so a second shrink (also after a restart) finds
    ///     them again (<see cref="ExtractCarried"/>);
    ///   - "when is the next notice due" is read back from the history (<see cref="SuggestThresholdFromHistory"/>): the notice carries
    ///     a "[context-size: N]" marker, and a shrink message resets it;
    ///   - the loop saves the chat right after the shrink (IAgentLogger.CheckpointHistory), so the file on disk is never the old state;
    ///   - the old history is not copied anywhere: it is dropped, so memory goes DOWN at once.
    ///
    /// Honest limits: whatever the agent leaves out of the handover is gone (it must fetch it again with a tool). Earlier turns
    /// of the same chat are not carried either (only the handover and the words of the CURRENT turn). The first call
    /// after a shrink pays a cache write for the new history, so shrink rarely (that is why the notice is rare).
    /// </summary>
    public static class ContextShrink
    {
        public const string ToolName = "context_shrink";

        private const string SuggestionHeader = "───── ⚙ SYSTEM NOTICE (automatic — NOT from the user): YOUR CONTEXT IS LARGE ─────";
        private const string ShrinkHeader     = "───── ✂ CONTEXT SHRUNK (automatic) ─────";
        private const string HandoverHeader   = "═══ HANDOVER BRIEF (written by you before the shrink) ═══";
        private const string HumanHeader      = "═══ THE ORIGINAL REQUEST AND THE USER'S OWN MESSAGES (verbatim, added automatically by the app) ═══";
        private const string EndMarker        = "═══ END OF CONTEXT SHRINK ═══";
        private const string UserInjectionHeaderStart = "───── 💉 MESSAGE FROM THE HUMAN USER";

        private static readonly Regex SizeMarker = new(@"\[context-size: (\d+)\]", RegexOptions.Compiled);

        // ── The call ─────────────────────────────────────────────────────────────────

        /// <summary>The 'handover' parameter of a context_shrink call (null when it is missing or not a string).</summary>
        public static string? ReadHandover(JsonObject? input)
        {
            if (input?["handover"] is JsonValue v && v.TryGetValue(out string? s)) return s;
            return null;
        }

        /// <summary>
        /// Any text is accepted, no minimum length. Only an EMPTY handover is refused: it would delete the whole memory of the
        /// agent and put nothing in its place.
        /// </summary>
        public static bool IsValidHandover(string? handover) => !string.IsNullOrWhiteSpace(handover);

        /// <summary>Finds the first VALID context_shrink call of a model response. An invalid one is answered with an error instead.</summary>
        public static bool TryFindValidCall(JsonArray blocks, out string id, out JsonObject input, out string handover)
        {
            id = string.Empty; input = new JsonObject(); handover = string.Empty;

            foreach (JsonNode? b in blocks)
            {
                if (b?["type"]?.GetValue<string>() != "tool_use") continue;
                if (!string.Equals(b["name"]?.GetValue<string>(), ToolName, StringComparison.OrdinalIgnoreCase)) continue;

                JsonObject? bin = b["input"] as JsonObject;
                string? h = ReadHandover(bin);
                if (bin == null || !IsValidHandover(h)) continue;

                id       = b["id"]!.GetValue<string>();
                input    = bin;
                handover = h!.Trim();
                return true;
            }
            return false;
        }

        /// <summary>Result text of a context_shrink call that was NOT done (it fell through to the normal tool phase).</summary>
        public static string BuildRefusal(bool toolInThisRun, bool enabledInSettings)
        {
            if (!enabledInSettings)
                return "Error: context_shrink is turned OFF in the app's Settings (⚙ at the top right). Nothing was changed. " +
                       "Continue your work without it.";

            if (!toolInThisRun)
                return "Error: context_shrink is not available in this run. Nothing was changed.";

            return "Error: context_shrink was NOT done, nothing was changed (your history is untouched). " +
                   "The 'handover' parameter is missing or empty. Write your handover brief (goal, what is done, what is in " +
                   "progress and the exact next step, decisions, absolute file paths, exact error texts, open problems) and call " +
                   "context_shrink again, ALONE.";
        }

        // ── The notice (step 1) ──────────────────────────────────────────────────────

        public static string BuildSuggestion(int promptTokens) =>
            SuggestionHeader + "\n" +
            $"Your context is now about {promptTokens:N0} tokens. Every round re-reads all of it: it is slow, it costs a lot, " +
            "and a very long context makes you less reliable.\n" +
            "You can make it small again with the tool context_shrink.\n\n" +
            "HOW IT WORKS: you call context_shrink ALONE (no other tool call in the same response: other calls would be skipped) " +
            "with ONE parameter, 'handover'. The app then DELETES your whole history and starts a fresh one that contains ONLY: " +
            "your handover + the original request and the user's own messages, word for word. Tool results, file contents you " +
            "read and your earlier thinking are NOT kept.\n\n" +
            "WRITE THE HANDOVER like a note for a colleague who takes over right now and knows NOTHING: " +
            "(1) the goal; (2) what is DONE; (3) what is IN PROGRESS and the exact next step; (4) decisions and why; " +
            "(5) important facts: absolute file paths, function names, line numbers, exact error texts, commands that worked or " +
            "failed, ids; (6) known problems and open questions; (7) what must NOT be redone. " +
            "Be specific and complete. Whatever you leave out is lost, and you will have to fetch it again with a tool. " +
            "Never write 'see above'.\n\n" +
            "WHEN: choose a calm moment between two steps. If an edit is half done, finish it first. " +
            "This is a suggestion, not an order: if you are about to finish the whole task anyway, just finish it.\n" +
            $"[context-size: {promptTokens}]";   // machine-readable: the loop reads it back from the history (see SuggestThresholdFromHistory)

        /// <summary>
        /// The prompt size at which the NEXT notice is due, read from the history (so it needs no memory of the earlier run,
        /// also after a pause + app restart). A shrink message resets it to the normal limit. A notice that was already sent (and
        /// ignored) moves it up by CONTEXT_SHRINK_RESUGGEST_STEP, so the agent is not nagged again at once.
        /// </summary>
        public static int SuggestThresholdFromHistory(JsonArray messages)
        {
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i] is not JsonObject m || m["role"]?.GetValue<string>() != "user") continue;

                if (m["content"] is JsonValue v)
                {
                    if (v.TryGetValue(out string? s) && s != null && s.StartsWith(ShrinkHeader, StringComparison.Ordinal))
                        return FeatureFlags.ContextShrinkThresholdTokens;
                    continue;
                }

                if (m["content"] is not JsonArray arr) continue;

                // The last block of a message is the newest: a notice is appended at the end.
                for (int k = arr.Count - 1; k >= 0; k--)
                {
                    if (arr[k]?["type"]?.GetValue<string>() != "text") continue;
                    string? t = arr[k]!["text"]?.GetValue<string>();
                    if (t == null) continue;

                    if (t.StartsWith(ShrinkHeader, StringComparison.Ordinal))
                        return FeatureFlags.ContextShrinkThresholdTokens;

                    if (t.StartsWith(SuggestionHeader, StringComparison.Ordinal))
                    {
                        Match mm = SizeMarker.Match(t);
                        if (mm.Success && int.TryParse(mm.Groups[1].Value, out int size))
                            return size + AppConfig.CONTEXT_SHRINK_RESUGGEST_STEP;
                        return FeatureFlags.ContextShrinkThresholdTokens + AppConfig.CONTEXT_SHRINK_RESUGGEST_STEP;
                    }
                }
            }
            return FeatureFlags.ContextShrinkThresholdTokens;
        }

        /// <summary>Adds text as a new block to the LAST user message (the same way a 💉 injection is added). No-op when the last message is not a user message.</summary>
        public static void AppendTextToLastUserMessage(JsonArray messages, string text)
        {
            if (messages.Count == 0) return;
            if (messages[^1] is not JsonObject last) return;
            if (last["role"]?.GetValue<string>() != "user") return;

            JsonArray content;
            if (last["content"] is JsonArray existing)
            {
                content = existing;
            }
            else
            {
                content = new JsonArray();
                if (last["content"] is JsonValue tv && tv.TryGetValue(out string? t))
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = t });
                last["content"] = content;
            }
            content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }

        // ── The new history (step 3) ─────────────────────────────────────────────────

        /// <summary>Rough token count of a text (3 characters per token: on the safe side for code and Japanese). Display only.</summary>
        public static int EstimateTokens(string text) => (text.Length + 2) / 3;

        /// <summary>
        /// Replaces the WHOLE history by one message, IN PLACE (the array object stays the same one, the chat holds it).
        /// The array is never empty at any moment: the new message is put in front first, then the old ones are dropped from the
        /// end. Nothing of the old history is kept, so the memory goes down at once.
        /// </summary>
        public static void ReplaceHistory(JsonArray messages, JsonObject newMessage)
        {
            if (messages.Count == 0)
            {
                messages.Add(newMessage);
                return;
            }
            messages[0] = newMessage;
            for (int i = messages.Count - 1; i >= 1; i--)
                messages.RemoveAt(i);
        }

        /// <summary>
        /// The text of the ONE message that replaces the whole history. Reads the OLD history (for the original words), so call it
        /// BEFORE the history is replaced.
        /// </summary>
        public static string BuildNewHistoryText(JsonArray oldMessages, string handover)
        {
            string human = CollectHumanText(oldMessages);
            if (string.IsNullOrWhiteSpace(human)) human = "(the app could not find the original request in the old history)";

            var sb = new StringBuilder();
            sb.Append(ShrinkHeader).Append('\n');
            sb.Append("The conversation history became too large, so the app REPLACED it. This is NOT a new task: you are the same ")
              .Append("agent, in the middle of your work. Everything that was said and done before this message was removed from ")
              .Append("your memory, except what is written below. (The user still sees the whole history in the app, you do not.)\n\n");
            sb.Append(HandoverHeader).Append('\n').Append(handover.Trim()).Append("\n\n");
            sb.Append(HumanHeader).Append('\n').Append(human.Trim()).Append("\n\n");
            sb.Append(EndMarker).Append("\n\n");
            sb.Append("Continue the work now, exactly where your handover brief says. If you need a detail that the brief does not ")
              .Append("contain, get it again with a tool (read the file, run the search): do not guess. ")
              .Append("Do not call context_shrink again until the context has grown large again.");
            return sb.ToString();
        }

        // ── The original words ───────────────────────────────────────────────────────

        /// <summary>
        /// Everything a REAL person wrote in the current turn, word for word: the prompt (with its attached files) and every
        /// 💉 message. For a Sub Agent / Worker the "prompt" is its dispatch message (rules + task). After an earlier shrink in the
        /// same turn, the words that the earlier shrink carried are carried again.
        /// </summary>
        private static string CollectHumanText(JsonArray old)
        {
            int p = -1;
            for (int i = old.Count - 1; i >= 0; i--)
            {
                if (old[i] is JsonObject m && IsHumanPrompt(m)) { p = i; break; }
            }
            if (p < 0) return string.Empty;

            var parts = new List<string>();

            List<string> texts = GetTexts((JsonObject)old[p]!, out int images);
            for (int k = 0; k < texts.Count; k++)
            {
                string t = texts[k];
                if (k == 0)
                {
                    parts.Add(ExtractCarried(t) ?? StripClock(t));
                    continue;
                }
                if (!IsAppNotice(t)) parts.Add(t);   // an attached file, or a 💉 message that was added to this message
            }
            if (images > 0)
                parts.Add($"[{images} image attachment(s) of the user's message were not carried over. Ask for / look at the file again if you need it.]");

            // 💉 messages of the user that arrived later in the turn (they sit in the tool-result messages).
            for (int i = p + 1; i < old.Count; i++)
            {
                if (old[i] is not JsonObject m || m["role"]?.GetValue<string>() != "user") continue;

                bool inInjection = false;
                foreach (string t in GetTexts(m, out _))
                {
                    if (t.StartsWith(UserInjectionHeaderStart, StringComparison.Ordinal))
                    {
                        inInjection = true;
                        parts.Add(t);
                    }
                    else if (inInjection && IsInjectionAttachment(t))
                    {
                        parts.Add(t);   // a file / tool note that belongs to that 💉 message
                    }
                    else
                    {
                        inInjection = false;
                    }
                }
            }

            return string.Join("\n\n", parts);
        }

        /// <summary>A user message typed by a person (or the shrink / dispatch message that stands for it): not a tool-result message.</summary>
        private static bool IsHumanPrompt(JsonObject msg)
        {
            if (msg["role"]?.GetValue<string>() != "user") return false;
            if (msg["content"] is not JsonArray arr) return true;   // plain string content
            foreach (JsonNode? b in arr)
                if (b?["type"]?.GetValue<string>() == "tool_result") return false;
            return true;
        }

        private static List<string> GetTexts(JsonObject msg, out int imageCount)
        {
            imageCount = 0;
            var list = new List<string>();

            if (msg["content"] is JsonValue v)
            {
                if (v.TryGetValue(out string? s) && s != null) list.Add(s);
                return list;
            }

            if (msg["content"] is JsonArray arr)
            {
                foreach (JsonNode? b in arr)
                {
                    string? type = b?["type"]?.GetValue<string>();
                    if (type == "text")
                    {
                        string? t = b!["text"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(t)) list.Add(t!);
                    }
                    else if (type == "image")
                    {
                        imageCount++;
                    }
                }
            }
            return list;
        }

        /// <summary>The words a PREVIOUS shrink carried (between the two markers), or null when this is not a shrink message.</summary>
        internal static string? ExtractCarried(string text)
        {
            if (!text.StartsWith(ShrinkHeader, StringComparison.Ordinal)) return null;

            int start = text.IndexOf(HumanHeader, StringComparison.Ordinal);
            if (start < 0) return null;
            start += HumanHeader.Length;
            int end = text.IndexOf(EndMarker, start, StringComparison.Ordinal);
            if (end < 0) end = text.Length;
            return text.Substring(start, end - start).Trim();
        }

        /// <summary>The "[Runtime context — ...]" clock line that was added to the prompt: noise, and out of date.</summary>
        private static string StripClock(string text) =>
            Regex.Replace(text, @"\s*\[Runtime context — current date & time:.*?\]\s*$", string.Empty,
                          RegexOptions.Singleline).Trim();

        /// <summary>Text that the app (not the user) appended to a message: our notice, or the context-length rollback note.</summary>
        private static bool IsAppNotice(string text) =>
            text.StartsWith(SuggestionHeader, StringComparison.Ordinal) ||
            text.StartsWith("⚠ SYSTEM NOTICE", StringComparison.Ordinal);

        private static bool IsInjectionAttachment(string text) =>
            text.StartsWith("[Injected attached file:", StringComparison.Ordinal) ||
            text.StartsWith("[Injected file could not be read:", StringComparison.Ordinal) ||
            text.StartsWith("[The user pre-loaded additional tool(s)", StringComparison.Ordinal);
    }
}
