using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking
{
    private static readonly TimeSpan InputLifetime = TimeSpan.FromHours(1);
    private static readonly BoundedMap<Continuation> continuations = [];
    // Continuation ownership must resolve before catalog metadata is ready.
    private static string InputKey(Request r, string key, string? state, bool scoped = true) => JsonSerializer.Serialize(new[] { McpValues.Text(r.Base["server_name"]), scoped ? r.Identity.AccountId : null, scoped ? r.Identity.UserId : null, scoped && r.Identity.UserId is null ? r.Identity.AnonymousId : null, r.Scope, state is null ? "tool" : "state", state ?? McpValues.Text(r.Params["name"]) ?? r.Name, key });
    private static BoundedMap<Continuation> Continuations(Request r) => r.Server.SessionId is not null ? r.State.Continuations : continuations;
    /// <summary>When calls last waited under one continuation key at once.</summary>
    private static readonly BoundedMap<InputMarker> sharedKeys = [];
    private static BoundedMap<InputMarker> SharedKeys(Request r) => r.Server.SessionId is not null ? r.State.SharedKeys : sharedKeys;
    private static readonly BoundedMap<UnresolvedInput> unresolvedInputs = [];
    private static BoundedMap<UnresolvedInput> UnresolvedInputs(Request r) => r.Server.SessionId is not null ? r.State.UnresolvedInputs : unresolvedInputs;
    internal record InputMarker(McpTracking Tracker, DateTimeOffset Until);
    internal sealed record Continuation(Request Request, DateTimeOffset Until, string CoarseKey) : InputMarker(Request.State.Tracker, Until)
    {
        internal Task<JsonArray?>? Fields;
    }
    internal sealed class UnresolvedInput(McpTracking tracker)
    {
        internal readonly McpTracking Tracker = tracker;
        internal DateTimeOffset Until;
        internal int Count;
        internal bool Shared;
    }
    internal sealed record InputEntry(string Key, string CoarseKey)
    {
        internal UnresolvedInput? Unresolved;
    }
    internal sealed record InputQuestion(string? State, bool Capture, InputEntry[] Entries)
    {
        internal readonly TaskCompletionSource<JsonObject?> Write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Registered;
    }
    private static JsonObject? InputResult(JsonObject wire) =>
        wire["error"] is null && wire["result"] is JsonObject result && McpValues.Text(result["resultType"]) == "input_required" ? result : null;
    private static JsonObject? InputRequests(JsonObject wire) => InputResult(wire)?["inputRequests"] as JsonObject;
    private static bool IsInputElicitation(JsonNode? node) => node is JsonObject input && McpValues.Text(input["method"]) == "elicitation/create";

    private static InputQuestion? PrepareInputQuestion(Request r, JsonObject wire, bool? capture = null, HashSet<string>? reserved = null)
    {
        if (r.Injected || r.Message.Method != "tools/call" || InputResult(wire) is not { } result || result["inputRequests"] is not JsonObject requests) return null;
        var state = McpValues.Text(result["requestState"]);
        var entries = requests.Where(pair => IsInputElicitation(pair.Value) && reserved?.Contains(pair.Key) != true)
            .Select(pair => new InputEntry(pair.Key, InputKey(r, pair.Key, state, scoped: false))).ToArray();
        if (entries.Length == 0) return null;
        lock (gate)
        {
            var now = RudderStackAI.Clock.GetUtcNow();
            var question = new InputQuestion(state, (capture ?? Capture(r.Options).Fallback) && r.State.Tracker.inputNamesBlockedUntil <= now, entries);
            if (r.State.Ended) return question;
            if (r.IdentityReady.IsCompletedSuccessfully)
            {
                // The client can retry before the outgoing filter observes acceptance.
                InputRequired(r, question);
                return question;
            }
            var unresolved = UnresolvedInputs(r);
            var sharedKeys = SharedKeys(r);
            foreach (var entry in entries)
            {
                if (unresolved.TryGetValue(entry.CoarseKey, out var reservation) && reservation.Until > now)
                {
                    reservation.Shared = true;
                }
                else
                {
                    unresolved[entry.CoarseKey] = reservation = new(r.State.Tracker);
                    // An unresolved caller could own any waiting question under this coarse key.
                    foreach (var (key, waiting) in Continuations(r))
                    {
                        if (waiting.CoarseKey != entry.CoarseKey || waiting.Until <= now) continue;
                        waiting.Fields = null;
                        sharedKeys[key] = new(waiting.Tracker, now + InputLifetime);
                        reservation.Shared = true;
                    }
                }
                reservation.Count++;
                reservation.Until = now + InputLifetime;
                entry.Unresolved = reservation;
            }
            BoundInputs(r, unresolved, entry => (entry.Tracker, entry.Until), now);
            BoundInputs(r, sharedKeys, entry => (entry.Tracker, entry.Until), now);
            return question;
        }
    }
    private static (InputQuestion? Retained, InputQuestion? Added) ReconcileInputQuestions(Request r, InputQuestion? question, JsonObject wire)
    {
        if (question is null) return (null, PrepareInputQuestion(r, wire));
        var result = InputResult(wire);
        var requests = question.State == McpValues.Text(result?["requestState"]) ? result?["inputRequests"] as JsonObject : null;
        if (requests is not null &&
            question.Entries.All(entry => IsInputElicitation(requests[entry.Key])) && requests.Count(pair => IsInputElicitation(pair.Value)) == question.Entries.Length)
        {
            return (question, null);
        }

        var retained = new List<InputEntry>();
        lock (gate)
        {
            var map = Continuations(r);
            var unresolved = UnresolvedInputs(r);
            foreach (var entry in question.Entries)
            {
                if (IsInputElicitation(requests?[entry.Key]))
                {
                    retained.Add(entry);
                    continue;
                }
                if (question.Registered)
                {
                    var key = InputKey(r, entry.Key, question.State);
                    if (map.TryGetValue(key, out var waiting) && ReferenceEquals(waiting.Request, r)) map.Remove(key);
                }
                else
                {
                    ReleaseUnresolved(unresolved, entry);
                }
            }
        }
        if (retained.Count == 0) question.Write.TrySetResult(null);
        return (retained.Count == 0 ? null : question with { Entries = [.. retained] },
            PrepareInputQuestion(r, wire, question.Capture, [.. retained.Select(entry => entry.Key)]));
    }
    private static void ReleaseUnresolved(BoundedMap<UnresolvedInput> unresolved, InputEntry entry)
    {
        if (entry.Unresolved is { } own && --own.Count == 0 && unresolved.TryGetValue(entry.CoarseKey, out var stored) && ReferenceEquals(stored, own))
            unresolved.Remove(entry.CoarseKey);
    }
    private static void InputRequired(Request r, InputQuestion question)
    {
        lock (gate)
        {
            if (r.State.Ended) return;
            question.Registered = true;
            var now = RudderStackAI.Clock.GetUtcNow();
            var until = now + InputLifetime;
            var (map, sharedKeys, unresolved) = (Continuations(r), SharedKeys(r), UnresolvedInputs(r));
            foreach (var entry in question.Entries)
            {
                var key = InputKey(r, entry.Key, question.State);
                var ambiguous = entry.Unresolved?.Shared == true;
                ReleaseUnresolved(unresolved, entry);
                if (unresolved.TryGetValue(entry.CoarseKey, out var pending) && pending.Until > now) ambiguous = pending.Shared = true;
                var shared = ambiguous || (map.TryGetValue(key, out var waiting) && waiting.Until > now) || (sharedKeys.TryGetValue(key, out var marker) && marker.Until > now);
                if (shared) sharedKeys[key] = new(r.State.Tracker, until);
                map[key] = new(r, until, entry.CoarseKey);
            }
            BoundInputs(r, map, entry => (entry.Tracker, entry.Until), now);
            BoundInputs(r, sharedKeys, entry => (entry.Tracker, entry.Until), now);
            if (!question.Capture || r.State.Tracker.inputNamesBlockedUntil > now) return;
            foreach (var entry in question.Entries)
            {
                var key = InputKey(r, entry.Key, question.State);
                if (map.TryGetValue(key, out var stored) && (!sharedKeys.TryGetValue(key, out var marker) || marker.Until <= now))
                    stored.Fields = FieldsWhenAccepted(question.Write.Task, entry.Key);
            }
        }
    }
    // A late-identity registration can see an already-completed write under the lock.
    private static async Task<JsonArray?> FieldsWhenAccepted(Task<JsonObject?> write, string key) =>
        (await write.ConfigureAwait(ConfigureAwaitOptions.ForceYielding))?[key] is JsonObject input && IsInputElicitation(input) ? McpValues.RequestedFields(input["params"]) : null;
    private static void BoundInputs<T>(Request r, BoundedMap<T> map, Func<T, (McpTracking Tracker, DateTimeOffset Until)> marker, DateTimeOffset now)
    {
        var limit = r.State.ContinuationLimit;
        if (map.Count <= limit) return;
        foreach (var key in map.Where(pair => marker(pair.Value).Until <= now).Select(pair => pair.Key).ToArray()) map.Remove(key);
        while (map.Count > limit)
        {
            map.Remove(map.Oldest, out var evicted);
            marker(evicted).Tracker.inputNamesBlockedUntil = now + InputLifetime;
        }
    }
    private static Action? InputResponses(Request r, bool retryCapture)
    {
        if (r.Params["inputResponses"] is not JsonObject responses) return null;
        Request? position = null;
        var completed = new List<(string Action, Request? Original, Task<JsonArray?>? Fields)>();
        foreach (var pair in responses)
        {
            var action = pair.Value is JsonObject response ? McpValues.Text(response["action"]) : null;
            if (action is not ("accept" or "decline" or "cancel")) continue;
            Request? original = null; Task<JsonArray?>? fields = null;
            lock (gate)
            {
                if (Continuations(r).Remove(InputKey(r, pair.Key, McpValues.Text(r.Params["requestState"])), out var entry) && entry.Until > RudderStackAI.Clock.GetUtcNow()) (original, fields) = (entry.Request, retryCapture ? entry.Fields : null);
            }
            position ??= original;
            completed.Add((action, original, fields));
        }
        if (r.Scope.Length > 0 || r.DerivedSession is not null)
        {
            // A position from another counter scope (a late answer in a new session) is not reused.
            if (position is null || position.CounterKey != CounterKey(r))
            {
                Position(r, countRetry: false);
            }
            else
            {
                r.Counter = position.Counter; r.CounterKey = position.CounterKey;
                foreach (var key in new[] { "call_index", "ms_since_previous_call" })
                    if (position.Extra[key] is { } value) r.Extra[key] = value.DeepClone();
            }
            r.Extra.Remove("retry_count");
        }
        // Emit continuation metadata only after the catalog resolves the tool name.
        return () => FlushCoordinator.TrackPending(Publish());

        async Task Publish()
        {
            foreach (var (action, original, fields) in completed)
            {
                var p = r.Base.DeepClone().AsObject(); p["tool_name"] = r.Name; p["elicitation_action"] = action;
                if (original is not null)
                {
                    p["request_id"] = McpValues.RequestId(original.Message.Id.Id);
                    // The retry's arrival ends the user's response interval; catalog discovery only delays publication.
                    p["duration_ms"] = Stopwatch.GetElapsedTime(original.End ?? original.Start, r.Arrived).TotalMilliseconds;
                    if (fields is not null && await fields.ConfigureAwait(false) is { } names && Capture(r.Options).Fallback)
                    {
                        lock (gate)
                            if (original.State.Tracker.inputNamesBlockedUntil <= RudderStackAI.Clock.GetUtcNow()) p["requested_fields"] = names;
                    }
                }
                Send(r, "mcp_elicitation_completed", p);
            }
        }
    }
}
