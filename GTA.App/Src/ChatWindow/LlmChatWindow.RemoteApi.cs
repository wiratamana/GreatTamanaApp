#if !CO_WORKER_USE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using GTA.Core;
using GTA.Tools;

namespace GTA.App;

/// <summary>Error of a remote (HTTP) API call. <see cref="Status"/> is the HTTP status code to answer with.</summary>
internal sealed class RemoteApiException : Exception
{
    public int Status { get; }
    public RemoteApiException(int status, string message) : base(message) { Status = status; }
}

/// <summary>Returned by <see cref="LlmChatWindow.Api_Send"/>: the chat, and the Task that ends when the turn's loop has ended.</summary>
internal sealed record RemoteSendHandle(ChatSession Session, Task Completion);

/// <summary>
/// Remote control API of the chat window (used by HttpApiServer). EVERY method here must be called ON THE UI THREAD
/// (HttpApiServer does that with Dispatcher.UIThread.InvokeAsync). Nothing here changes the visible chat unless the
/// caller asks for "activate": a remote call must not hijack what the user is looking at.
/// </summary>
public partial class LlmChatWindow
{
    /// <summary>Chats whose title was given by the remote caller: the first message must not overwrite it.</summary>
    private readonly HashSet<string> _apiNamedChats = new();

    private static RemoteApiException ApiError(int status, string message) => new(status, message);

    // ── Lookup / helpers ──────────────────────────────────────────────────────

    /// <summary>Finds a chat by full id, by a unique id prefix (6+ chars), or by the word "current".</summary>
    private ChatSession ApiFindChat(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw ApiError(400, "chat id is required");

        if (string.Equals(id, "current", StringComparison.OrdinalIgnoreCase))
            return _current ?? throw ApiError(404, "there is no current chat");

        var exact = _sessions.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        if (id.Length >= 6)
        {
            var matches = _sessions.Where(s => s.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1) throw ApiError(400, $"chat id prefix '{id}' is ambiguous");
        }

        throw ApiError(404, $"chat not found: '{id}'");
    }

    /// <summary>Maps a model name (display name, model id, or short name like "claude", "gpt", "gemini", "haiku") to the display name the window uses. null = the UI's choice.</summary>
    private static string? ApiNormalizeBackend(string? backend)
    {
        if (string.IsNullOrWhiteSpace(backend)) return null;
        ModelOption? found = ModelCatalog.TryResolve(backend);
        return found?.DisplayName ?? throw ApiError(400,
            $"unknown model '{backend}'. Use one of: {string.Join(", ", BACKENDS)}");
    }

    private static AgentDefinition? ApiResolveAgent(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName)) return null;
        return AgentRegistry.TryGet(agentName.Trim())
               ?? throw ApiError(400, $"agent not found: '{agentName}'");
    }

    /// <summary>
    /// Checks tool names for a remote call. Unknown tools, hidden tools and tools that only a HUMAN may enable
    /// (NotFindableByAi: e.g. teams_post_message, box_delete_*) are refused: a remote call must not switch those on.
    /// </summary>
    private static List<string> ApiValidateTools(IEnumerable<string>? names)
    {
        var result = new List<string>();
        if (names == null) return result;

        foreach (string raw in names)
        {
            string name = (raw ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            if (!ToolRegistry.IsKnownTool(name))
                throw ApiError(400, $"unknown tool: '{name}'");
            if (ToolRegistry.IsHidden(name) || ToolRegistry.IsNotFindableByAi(name))
                throw ApiError(403, $"tool '{name}' can only be enabled by a human in the UI");
            if (!result.Contains(name, StringComparer.OrdinalIgnoreCase))
                result.Add(name);
        }
        return result;
    }

    private static List<string> ApiValidateFiles(IEnumerable<string>? files)
    {
        var result = new List<string>();
        if (files == null) return result;
        foreach (string f in files)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            if (!File.Exists(f)) throw ApiError(400, $"file not found: {f}");
            result.Add(f);
        }
        return result;
    }

    private static JsonArray ApiStringArray(IEnumerable<string> items) =>
        new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    /// <summary>idle | running | paused | scheduled | interrupted | error (the last turn failed; see "error" for the text).</summary>
    private string ApiStatus(ChatSession s)
    {
        if (s.TaskScheduledAt.HasValue) return "scheduled";
        if (s.IsPaused || s.Runtime.IsPauseRequested || s.Runtime.RestoredPause != null) return "paused";
        if (IsSessionRunning(s) || IsTaskSessionStillRunning(s)) return "running";
        if (ApiLastTurnError(s) != null) return "error";
        if (s.TurnInProgress) return "interrupted";   // saved as "turn in progress" by an app run that died mid-turn
        return "idle";
    }

    /// <summary>
    /// Why the last turn failed, or null. Many failures (e.g. "Azure 401") are handled inside the agent loop: the turn ends
    /// "normally" with an empty answer and LastTurnHadError stays false. So a "✗" status line only counts as a failure
    /// when the turn produced no assistant text (a tool that failed once and then recovered is not an error).
    /// </summary>
    private static string? ApiLastTurnError(ChatSession s)
    {
        var r = s.Runtime;
        if (r.IsProcessing) return null;

        if (r.LastTurnHadError)
            return r.LastTurnErrorText ?? "the turn ended with an unhandled error (see the app log)";

        if (r.LastTurnErrorText == null) return null;
        if (!s.IsFullyLoaded) return r.LastTurnErrorText;   // chat was freed from memory: nothing to compare with, trust the text

        for (int i = s.Messages.Count - 1; i >= 0; i--)
        {
            if (s.Messages[i].Role != "assistant") continue;
            return string.IsNullOrWhiteSpace(ApiAssistantText(s.Messages[i])) ? r.LastTurnErrorText : null;
        }
        return r.LastTurnErrorText;
    }

    private static string Truncate(string? text, int max)
    {
        text ??= string.Empty;
        if (max <= 0 || text.Length <= max) return text;
        return text[..max] + $"… [truncated, {text.Length - max} more chars]";
    }

    // ── Read API ──────────────────────────────────────────────────────────────

    internal string Api_StatusOf(string id) => ApiStatus(ApiFindChat(id));

    /// <summary>Error text of the last finished turn of this chat, or null when it did not fail.</summary>
    internal string? Api_LastTurnError(string id) => ApiLastTurnError(ApiFindChat(id));

    /// <summary>True while a turn of this chat is open, INCLUDING the short moment between "turn ended" and "turn saved".</summary>
    internal bool Api_TurnOpen(string id)
    {
        var s = ApiFindChat(id);
        return IsSessionRunning(s) || IsTaskSessionStillRunning(s) || s.TurnInProgress;
    }

    private JsonObject ApiChatSummary(ChatSession s) => new()
    {
        ["id"]              = s.Id,
        ["title"]           = SidebarTitle(s),
        ["status"]          = ApiStatus(s),
        ["isTask"]          = s.IsTask,
        ["parentTaskId"]    = s.ParentTaskId,
        ["parentSessionId"] = s.ParentSessionId,
        ["createdAt"]       = s.CreatedAt.ToString("O"),
        ["lastModifiedAt"]  = s.LastModifiedAt.ToString("O"),
        ["messageCount"]    = s.IsFullyLoaded ? s.Messages.Count : s.MessageCount,
        ["isActive"]        = ReferenceEquals(s, _current),
        ["preloadedTools"]  = ApiStringArray(s.Runtime.PreloadedToolNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
        ["error"]           = ApiLastTurnError(s),
    };

    internal JsonObject Api_ListChats(bool includeSteps)
    {
        var arr = new JsonArray();
        foreach (var s in _sessions)
        {
            if (!includeSteps && (s.ParentTaskId != null || s.ParentSessionId != null)) continue;
            arr.Add(ApiChatSummary(s));
        }
        return new JsonObject { ["chats"] = arr };
    }

    internal JsonObject Api_GetChat(string id)
    {
        var s = ApiFindChat(id);
        var o = ApiChatSummary(s);

        if (s.IsTask)
        {
            var steps = new JsonArray();
            for (int i = 0; i < s.TaskUnits.Count; i++)
            {
                var u = s.TaskUnits[i];
                steps.Add(new JsonObject
                {
                    ["index"]       = i,
                    ["kind"]        = u.Kind.ToString().ToLowerInvariant(),
                    ["prompt"]      = u.Kind == TaskUnitKind.Prompt ? Truncate(u.PromptText, 300) : null,
                    ["waitSeconds"] = u.Kind == TaskUnitKind.Wait ? u.WaitSeconds : null,
                    ["waitUntil"]   = u.WaitUntil?.ToString("O"),
                    ["effort"]      = u.Kind == TaskUnitKind.Prompt ? u.Effort : null,
                    ["subAgentEffort"] = u.Kind == TaskUnitKind.Prompt ? u.SubAgentEffort : null,
                    ["workerEffort"]   = u.Kind == TaskUnitKind.Prompt ? u.WorkerEffort : null,
                    ["chatId"]      = u.ChildSessionId,
                });
            }

            o["task"] = new JsonObject
            {
                ["currentStep"]  = GetRunningTaskStepIndex(s),
                ["hasRun"]       = s.TaskHasRun,
                ["backend"]      = s.TaskBackendName,
                ["scheduledAt"]  = s.TaskScheduledAt?.ToString("O"),
                ["steps"]        = steps,
            };
        }

        return o;
    }

    /// <summary>The text of the last assistant message, or null. Falls back to the text segments while the turn still runs.</summary>
    internal string? Api_LastAnswer(string id)
    {
        var s = ApiFindChat(id);
        if (!s.IsFullyLoaded) ConversationPersistence.LoadSessionData(s);
        for (int i = s.Messages.Count - 1; i >= 0; i--)
            if (s.Messages[i].Role == "assistant")
                return ApiAssistantText(s.Messages[i]);
        return null;
    }

    private static string ApiAssistantText(ChatMessage m)
    {
        if (!string.IsNullOrEmpty(m.Content)) return m.Content;
        return string.Join("\n\n", m.TextSegments.OrderBy(t => t.SequenceIndex).Select(t => t.Text));
    }

    /// <summary>Chat history for the API. last = only the newest N messages (0 = all).</summary>
    internal JsonObject Api_GetHistory(string id, int last, bool includeTools, bool includeThinking, int maxToolChars)
    {
        var s = ApiFindChat(id);

        // An idle chat is freed from memory (see UnloadSessionIfIdle): read it back from disk first.
        if (!s.IsFullyLoaded)
            ConversationPersistence.LoadSessionData(s);

        IEnumerable<ChatMessage> source = s.Messages;
        int total = s.Messages.Count;
        int skipped = 0;
        if (last > 0 && total > last)
        {
            skipped = total - last;
            source = s.Messages.Skip(skipped);
        }

        var arr = new JsonArray();
        int index = skipped;
        foreach (var m in source)
        {
            var o = new JsonObject
            {
                ["index"]     = index++,
                ["role"]      = m.Role,
                ["timestamp"] = m.Timestamp.ToString("O"),
                ["text"]      = m.Role == "assistant" ? ApiAssistantText(m) : m.Content,
            };

            if (m.AttachedImages.Count > 0)
                o["files"] = ApiStringArray(m.AttachedImages);

            if (m.Role == "assistant")
            {
                o["model"]      = m.ModelName;
                o["costUsd"]    = m.CostUsd;
                o["endedAt"]    = m.TurnEndedAt?.ToString("O");
                o["toolCalls"]  = m.ToolCalls.Count;
                o["rounds"]     = m.Rounds.Count;
                if (m.Usage is { } u)
                {
                    o["usage"] = new JsonObject
                    {
                        ["input"]         = (long)u.InputTokens,
                        ["output"]        = (long)u.OutputTokens,
                        ["cacheWrite"]    = (long)u.CacheCreationInputTokens,
                        ["cacheRead"]     = (long)u.CacheReadInputTokens,
                    };
                }

                if (includeTools && m.ToolCalls.Count > 0)
                {
                    var calls = new JsonArray();
                    foreach (var tc in m.ToolCalls.OrderBy(t => t.SequenceIndex))
                    {
                        calls.Add(new JsonObject
                        {
                            ["name"]        = tc.ToolName,
                            ["input"]       = Truncate(tc.InputJson, maxToolChars),
                            ["result"]      = Truncate(tc.Result, maxToolChars),
                            ["startedAt"]   = tc.StartedAt.ToString("O"),
                            ["completedAt"] = tc.CompletedAt.ToString("O"),
                        });
                    }
                    o["tools"] = calls;
                }

                if (includeThinking && m.ThinkingBlocks.Count > 0)
                    o["thinking"] = ApiStringArray(m.ThinkingBlocks.OrderBy(t => t.SequenceIndex).Select(t => t.Text));
            }

            arr.Add(o);
        }

        return new JsonObject
        {
            ["id"]            = s.Id,
            ["title"]         = SidebarTitle(s),
            ["status"]        = ApiStatus(s),
            ["totalMessages"] = total,
            ["messages"]      = arr,
        };
    }

    internal JsonObject Api_ListTools(string? query)
    {
        var arr = new JsonArray();
        foreach (string name in ToolRegistry.Tools.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (ToolRegistry.IsHidden(name)) continue;
            if (!string.IsNullOrWhiteSpace(query) && !name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;

            arr.Add(new JsonObject
            {
                ["name"]        = name,
                ["tags"]        = ApiStringArray(ToolRegistry.GetTagsForTool(name)),
                ["preloadable"] = !ToolRegistry.IsNotFindableByAi(name),   // false = only a human can enable it in the UI
            });
        }
        return new JsonObject { ["tools"] = arr };
    }

    internal JsonObject Api_Info() => new()
    {
        ["backends"]       = ApiStringArray(BACKENDS),
        ["selectedBackend"] = _selectedBackend,
        ["selectedEffort"]  = _selectedEffort,
        ["agents"]         = ApiStringArray(AgentRegistry.All.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
        ["selectedAgent"]  = GetCurrentAgentName(),
        ["chatCount"]      = _sessions.Count,
        ["globalPause"]    = _globalPauseRequested,
    };

    // ── Write API ─────────────────────────────────────────────────────────────

    /// <summary>Creates an empty chat. It is NOT shown on screen unless activate is true.</summary>
    internal ChatSession Api_CreateChat(string? title, IEnumerable<string>? tools, bool activate)
    {
        var toolNames = ApiValidateTools(tools);

        bool named = !string.IsNullOrWhiteSpace(title);
        var session = new ChatSession
        {
            Title         = named ? title!.Trim() : $"Chat {_sessions.Count + 1}",
            IsFullyLoaded = true,
        };
        foreach (string t in toolNames) session.Runtime.PreloadedToolNames.Add(t);
        if (named) _apiNamedChats.Add(session.Id);

        _sessions.Insert(0, session);
        var item = AddSessionListItem(session, prependToTop: true);
        if (activate) SwitchSession(session, item);

        ConversationPersistence.SaveSession(session);
        AppendLog($"[API] New chat '{session.Title}' ({session.Id})");
        return session;
    }

    /// <summary>
    /// Sends a message into any chat (not only the visible one). Throws 409 when the chat is busy: this API never
    /// queues or injects into a running turn.
    /// </summary>
    internal RemoteSendHandle Api_Send(
        string chatId, string? text, IEnumerable<string>? files, string? agentName, string? backend, IEnumerable<string>? tools)
    {
        var s = ApiFindChat(chatId);

        if (string.IsNullOrWhiteSpace(text))
            throw ApiError(400, "text is required");
        if (s.IsTask)
            throw ApiError(400, "this chat is a Task container. Send to one of its step chats, or create a new task");
        if (IsControlledChild(s))
            throw ApiError(409, "this chat is a step of a running Task and is owned by it");
        if (IsSessionRunning(s) || IsTaskSessionStillRunning(s))
            throw ApiError(409, "chat is busy: a turn is still running. Wait for it, or stop it");
        if (_globalPauseRequested)
            throw ApiError(409, "everything is paused (global pause is on)");
        if (s.IsPaused || s.Runtime.IsPauseRequested || s.Runtime.RestoredPause != null || ResolvePauseOwner(s).IsPaused)
            throw ApiError(409, "this chat is paused. Resume it in the UI first");

        var agent        = ApiResolveAgent(agentName);
        string? backendN = ApiNormalizeBackend(backend);
        var fileList     = ApiValidateFiles(files);
        var toolList     = ApiValidateTools(tools);

        bool autoTitle = !_apiNamedChats.Contains(s.Id);

        AppendLog($"[API] Message to '{s.Title}' ({s.Id})" +
                  (agent != null ? $" agent={agent.Name}" : "") + (backendN != null ? $" backend={backendN}" : ""));

        var task = SendTextToSession(s, text.Trim(), fileList, agent, toolList, autoTitle, backendN);
        task.ContinueWith(
            t => SessionFileLogger.LogException($"[API] send failed for chat {s.Id}", t.Exception!),
            TaskContinuationOptions.OnlyOnFaulted);

        return new RemoteSendHandle(s, task);
    }

    /// <summary>Changes the user-picked preload tools of a chat. Applies from the NEXT message. Returns the new list.</summary>
    internal JsonObject Api_Preload(string id, IEnumerable<string>? set, IEnumerable<string>? add, IEnumerable<string>? remove)
    {
        var s = ApiFindChat(id);

        List<string>? setList = set == null ? null : ApiValidateTools(set);
        var addList    = ApiValidateTools(add);
        var removeList = (remove ?? Enumerable.Empty<string>()).Select(r => (r ?? string.Empty).Trim()).Where(r => r.Length > 0).ToList();

        if (setList != null)
        {
            s.Runtime.PreloadedToolNames.Clear();
            foreach (string t in setList) s.Runtime.PreloadedToolNames.Add(t);
        }
        foreach (string t in addList)    s.Runtime.PreloadedToolNames.Add(t);
        foreach (string t in removeList) s.Runtime.PreloadedToolNames.Remove(t);

        ConversationPersistence.SaveSession(s);   // safe for an unloaded chat: only metadata.json is written
        if (ReferenceEquals(s, _current)) RefreshPreloadToolsButtonLabel();

        return new JsonObject
        {
            ["id"]             = s.Id,
            ["preloadedTools"] = ApiStringArray(s.Runtime.PreloadedToolNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
            ["note"]           = "Applies from the next message of this chat.",
        };
    }

    internal JsonObject Api_GetPreload(string id)
    {
        var s = ApiFindChat(id);
        return new JsonObject
        {
            ["id"]             = s.Id,
            ["preloadedTools"] = ApiStringArray(s.Runtime.PreloadedToolNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
            ["aiLoadedTools"]  = ApiStringArray(s.Runtime.AiLoadedToolNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
        };
    }

    /// <summary>Stops the running turn of a chat, or cancels a running Task. Returns the state right after the request.</summary>
    internal JsonObject Api_Stop(string id)
    {
        var s = ApiFindChat(id);
        bool wasRunning = IsSessionRunning(s) || IsTaskSessionStillRunning(s);

        if (s.IsTask)
            CancelRunningTask(s);
        else if (s.ParentSessionId != null)
            CancelSessionTurn(s);   // Sub Agent twin: it has no Cts of its own, stop the turn that owns it
        else
        {
            try { s.Runtime.Cts?.Cancel(); }
            catch (ObjectDisposedException) { /* turn just ended */ }
        }

        AppendLog($"[API] Stop requested for '{s.Title}' ({s.Id})");
        return new JsonObject { ["id"] = s.Id, ["wasRunning"] = wasRunning, ["status"] = ApiStatus(s) };
    }

    /// <summary>
    /// Creates a Task from the given steps and starts it (or schedules it when scheduledAt is set).
    /// Only Prompt and Wait steps can be created remotely.
    /// </summary>
    internal ChatSession Api_CreateTask(
        List<TaskUnit> units, string? backend, string? title, DateTimeOffset? scheduledAt, bool activate)
    {
        if (units == null || units.Count == 0)
            throw ApiError(400, "units must contain at least one step");
        if (!units.Any(u => u.Kind == TaskUnitKind.Prompt && !string.IsNullOrWhiteSpace(u.PromptText)))
            throw ApiError(400, "units must contain at least one prompt step with text");

        foreach (var u in units)
        {
            if (u.Kind == TaskUnitKind.Prompt)
            {
                u.Attachments        = ApiValidateFiles(u.Attachments);
                u.PreloadedToolNames = ApiValidateTools(u.PreloadedToolNames);
            }
            else if (u.Kind == TaskUnitKind.Wait)
            {
                if (!u.WaitUntil.HasValue && u.WaitSeconds <= 0)
                    throw ApiError(400, "a wait step needs waitSeconds > 0 or waitUntil");
            }
            else
                throw ApiError(400, "only 'prompt' and 'wait' steps can be created remotely");
        }

        string? backendN = ApiNormalizeBackend(backend);

        var session = new ChatSession
        {
            Title           = string.IsNullOrWhiteSpace(title) ? BuildTaskTitle(units) : title!.Trim(),
            IsFullyLoaded   = true,
            IsTask          = true,
            TaskUnits       = units,
            TaskBackendName = backendN,
            TaskScheduledAt = scheduledAt,
        };

        _sessions.Insert(0, session);
        var item = AddSessionListItem(session, prependToTop: true);
        EnsureTaskChildPlaceholderRows(session);
        if (activate) SwitchSession(session, item);

        ConversationPersistence.SaveSession(session);
        AppendLog($"[API] New task '{session.Title}' ({session.Id}), {units.Count} step(s)" +
                  (scheduledAt.HasValue ? $", scheduled for {scheduledAt.Value:yyyy-MM-dd HH:mm}" : ""));

        if (!scheduledAt.HasValue)
            _ = RunTaskAsync(session);

        return session;
    }
}
#endif
