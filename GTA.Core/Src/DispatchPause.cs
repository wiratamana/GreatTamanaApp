using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace GTA.Core
{
    /// <summary>
    /// State of ONE dispatched Sub Agent. The Sub Agent loop keeps it up to date while it runs. When the user pauses the
    /// parent, the Sub Agent holds at the top of its next round (<see cref="AtFence"/> = true) and this object is a
    /// complete picture of it: it can be saved to disk and a later run (also after an app restart) can continue from it.
    /// </summary>
    public sealed class LiveSubAgent
    {
        public const string StateQueued  = "queued";   // waiting for a free parallel slot, nothing started yet
        public const string StateRunning = "running";  // has a slot, its loop is running (or holding at its fence)
        public const string StateDone    = "done";     // finished, Success / Message hold its report

        /// <summary>The id of the dispatch_sub_agent tool_use block of the parent that started this Sub Agent.</summary>
        public string DispatchId { get; set; } = string.Empty;

        public string Task { get; set; } = string.Empty;
        public bool   AllowUseShell     { get; set; }
        public bool   AllowFileMutation { get; set; }

        /// <summary>
        /// true (default) = the Sub Agent starts from scratch: it does NOT get the parent's history, only the same system prompt
        /// and tools (so that part of the cache is shared). false = it copies the parent's history.
        /// Only used when the Sub Agent is created. A resumed Sub Agent continues with its saved <see cref="Messages"/>.
        /// </summary>
        public bool   StartNew          { get; set; } = true;

        private volatile string _state = StateQueued;
        public string State { get => _state; set => _state = value; }

        private volatile bool _atFence;
        /// <summary>True while the loop holds at the top of a round because of a pause. Then Messages is complete and untouched.</summary>
        public bool AtFence { get => _atFence; set => _atFence = value; }

        /// <summary>Id of the twin chat session that shows this Sub Agent (null until it was created).</summary>
        public string? TwinSessionId { get; set; }

        /// <summary>The Sub Agent's own history (a copy of the parent's history + the dispatch note + its own rounds).</summary>
        public JsonArray? Messages { get; set; }

        /// <summary>The tools of this Sub Agent.</summary>
        public JsonArray? Tools { get; set; }

        /// <summary>The round that starts next (or that is holding right now).</summary>
        public int NextRound { get; set; } = 1;

        public int GhostRetries { get; set; }

        // ── Token accounting (Sub Agent → Worker nesting) ──────────────────────────────
        // Kept HERE (not only in a local variable of the loop), so a pause + app restart does not lose the numbers.

        /// <summary>Usage of this agent's OWN model calls (every round + its cache keep-alive pings). Saved with the pause.</summary>
        public TokenUsage SelfUsage { get; set; }

        /// <summary>Usage of all Workers this agent dispatched in batches that are already FINISHED (Workers of their Workers included).</summary>
        public TokenUsage ChildrenUsage { get; set; }

        /// <summary>Everything this agent cost: its own calls + all its Workers. This is what its parent adds to its own total.</summary>
        public TokenUsage TotalUsage => SelfUsage + ChildrenUsage;

        // ── Nesting (Sub Agent → Worker) ───────────────────────────────────────────────

        private volatile DispatchResumeState? _nested;

        /// <summary>
        /// Not null while this agent waits for the Workers it dispatched (a nested batch): the tool results this agent already
        /// produced in the current round + the state of every Worker. Null at all other times. The pause tracker reads it.
        /// </summary>
        public DispatchResumeState? Nested { get => _nested; set => _nested = value; }

        /// <summary>
        /// True when this (running) agent is completely still: it holds at its own fence, or it waits for Workers and ALL of
        /// them hold (see <see cref="DispatchTracker.IsBatchFrozen"/>). Then its Messages / Nested state can be saved.
        /// </summary>
        public bool IsHeld
        {
            get
            {
                DispatchResumeState? n = _nested;
                return n != null ? DispatchTracker.IsBatchFrozen(n.Agents) : _atFence;
            }
        }

        // Report (State == done)
        public bool    Success { get; set; }
        public string? Message { get; set; }

        private static JsonObject UsageToJson(TokenUsage u) => new JsonObject
        {
            ["in"]    = u.InputTokens,
            ["out"]   = u.OutputTokens,
            ["cw"]    = u.CacheCreationInputTokens,
            ["cw1h"]  = u.CacheCreation1hInputTokens,
            ["cr"]    = u.CacheReadInputTokens,
            ["ttl1h"] = u.CacheTtl1h,
            ["costUsd"]   = u.CostUsd,       // price fixed per call (model + tier), see ModelPricing.WithCost
            ["pricedTok"] = u.PricedTokens,
        };

        private static TokenUsage UsageFromJson(JsonNode? n)
        {
            if (n is not JsonObject o) return default;
            return new TokenUsage
            {
                InputTokens                = o["in"]?.GetValue<int>()    ?? 0,
                OutputTokens               = o["out"]?.GetValue<int>()   ?? 0,
                CacheCreationInputTokens   = o["cw"]?.GetValue<int>()    ?? 0,
                CacheCreation1hInputTokens = o["cw1h"]?.GetValue<int>()  ?? 0,
                CacheReadInputTokens       = o["cr"]?.GetValue<int>()    ?? 0,
                CacheTtl1h                 = o["ttl1h"]?.GetValue<bool>() ?? false,
                CostUsd                    = o["costUsd"]?.GetValue<double>() ?? 0,
                PricedTokens               = o["pricedTok"]?.GetValue<long>() ?? 0,
            };
        }

        public JsonObject ToJson()
        {
            var o = new JsonObject
            {
                ["dispatchId"]        = DispatchId,
                ["task"]              = Task,
                ["allowUseShell"]     = AllowUseShell,
                ["allowFileMutation"] = AllowFileMutation,
                ["startNew"]          = StartNew,
                ["state"]             = State,
                ["twinSessionId"]     = TwinSessionId,
                ["nextRound"]         = NextRound,
                ["ghostRetries"]      = GhostRetries,
                ["success"]           = Success,
                ["message"]           = Message,
                ["selfUsage"]         = UsageToJson(SelfUsage),
                ["childrenUsage"]     = UsageToJson(ChildrenUsage),
            };
            if (Messages != null) o["messages"] = Messages.DeepClone();
            if (Tools    != null) o["tools"]    = Tools.DeepClone();
            DispatchResumeState? n = _nested;
            if (n != null) o["nested"] = n.ToJson();
            return o;
        }

        public static LiveSubAgent FromJson(JsonObject o) => new LiveSubAgent
        {
            DispatchId        = o["dispatchId"]?.GetValue<string>() ?? string.Empty,
            Task              = o["task"]?.GetValue<string>() ?? string.Empty,
            AllowUseShell     = o["allowUseShell"]?.GetValue<bool>() ?? false,
            AllowFileMutation = o["allowFileMutation"]?.GetValue<bool>() ?? false,
            // A save from before start_new existed always copied the parent history, so a missing key means false.
            StartNew          = o["startNew"]?.GetValue<bool>() ?? false,
            State             = o["state"]?.GetValue<string>() ?? StateQueued,
            TwinSessionId     = o["twinSessionId"]?.GetValue<string>(),
            NextRound         = o["nextRound"]?.GetValue<int>() ?? 1,
            GhostRetries      = o["ghostRetries"]?.GetValue<int>() ?? 0,
            Success           = o["success"]?.GetValue<bool>() ?? false,
            Message           = o["message"]?.GetValue<string>(),
            Messages          = o["messages"] is JsonArray m ? (JsonArray)m.DeepClone() : null,
            Tools             = o["tools"]    is JsonArray t ? (JsonArray)t.DeepClone() : null,
            // A save from before the usage totals existed has no usage: zero is the honest value.
            SelfUsage         = UsageFromJson(o["selfUsage"]),
            ChildrenUsage     = UsageFromJson(o["childrenUsage"]),
            Nested            = o["nested"] is JsonObject nested ? DispatchResumeState.FromJson(nested) : null,
        };
    }

    /// <summary>
    /// What a resumed main loop needs to continue the tool phase of a round that was paused in the middle of a
    /// Sub Agent dispatch: the tool results that were already produced in that round and the state of every Sub Agent.
    /// </summary>
    public sealed class DispatchResumeState
    {
        public JsonArray           ToolResults { get; set; } = new JsonArray();
        public List<LiveSubAgent>  Agents      { get; set; } = new List<LiveSubAgent>();

        public JsonObject ToJson()
        {
            var agents = new JsonArray();
            foreach (LiveSubAgent a in Agents) agents.Add(a.ToJson());
            return new JsonObject
            {
                ["toolResults"] = ToolResults.DeepClone(),
                ["agents"]      = agents,
            };
        }

        public static DispatchResumeState FromJson(JsonObject o)
        {
            var s = new DispatchResumeState();
            if (o["toolResults"] is JsonArray tr) s.ToolResults = (JsonArray)tr.DeepClone();
            if (o["agents"] is JsonArray arr)
                foreach (JsonNode? n in arr)
                    if (n is JsonObject ao) s.Agents.Add(LiveSubAgent.FromJson(ao));
            return s;
        }
    }

    /// <summary>
    /// Lets the host see the parallel Sub Agents of the dispatch that is running right now (one per main loop).
    /// The main loop registers the batch here; the host asks <see cref="IsFrozen"/> to know when EVERYTHING of the
    /// dispatch holds, and then reads <see cref="Snapshot"/>. Thread-safe.
    /// </summary>
    public sealed class DispatchTracker
    {
        private readonly object _lock = new object();
        private List<LiveSubAgent> _agents = new List<LiveSubAgent>();
        private JsonArray? _toolResults;
        private int _maxParallel = 1;
        private volatile bool _active;

        /// <summary>True from the start of a Sub Agent batch until it is over.</summary>
        public bool Active => _active;

        public void Begin(JsonArray toolResults, IEnumerable<LiveSubAgent> agents, int maxParallel)
        {
            lock (_lock)
            {
                _toolResults = toolResults;
                _agents      = new List<LiveSubAgent>(agents);
                _maxParallel = Math.Max(1, maxParallel);
                _active      = true;
            }
        }

        public void End()
        {
            lock (_lock)
            {
                _active      = false;
                _agents      = new List<LiveSubAgent>();
                _toolResults = null;
            }
        }

        /// <summary>
        /// True when the batch is fully stopped: at least one Sub Agent really holds (<see cref="LiveSubAgent.IsHeld"/>: at its
        /// fence, or waiting for Workers that ALL hold), every Sub Agent that has a slot holds (or is done), and the ones
        /// still queued have no free slot to start in.
        /// A batch where everything is already done is NOT frozen: the main loop is just about to continue.
        /// </summary>
        public bool IsFrozen
        {
            get
            {
                lock (_lock)
                {
                    if (!_active) return false;
                    return IsBatchFrozen(_agents, _maxParallel);
                }
            }
        }

        /// <summary>
        /// The freeze rule for ONE batch of agents (the main loop's Sub Agents, or the Workers of one Sub Agent).
        /// Recursive through <see cref="LiveSubAgent.IsHeld"/>: a Sub Agent that waits for its Workers holds only when they hold.
        /// </summary>
        public static bool IsBatchFrozen(IReadOnlyList<LiveSubAgent> agents, int maxParallel = AppConfig.MAX_PARALLEL_SUB_AGENTS)
        {
            int running = 0, held = 0, queued = 0;
            foreach (LiveSubAgent a in agents)
            {
                switch (a.State)
                {
                    case LiveSubAgent.StateRunning:
                        running++;
                        if (a.IsHeld) held++; else return false;
                        break;
                    case LiveSubAgent.StateQueued:
                        queued++;
                        break;
                }
            }

            if (held == 0) return false;
            if (queued > 0 && running < Math.Max(1, maxParallel)) return false; // a slot is free: a queued one is about to start
            return true;
        }

        /// <summary>Copy of the batch state. Only call it while <see cref="IsFrozen"/> is true.</summary>
        public DispatchResumeState? Snapshot()
        {
            lock (_lock)
            {
                if (!_active || _toolResults == null) return null;
                var s = new DispatchResumeState { ToolResults = (JsonArray)_toolResults.DeepClone() };
                foreach (LiveSubAgent a in _agents) s.Agents.Add(a);
                return s;
            }
        }

        /// <summary>
        /// Ids of the twin sessions of the Sub Agents that are running, and of the Workers they are waiting for
        /// (for the host to save them).
        /// </summary>
        public List<string> RunningTwinIds()
        {
            var ids = new List<string>();
            lock (_lock)
                CollectTwinIds(_agents, heldOnly: false, ids);
            return ids;
        }

        /// <summary>
        /// Ids of the twin sessions of the Sub Agents (and Workers) that ALREADY hold. With several parallel Sub Agents
        /// they do not all arrive at the same time: the host shows each one as paused as soon as it holds, it does not wait
        /// for the others (<see cref="IsFrozen"/> is only about the whole batch).
        /// A Sub Agent that waits for Workers counts as holding when all its Workers hold.
        /// </summary>
        public List<string> HeldTwinIds()
        {
            var ids = new List<string>();
            lock (_lock)
            {
                if (!_active) return ids;
                CollectTwinIds(_agents, heldOnly: true, ids);
            }
            return ids;
        }

        private static void CollectTwinIds(IReadOnlyList<LiveSubAgent> agents, bool heldOnly, List<string> ids)
        {
            foreach (LiveSubAgent a in agents)
            {
                if (a.State != LiveSubAgent.StateRunning) continue;

                DispatchResumeState? nested = a.Nested;
                if (nested != null) CollectTwinIds(nested.Agents, heldOnly, ids);   // its Workers (level 2)

                if (a.TwinSessionId != null && (!heldOnly || a.IsHeld))
                    ids.Add(a.TwinSessionId);
            }
        }
    }
}
