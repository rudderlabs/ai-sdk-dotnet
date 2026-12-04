using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>One tool call of an answer segment, or a group of calls folded past the cap.</summary>
internal sealed class RecordedTool
{
    internal string? Id { get; set; }

    internal string? RawName { get; set; }

    internal string? Name { get; set; }

    internal string? McpServer { get; set; }

    internal string? ParentTool { get; set; }

    internal string? AgentName { get; set; }

    internal int Calls { get; set; } = 1;

    internal bool? Error { get; set; }

    internal string? ErrorType { get; set; }

    internal double? DurationMs { get; set; }

    // The outcome is known (an error flag or a result arrived).
    internal bool Settled { get; set; }

    // Its declared event was decided (sent or suppressed).
    internal bool Fired { get; set; }

    internal bool EventEmitted { get; set; }

    // Kept past the cap (counted, no event).
    internal bool Capped { get; set; }

    internal bool ResultSeen { get; set; }

    internal bool StructuredCandidate { get; set; }

    // A wrapper read the failure from the tool's output (successful: false), not from a framework flag.
    internal bool OutputFailure { get; set; }

    // Rule inputs: the app's own objects, kept only for tools with a rule until the event fires.
    internal object? Args { get; set; }

    internal object? Result { get; set; }

    internal long? ResultSize { get; set; }

    // Its own agent, else the latest model call's when it was recorded: that agent's next call settles the wait.
    internal string? AgentKey { get; set; }

    // Order in its segment (a carried tool starts the next one at 0), and the model call whose agent it took.
    internal int Order { get; set; }

    internal int? KeyCall { get; set; }

    // The declared event's rule outcome, frozen at a pause (rules read raw values a snapshot never carries).
    internal RuleOutcome? Frozen { get; set; }

    // Folded totals (a group past the cap).
    internal int? FoldedErrors { get; set; }

    internal Dictionary<string, int>? FoldedErrorTypes { get; set; }

    internal int FoldedMeasured { get; set; }

    internal double FoldedMs { get; set; }

    internal double FoldedMaxMs { get; set; }

    internal RecordedTool Clone() => (RecordedTool)MemberwiseClone();

    internal string Identity => string.Join('\u0001', AgentName ?? "", McpServer ?? "", Name ?? InteractionState.UnknownTool, ParentTool ?? "");
}

/// <summary>What a declared tool event's rule decided: suppressed, or the custom properties it adds.</summary>
internal sealed class RuleOutcome
{
    internal bool Suppressed { get; init; }

    internal JsonObject Properties { get; init; } = [];

    internal long? ResultSizeBytes { get; init; }

    // A vendor failure category frozen with the rule (only api_error is portable).
    internal string? ErrorType { get; init; }
}

/// <summary>Order stamps shared by model and tool calls of a segment: an agent's later model call settles its tools' wait.</summary>
internal sealed class AgentOrder
{
    internal int Counter { get; set; }

    internal Dictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);

    // Agent of the latest model call in the segment; empty when it had none.
    internal string Last { get; set; } = "";

    internal void Reset()
    {
        Counter = 0;
        Calls.Clear();
        Last = "";
    }
}

/// <summary>A tool call folded past the cap: later reports of its ID add their outcome to its group once.</summary>
internal sealed class FoldedTool(RecordedTool group)
{
    internal RecordedTool Group { get; } = group;

    internal bool? Error { get; set; }

    internal bool Measured { get; set; }
}

/// <summary>
/// The tool calls of an answer segment (Node <c>interaction.ts</c> tool accounting): one call per tool-call ID across
/// reports, outcomes merged (a failure from any source sticks, the first measured duration wins), calls past the cap
/// folded into their <c>tool_breakdown</c> identity, and the declared tool events of <see cref="AIOptions.EventRules"/>.
/// Not thread-safe: the owning interaction locks.
/// </summary>
internal sealed class ToolEventRules
{
    private readonly Dictionary<string, RecordedTool> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecordedTool> overflow = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FoldedTool> foldedById = new(StringComparer.Ordinal);
    private readonly LinkedList<string> foldedOrder = new();
    private readonly HashSet<string> countedIds = new(StringComparer.Ordinal);
    private readonly LinkedList<string> countedOrder = new();
    internal AgentOrder Agents { get; } = new();

    internal List<RecordedTool> Tools { get; } = [];

    internal IEnumerable<RecordedTool> AllTools => overflow.Count == 0 ? Tools : Tools.Concat(overflow.Values);

    internal bool CapHit { get; private set; }

    // Bumped by every call or tool admitted: a pause settles until it stops changing.
    internal long Writes { get; set; }

    internal static ToolEventRule? RuleOf(RecordedTool tool) =>
        RudderStackAI.Options.EventRules is { } rules && (tool.RawName ?? tool.Name) is { } name && rules.TryGetValue(name, out var rule) ? rule : null;

    private static bool Ruled(string? name) => name is not null && RudderStackAI.Options.EventRules?.ContainsKey(name) == true;

    /// <summary>
    /// <c>result_size_bytes</c> of a result a declared event may need, measured before the interaction locks: the walk
    /// runs app code. A nameless report (matched by ID) is measured whenever rules are configured.
    /// </summary>
    internal static long? SizeOutsideLock(string? name, object? result) =>
        result is not null && RudderStackAI.Options.EventRules is { Count: > 0 } rules &&
        (InteractionState.NonEmpty(name) is not { } n || rules.ContainsKey(n))
            ? ValueSize.Of(result)
            : null;

    /// <summary>Counts <paramref name="n"/> anonymous tool calls.</summary>
    internal void RecordCount(int n, int max)
    {
        if (n <= 0) return;
        var tool = new RecordedTool { Calls = n };
        if (!Add(tool, max, null)) Fold(tool);
    }

    /// <summary>Records one tool call (<paramref name="size"/> from <see cref="SizeOutsideLock"/>); returns the record a declared event may fire for, else null.</summary>
    internal RecordedTool? Record(ToolCall call, int max, long? size)
    {
        var id = InteractionState.NonEmpty(call.Id);
        // Counted by an earlier segment: no record or event.
        if (id is not null && !byId.ContainsKey(id) && countedIds.Contains(id)) return null;
        var rawName = InteractionState.NonEmpty(call.Name);
        var (name, server) = Normalize(rawName, InteractionState.NonEmpty(call.McpServer));
        var ran = call.Error is not null || call.Result is not null;
        byId.TryGetValue(id ?? "", out var tool);
        if (tool?.Capped == true)
        {
            MergeOutcome(tool, call.Error, call.ErrorType, call.DurationMs);
            if (ran) tool.Settled = true;
            return null;
        }
        if (tool is null && id is not null && foldedById.TryGetValue(id, out var folded))
        {
            FoldOutcome(folded, call.Error, call.ErrorType, call.DurationMs);
            return null;
        }
        if (tool is null)
        {
            tool = new RecordedTool();
            var mayWait = id is not null && !call.LocalId && !ran && !call.StructuredCandidate;
            if (!Add(tool, max, InteractionState.NonEmpty(call.AgentName), mayWait))
            {
                // Past the cap: counted in its identity with its outcome, without an event.
                tool.Name = name;
                tool.McpServer = server;
                tool.ParentTool = InteractionState.NonEmpty(call.ParentTool);
                tool.AgentName = InteractionState.NonEmpty(call.AgentName);
                var entry = new FoldedTool(Fold(tool));
                if (id is not null) RouteFolded(id, entry, max);
                FoldOutcome(entry, call.Error, call.ErrorType, call.DurationMs);
                return null;
            }
            if (id is not null) byId[id] = tool;
        }
        if (!call.LocalId) tool.Id ??= id;
        if (call.StructuredCandidate) tool.StructuredCandidate = true;
        if (call.Result is not null) tool.ResultSeen = true;
        tool.RawName ??= rawName;
        tool.Name ??= name;
        tool.McpServer ??= server;
        tool.ParentTool ??= InteractionState.NonEmpty(call.ParentTool);
        tool.AgentName ??= InteractionState.NonEmpty(call.AgentName);
        // Rule inputs are kept only until the event fires.
        var ruled = Ruled(tool.RawName ?? tool.Name) && !tool.Fired;
        if (ruled && tool.Args is null) tool.Args = call.Arguments;
        MergeResult(tool, call.Error, call.ErrorType, call.DurationMs, call.Result, ruled, size);
        return tool;
    }

    /// <summary>Records how a call recorded under an ID went; returns the record a declared event may fire for, else null.</summary>
    internal RecordedTool? RecordResult(ToolResult result, long? size)
    {
        var id = InteractionState.NonEmpty(result.Id);
        RecordedTool? tool = null;
        if (id is not null)
        {
            byId.TryGetValue(id, out tool);
        }
        else if (InteractionState.NonEmpty(result.Name) is { } name)
        {
            // An ID-less forced structured-output call is matched by name.
            tool = Tools.Find(t => t.Id is null && t.RawName == name && t.StructuredCandidate && !t.Settled);
        }
        if (tool is null)
        {
            if (id is not null && foldedById.TryGetValue(id, out var folded)) FoldOutcome(folded, result.Error, result.ErrorType, result.DurationMs);
            return null;
        }
        if (tool.Capped)
        {
            MergeOutcome(tool, result.Error, result.ErrorType, result.DurationMs);
            tool.Settled = true;
            return null;
        }
        tool.ResultSeen = true;
        if (result.StructuredCandidate) tool.StructuredCandidate = true;
        if (result.OutputFailure) tool.OutputFailure = true;
        MergeResult(tool, result.Error, result.ErrorType, result.DurationMs, result.Result, Ruled(tool.RawName ?? tool.Name) && !tool.Fired, size);
        return tool;
    }

    /// <summary>A candidate structured-output call with no result and no event yet: dropped at the final end.</summary>
    internal static bool StructuredPending(RecordedTool tool) => tool.StructuredCandidate && !tool.ResultSeen && !tool.EventEmitted;

    /// <summary>Drops pending structured-output candidates (final end only).</summary>
    internal void DropStructuredPending()
    {
        foreach (var tool in Tools.Where(StructuredPending).ToList())
        {
            DebugLog.Write($"structured output: forced tool with no result: {tool.RawName ?? tool.Name}, {tool.Id}");
            Tools.Remove(tool);
            if (tool.Id is not null) byId.Remove(tool.Id);
        }
    }

    /// <summary>
    /// Requested by the model and not run yet (awaiting an approval), and its agent made no later call: the pause waits
    /// on it, so the segment that runs it counts it.
    /// </summary>
    internal bool Awaited(RecordedTool tool) =>
        tool.Id is not null && !tool.Settled && !tool.ResultSeen && !tool.Fired && !tool.StructuredCandidate &&
        Agents.Calls.GetValueOrDefault(tool.AgentKey ?? tool.AgentName ?? "") <= tool.Order;

    /// <summary>Left out of a paused segment and kept for the next one.</summary>
    internal bool Carried(RecordedTool tool) => StructuredPending(tool) || Awaited(tool);

    /// <summary>Remembers a counted tool ID, dropping the oldest past the cap.</summary>
    internal void CountId(string? id, int max)
    {
        if (string.IsNullOrEmpty(id) || !countedIds.Add(id)) return;
        countedOrder.AddLast(id);
        while (countedIds.Count > max && countedOrder.First is { } oldest)
        {
            countedIds.Remove(oldest.Value);
            countedOrder.RemoveFirst();
        }
    }

    internal IEnumerable<string> CountedIds => countedOrder;

    /// <summary>
    /// Starts the next segment: what this one counted is remembered by ID for late reports; tools the pause waits on and
    /// pending structured-output candidates carry over, still found by ID.
    /// </summary>
    internal void ResetSegment(int max)
    {
        var carried = Tools.Where(Carried).ToList();
        foreach (var tool in Tools.Except(carried)) CountId(tool.Id, max);
        Tools.Clear();
        byId.Clear();
        overflow.Clear();
        foldedById.Clear();
        foldedOrder.Clear();
        CapHit = false;
        foreach (var tool in carried)
        {
            // Carried into a new segment, it is an ordinary tool there, as after a JSON restore.
            tool.Capped = false;
            Tools.Add(tool);
            if (tool.Id is not null) byId[tool.Id] = tool;
        }
    }

    /// <summary>A model call by an agent settles the wait on that agent's earlier tool calls.</summary>
    internal void StampCall(RecordedCall call)
    {
        Agents.Last = InteractionState.NonEmpty(call.AgentName) ?? "";
        call.Order = ++Agents.Counter;
        Agents.Calls[Agents.Last] = call.Order;
    }

    /// <summary>Moves an agentless call's stamp and the tools that took its agent to the agent a merge named.</summary>
    internal void RestampCall(RecordedCall call, IReadOnlyList<RecordedCall> stored, IEnumerable<RecordedCall> all)
    {
        if (InteractionState.NonEmpty(call.AgentName) is not { } agent || call.Order == 0 || !stored.Contains(call)) return;
        if (Agents.Calls.GetValueOrDefault(Agents.Last) == call.Order) Agents.Last = agent;
        var latest = all.Where(c => string.IsNullOrEmpty(c.AgentName)).Select(c => c.Order).DefaultIfEmpty(0).Max();
        if (latest > 0) Agents.Calls[""] = latest;
        else Agents.Calls.Remove("");
        Agents.Calls[agent] = Math.Max(Agents.Calls.GetValueOrDefault(agent), call.Order);
        foreach (var tool in Tools.Where(t => t.KeyCall == call.Order)) tool.AgentKey = agent;
        // A tick of its own: a pause in progress settles its tool events again.
        Agents.Counter++;
        Writes++;
    }

    /// <summary>Restamps the segment: carried tools first (order 0), then every call in order.</summary>
    internal void RestartOrder(IEnumerable<RecordedCall> all)
    {
        Agents.Reset();
        foreach (var tool in Tools)
        {
            tool.Order = 0;
            tool.KeyCall = null;
        }
        foreach (var call in all) StampCall(call);
    }

    /// <summary>A final end while paused is not a resume: a tool the pause still waits on never ran, so nothing counts it.</summary>
    internal void DropAwaited()
    {
        foreach (var tool in Tools.Where(Awaited).ToList())
        {
            Tools.Remove(tool);
            if (tool.Id is not null) byId.Remove(tool.Id);
        }
    }

    /// <summary>
    /// A settled call kept past the cap restores into its folded group, so its outcome is written as group totals (readers
    /// without those keys ignore the outcome, as before).
    /// </summary>
    internal static RecordedTool AsFoldedTotals(RecordedTool t)
    {
        var g = t.Clone();
        g.Error = null;
        g.ErrorType = null;
        g.DurationMs = null;
        g.FoldedErrors = null;
        g.FoldedErrorTypes = null;
        g.FoldedMeasured = 0;
        g.FoldedMs = 0;
        g.FoldedMaxMs = 0;
        var o = new Outcomes();
        o.Add(t);
        if (o.Known) g.FoldedErrors = o.Errors;
        if (o.ErrorTypes.Count > 0) g.FoldedErrorTypes = new Dictionary<string, int>(o.ErrorTypes, StringComparer.Ordinal);
        if (o.Measured > 0)
        {
            g.FoldedMeasured = o.Measured;
            g.FoldedMs = o.Ms;
            g.FoldedMaxMs = o.MaxMs;
        }
        return g;
    }

    /// <summary>Puts a tool restored from a snapshot in the segment, by ID.</summary>
    internal void Restore(RecordedTool tool)
    {
        Tools.Add(tool);
        if (tool.Id is not null) byId[tool.Id] = tool;
    }

    /// <summary>Folds a group restored from a snapshot into the overflow groups.</summary>
    internal void RestoreFolded(RecordedTool group) => Fold(group);

    internal IEnumerable<RecordedTool> Overflowed => overflow.Values;

    /// <summary>
    /// <c>tool_breakdown</c>: one entry per agent/tool identity, sorted by identity in ordinal order. <c>error_count</c> only
    /// when an outcome is known, <c>duration_ms</c> over the measured calls (<c>measured_count</c> says how many).
    /// </summary>
    internal static JsonArray Breakdown(IEnumerable<RecordedTool> tools)
    {
        var groups = new Dictionary<string, (RecordedTool First, int Calls, Outcomes O)>(StringComparer.Ordinal);
        foreach (var t in tools)
        {
            var key = t.Identity;
            (RecordedTool First, int Calls, Outcomes O) g = groups.TryGetValue(key, out var found) ? found : (t, 0, new Outcomes());
            g.Calls += t.Calls;
            g.O.Add(t);
            groups[key] = g;
        }
        var entries = new JsonArray();
        foreach (var (_, (first, calls, o)) in groups.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var entry = new JsonObject { ["tool_name"] = first.Name ?? InteractionState.UnknownTool, ["call_count"] = calls };
            if (first.AgentName is { } agent) entry["agent_name"] = agent;
            if (first.McpServer is { } server) entry["mcp_server"] = server;
            if (first.ParentTool is { } parent) entry["parent_tool"] = parent;
            if (o.Known) entry["error_count"] = o.Errors;
            if (o.Errors > 0)
            {
                var types = new JsonObject();
                foreach (var (type, n) in o.ErrorTypes.OrderBy(p => p.Key, StringComparer.Ordinal)) types[type] = n;
                entry["error_types"] = types;
            }
            if (o.Measured > 0)
            {
                entry["duration_ms"] = (long)Math.Round(o.Ms, MidpointRounding.AwayFromZero);
                entry["measured_count"] = o.Measured;
                entry["max_duration_ms"] = (long)Math.Round(o.MaxMs, MidpointRounding.AwayFromZero);
            }
            entries.Add(entry);
        }
        return entries;
    }

    /// <summary>A declared event's category: the frozen outcome's, or a vendor output failure merged after it froze.</summary>
    internal static string? EventErrorType(RecordedTool tool, string? frozen) =>
        tool.OutputFailure && tool.ErrorType == "api_error" ? "api_error" : frozen;

    internal static string Status(RecordedTool tool) =>
        tool.Error is not { } error ? "unknown" : !error ? "success" : tool.ErrorType == "denied" ? "denied" : "error";

    /// <summary>Splits Claude-style <c>mcp__server__tool</c> names; an explicit server wins.</summary>
    internal static (string? Name, string? Server) Normalize(string? name, string? server)
    {
        if (name is null || !name.StartsWith("mcp__", StringComparison.Ordinal)) return (name, server);
        var separator = name.IndexOf("__", 5, StringComparison.Ordinal);
        if (separator < 0) return (name, server);
        var serverName = name[5..separator];
        var tool = name[(separator + 2)..];
        return serverName.Length > 0 && tool.Length > 0 ? (tool, server ?? serverName) : (name, server);
    }

    // A failure from any source sticks; the first measured duration and output win.
    private static void MergeResult(RecordedTool tool, bool? error, string? errorType, double? durationMs, object? result, bool ruled, long? size)
    {
        if (error is not null) tool.Settled = true;
        MergeOutcome(tool, error, errorType, durationMs);
        if (result is not null && tool.Result is null && tool.ResultSize is null)
        {
            if (ruled)
            {
                tool.Result = result;
                tool.ResultSize = size;
            }
            tool.Settled = true;
        }
    }

    private static void MergeOutcome(RecordedTool tool, bool? error, string? errorType, double? durationMs)
    {
        if (error is { } failed)
        {
            tool.Error = tool.Error == true || failed;
            if (failed) tool.ErrorType ??= ErrorClassifier.ToolErrorType(errorType);
        }
        if (tool.DurationMs is null && durationMs is { } ms && double.IsFinite(ms) && ms >= 0) tool.DurationMs = ms;
    }

    private static void FoldOutcome(FoldedTool call, bool? error, string? errorType, double? durationMs)
    {
        var g = call.Group;
        if (error is { } failed)
        {
            var before = call.Error;
            call.Error = before == true || failed;
            g.FoldedErrors ??= 0;
            if (failed && before != true)
            {
                var type = ErrorClassifier.ToolErrorType(errorType);
                g.FoldedErrors++;
                g.FoldedErrorTypes ??= new Dictionary<string, int>(StringComparer.Ordinal);
                g.FoldedErrorTypes[type] = g.FoldedErrorTypes.GetValueOrDefault(type) + 1;
            }
        }
        if (!call.Measured && durationMs is { } ms && double.IsFinite(ms) && ms >= 0)
        {
            call.Measured = true;
            g.FoldedMeasured++;
            g.FoldedMs += ms;
            g.FoldedMaxMs = Math.Max(g.FoldedMaxMs, ms);
        }
    }

    // Past the cap a tool is folded; up to another cap of tools that may wait for approval are kept so a pause can carry them.
    private bool Add(RecordedTool tool, int max, string? agentName, bool mayWait = false)
    {
        var capped = Tools.Count >= max;
        if (capped) CapHit = true;
        if (capped && !(mayWait && Tools.Count < 2 * max)) return false;
        // Wrappers record a call's tools right after it, so those take that call's agent.
        tool.AgentKey = agentName ?? Agents.Last;
        if (agentName is null) tool.KeyCall = Agents.Calls.TryGetValue(Agents.Last, out var latest) ? latest : null;
        tool.Order = ++Agents.Counter;
        Writes++;
        if (capped) tool.Capped = true;
        Tools.Add(tool);
        return true;
    }

    private RecordedTool Fold(RecordedTool tool)
    {
        CapHit = true;
        var key = tool.Identity;
        if (overflow.TryGetValue(key, out var group))
        {
            group.Calls += tool.Calls;
        }
        else
        {
            group = new RecordedTool
            {
                Name = tool.Name ?? InteractionState.UnknownTool,
                McpServer = tool.McpServer,
                ParentTool = tool.ParentTool,
                AgentName = tool.AgentName,
                Calls = tool.Calls,
                Fired = true,
                Settled = true,
            };
            overflow[key] = group;
        }
        var o = new Outcomes();
        o.Add(tool);
        if (o.Known) group.FoldedErrors = (group.FoldedErrors ?? 0) + o.Errors;
        foreach (var (type, n) in o.ErrorTypes)
        {
            group.FoldedErrorTypes ??= new Dictionary<string, int>(StringComparer.Ordinal);
            group.FoldedErrorTypes[type] = group.FoldedErrorTypes.GetValueOrDefault(type) + n;
        }
        if (o.Measured > 0)
        {
            group.FoldedMeasured += o.Measured;
            group.FoldedMs += o.Ms;
            group.FoldedMaxMs = Math.Max(group.FoldedMaxMs, o.MaxMs);
        }
        return group;
    }

    private void RouteFolded(string id, FoldedTool entry, int max)
    {
        if (!foldedById.ContainsKey(id)) foldedOrder.AddLast(id);
        foldedById[id] = entry;
        while (foldedById.Count > max && foldedOrder.First is { } oldest)
        {
            foldedById.Remove(oldest.Value);
            foldedOrder.RemoveFirst();
        }
    }

    /// <summary>A record's failures and measured durations, and a folded group's totals (Node <c>addOutcome</c>).</summary>
    private sealed class Outcomes
    {
        internal int Errors { get; private set; }

        internal bool Known { get; private set; }

        internal double Ms { get; private set; }

        internal int Measured { get; private set; }

        internal double MaxMs { get; private set; }

        internal Dictionary<string, int> ErrorTypes { get; } = new(StringComparer.Ordinal);

        internal void Add(RecordedTool t)
        {
            if (t.Error is not null || t.FoldedErrors is not null) Known = true;
            if (t.Error == true)
            {
                Errors += t.Calls;
                var type = t.ErrorType ?? "api_error";
                ErrorTypes[type] = ErrorTypes.GetValueOrDefault(type) + t.Calls;
            }
            Errors += t.FoldedErrors ?? 0;
            foreach (var (type, n) in t.FoldedErrorTypes ?? []) ErrorTypes[type] = ErrorTypes.GetValueOrDefault(type) + n;
            if (t.DurationMs is { } ms)
            {
                Ms += ms;
                Measured += t.Calls;
                MaxMs = Math.Max(MaxMs, ms);
            }
            if (t.FoldedMeasured > 0)
            {
                Ms += t.FoldedMs;
                Measured += t.FoldedMeasured;
                MaxMs = Math.Max(MaxMs, t.FoldedMaxMs);
            }
        }
    }
}

/// <summary>
/// The UTF-8 size of a value as compact JSON, whatever its size, without building it: a value referenced from several
/// places counts at each place, measured once (memoised by reference). Cycles count as left out; a value nested past
/// <see cref="ValueCapture.MaxDepth"/> levels has no size (null), as when Node's <c>JSON.stringify</c> overflows.
/// </summary>
internal static class ValueSize
{
    internal static long? Of(object? value)
    {
        try
        {
            // A string is measured as is, anything else as compact JSON.
            return value switch
            {
                string s => Encoding.UTF8.GetByteCount(s),
                JsonElement { ValueKind: JsonValueKind.String } e => Encoding.UTF8.GetByteCount(e.GetString()!),
                _ => new Measure().Size(value, new HashSet<object>(ReferenceEqualityComparer.Instance), 1) ?? 4,
            };
        }
        catch (TooDeepException)
        {
            DebugLog.Write($"result size not measured: nested more than {ValueCapture.MaxDepth} levels");
            return null;
        }
        catch (Exception ex)
        {
            DebugLog.Write("result size could not be measured", ex);
            return null;
        }
    }

    private sealed class Measure
    {
        private readonly Dictionary<object, long> memo = new(ReferenceEqualityComparer.Instance);

        // Null for a value left out (a cycle). Containers below the top are at depth + 1.
        internal long? Size(object? value, HashSet<object> path, int depth)
        {
            switch (value)
            {
                case null:
                    return 4;
                case bool b:
                    return b ? 4 : 5;
                case string s:
                    return JsonBytes.Of(s);
                case int or long or short or byte or sbyte or uint or ulong or ushort or BigInteger:
                    return Convert.ToString(value, CultureInfo.InvariantCulture)!.Length;
                case double d:
                    return double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture).Length : 4;
                case float f:
                    return float.IsFinite(f) ? ((double)f).ToString("R", CultureInfo.InvariantCulture).Length : 4;
                case decimal m:
                    return m.ToString(CultureInfo.InvariantCulture).Length;
                case byte[] bytes:
                    // System.Text.Json writes base64.
                    return 2 + (4 * ((bytes.LongLength + 2) / 3));
                case JsonElement e:
                    return Element(e, depth);
                case JsonNode n:
                    return Element(JsonSerializer.SerializeToElement(n), depth);
            }
            if (depth > ValueCapture.MaxDepth) throw new TooDeepException();
            if (memo.TryGetValue(value, out var known)) return known;
            if (!path.Add(value)) return null;
            try
            {
                long? size = value switch
                {
                    IDictionary map => Map(map, path, depth),
                    ICollection list => List(list, path, depth),
                    IEnumerable list when IsCollection(value.GetType()) => List(list, path, depth),
                    // A lazy or one-shot sequence is never enumerated: the app still has to read it.
                    IEnumerable => null,
                    _ => Element(JsonSerializer.SerializeToElement(value, value.GetType(), JsonSerializerOptions.Default), depth),
                };
                if (size is { } s) memo[value] = s;
                return size;
            }
            finally
            {
                path.Remove(value);
            }
        }

        private static bool IsCollection(Type type) => type.GetInterfaces().Any(i => i.IsGenericType
            && (i.GetGenericTypeDefinition() == typeof(ICollection<>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>)));

        private long Map(IDictionary map, HashSet<object> path, int depth)
        {
            long size = 2;
            var first = true;
            foreach (DictionaryEntry entry in map)
            {
                if (Size(entry.Value, path, depth + 1) is not { } v) continue;
                size += (first ? 0 : 1) + JsonBytes.Of(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "") + 1 + v;
                first = false;
            }
            return size;
        }

        // Compact, with strings escaped as in the wire JSON (the source text's whitespace and escapes don't count).
        private static long Element(JsonElement e, int depth)
        {
            long size = 2;
            var first = true;
            if (e.ValueKind is JsonValueKind.Object or JsonValueKind.Array && depth > ValueCapture.MaxDepth) throw new TooDeepException();
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        size += (first ? 0 : 1) + JsonBytes.Of(p.Name) + 1 + Element(p.Value, depth + 1);
                        first = false;
                    }
                    return size;
                case JsonValueKind.Array:
                    foreach (var item in e.EnumerateArray())
                    {
                        size += (first ? 0 : 1) + Element(item, depth + 1);
                        first = false;
                    }
                    return size;
                case JsonValueKind.String:
                    return JsonBytes.Of(e.GetString()!);
                case JsonValueKind.Number:
                    return e.GetRawText().Length;
                case JsonValueKind.False:
                    return 5;
                default:
                    return 4;
            }
        }

        private long List(IEnumerable list, HashSet<object> path, int depth)
        {
            long size = 2;
            var first = true;
            foreach (var item in list)
            {
                size += (first ? 0 : 1) + (Size(item, path, depth + 1) ?? 4);
                first = false;
            }
            return size;
        }
    }

    private sealed class TooDeepException : Exception;
}
