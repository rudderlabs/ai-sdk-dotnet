using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>Strict checks of a snapshot (Node <c>resumeOptions</c> and <c>validPending</c>): what is not a paused run is refused whole.</summary>
internal static class SnapshotValidator
{
    private static readonly string[] Times = ["started_at", "ended_at"];

    // A TimeSpan holds about 9.2e14 ms.
    private const double MaxPausedMs = 9e14;
    private const double MaxEpochMs = 253402300799999;

    private static readonly string[] Counters = ["report_count", "successful_call_sequence", "pending_compactions", "call_sequence"];

    /// <summary>The reason <paramref name="node"/> is not a snapshot, or null; <paramref name="canonical"/> is then an owned copy with legacy pending calls rewritten.</summary>
    internal static string? Validate(JsonNode? node, out JsonObject? canonical)
    {
        canonical = null;
        if (node is not JsonObject r) return "not an object";
        if (!PendingFields.NonEmpty(r["interaction_id"]) || !PendingFields.NonEmpty(r["conversation_id"])) return "interaction_id and conversation_id must be nonempty strings";
        if (!PendingFields.Text(r["trigger"], out var trigger) || (trigger != "user" && trigger != "system")) return "trigger must be user or system";
        if (!PendingFields.SafeInt(r["pause_count"], 1, out _)) return "pause_count must be a positive integer";
        if (!PendingFields.SafeInt(r["total_paused_ms"], 0, out var pausedMs) || pausedMs > MaxPausedMs) return "total_paused_ms must be a nonnegative integer";
        if (!PendingFields.SafeInt(r["paused_at"], 0, out _)) return "paused_at must be a nonnegative integer";
        foreach (var key in Counters)
        {
            if (r.ContainsKey(key) && !PendingFields.SafeInt(r[key], 0, out _)) return key + " must be a nonnegative integer";
        }
        if (r.ContainsKey("context") && r["context"] is not JsonObject) return "context must be an object";
        if (r.ContainsKey("session_id") && !PendingFields.SafeInt(r["session_id"], 1, out _)) return "session_id must be a positive integer";
        if (r.ContainsKey("counted_tool_ids") && !(r["counted_tool_ids"] is JsonArray ids && ids.All(PendingFields.NonEmpty))) return "counted_tool_ids must be nonempty strings";

        var copy = (JsonObject)r.DeepClone();
        if (copy.ContainsKey("pending_calls"))
        {
            if (copy["pending_calls"] is not JsonArray calls) return "pending_calls must be an array";
            for (var i = 0; i < calls.Count; i++)
            {
                // A record already in canonical form stays: a node cannot be assigned under its own parent.
                if (PendingFields.Canonical(calls[i]) is { } canon && !ReferenceEquals(canon, calls[i])) calls[i] = canon;
            }
            if (!calls.All(c => ValidRecord(c, PendingFields.Call, PendingFields.CallFlags, content: true))) return "pending_calls holds a malformed record";
        }
        if (copy.ContainsKey("pending_tools"))
        {
            if (copy["pending_tools"] is not JsonArray tools) return "pending_tools must be an array";
            if (!tools.All(t => ValidRecord(t, PendingFields.Tool, PendingFields.ToolFlags, content: false))) return "pending_tools holds a malformed record";
        }
        canonical = copy;
        return null;
    }

    private static bool ValidRecord(JsonNode? record, (string Key, PendingKind Kind)[] fields, string[] flags, bool content)
    {
        if (record is not JsonObject p) return false;
        if (!PendingFields.Fields(fields, p)) return false;
        // A time past the last representable date would throw mid-restore, leaving half a run.
        if (content && Times.Any(k => p.ContainsKey(k) && PendingFields.Number(p[k], out var ms) && ms > MaxEpochMs)) return false;
        if (p.ContainsKey("span_source") && !ValidSpanSource(p["span_source"])) return false;
        if (!content && p.ContainsKey("error_types") && !ValidCounts(p["error_types"])) return false;
        if (flags.Any(f => p.ContainsKey(f) && !PendingFields.Boolean(p[f]))) return false;
        if (p.ContainsKey("rule_outcome") && !ValidRuleOutcome(p["rule_outcome"])) return false;
        return !content || ValidContent(p);
    }

    private static bool ValidRuleOutcome(JsonNode? node)
    {
        if (node is not JsonObject o) return false;
        if (!PendingFields.Boolean(o["suppressed"]) || o["properties"] is not JsonObject) return false;
        if (o.ContainsKey("error_type") && !(PendingFields.Text(o["error_type"], out var type) && type == "api_error")) return false;
        return !o.ContainsKey("result_size_bytes") || PendingFields.SafeInt(o["result_size_bytes"], 0, out _);
    }

    private static bool ValidSpanSource(JsonNode? node)
    {
        if (node is not JsonObject s) return false;
        foreach (var key in new[] { "traceId", "spanId" })
        {
            if (!PendingFields.Text(s[key], out _)) return false;
        }
        foreach (var key in new[] { "parentSpanId", "responseId", "requestModel", "responseModel", "ancestorsComplete" })
        {
            if (s.ContainsKey(key) && !(key == "ancestorsComplete" ? PendingFields.Boolean(s[key]) : PendingFields.Text(s[key], out _))) return false;
        }
        foreach (var key in new[] { "start", "end" })
        {
            if (!PendingFields.Number(s[key], out var d) || d < 0) return false;
        }
        foreach (var key in new[] { "usage", "output", "error", "llm" })
        {
            if (!PendingFields.Boolean(s[key])) return false;
        }
        return s["ancestors"] is JsonArray a && a.All(x => PendingFields.Text(x, out _));
    }

    private static bool ValidCounts(JsonNode? node) =>
        node is JsonObject o && o.All(p => PendingFields.SafeInt(p.Value, 0, out _));

    // Stored call content in the event schema's shape; never JSON null.
    private static bool ValidContent(JsonObject p)
    {
        static bool List(JsonObject p, string key, Func<JsonObject, bool> ok) =>
            !p.ContainsKey(key) || (p[key] is JsonArray a && a.All(x => x is JsonObject o && ok(o)));
        return List(p, "input_messages", m => PendingFields.Text(m["role"], out _) && m["parts"] is JsonArray parts && parts.All(x => x is JsonObject part && PendingFields.Text(part["type"], out _))) &&
            List(p, "output_tool_calls", t => PendingFields.Text(t["name"], out _)) &&
            (!p.ContainsKey("output_text") || PendingFields.Text(p["output_text"], out _));
    }
}

/// <summary>Reads of scalar snapshot fields (Node <c>text</c> and <c>ms</c>).</summary>
internal static class SnapshotText
{
    internal static string? Of(JsonObject s, string key) => PendingFields.Text(s[key], out var v) ? v : null;

    internal static long? PositiveInt(JsonObject s, string key) => PendingFields.SafeInt(s[key], 1, out var v) ? (long)v : null;

    /// <summary>A nonnegative whole number, 0 when absent or not one.</summary>
    internal static long Count(JsonObject s, string key) => PendingFields.Number(s[key], out var v) && v > 0 ? (long)v : 0;
}

/// <summary>The provider/response ID pairs a snapshot lists.</summary>
internal static class SnapshotSeen
{
    internal static IEnumerable<(string Provider, string Id)> Pairs(JsonObject s)
    {
        if (s["seen_response_ids"] is not JsonArray pairs) yield break;
        foreach (var pair in pairs)
        {
            if (pair is JsonArray { Count: 2 } a && PendingFields.Text(a[0], out var provider) && PendingFields.Text(a[1], out var id)) yield return (provider, id);
        }
    }
}

/// <summary>The message context a snapshot carries, filled under the restoring call's own (Node <c>mergeAppMaps</c>).</summary>
internal static class SnapshotContext
{
    /// <summary>
    /// The live context over the snapshot's keys it leaves unset; <c>library</c> is never taken from a snapshot. The live
    /// map is not copied: each event's walk reads it, within its bound, as it reads any app map.
    /// </summary>
    internal static IReadOnlyDictionary<string, object?>? Merge(JsonObject snapshot, IReadOnlyDictionary<string, object?>? live)
    {
        // An inherited run's context: the snapshot fills the app's map, and the run's cookie session stays outside it, so
        // each event still adds it after the walk.
        if (live is SessionContext inherited) return new SessionContext(Merge(snapshot, inherited.App), inherited.SessionId);
        if (snapshot["context"] is not JsonObject stored) return live;
        var kept = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in stored)
        {
            if (key != "library") kept[key] = Plain(value);
        }
        if (kept.Count == 0) return live;
        // A restore in a restored run's scope fills that run's view rather than wrapping it, so repeated restores keep one
        // layer. Only stored keys are read.
        if (live is Merged earlier) return earlier.Filled(kept);
        return live is null ? kept : new Merged(live, kept);
    }

    /// <summary>The live map's entries as it yields them, then the stored ones it lacks.</summary>
    internal sealed class Merged(IReadOnlyDictionary<string, object?> live, Dictionary<string, object?> stored) : IReadOnlyDictionary<string, object?>
    {
        internal IReadOnlyDictionary<string, object?> Live => live;

        internal Dictionary<string, object?> Stored => stored;

        // The same view with later stored keys under this one's, which win as an outer layer's live keys would.
        internal Merged Filled(Dictionary<string, object?> later)
        {
            var combined = new Dictionary<string, object?>(stored, StringComparer.Ordinal);
            foreach (var (key, value) in later) combined.TryAdd(key, value);
            return new Merged(live, combined);
        }

        public object? this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        public IEnumerable<object?> Values => this.Select(p => p.Value);
        public int Count => Keys.Count();
        // By exact key, as enumeration tells live keys from stored ones.
        public bool ContainsKey(string key) => MessageContext.HasKey(live, key) || stored.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) =>
            MessageContext.HasKey(live, key) ? live.TryGetValue(key, out value) : stored.TryGetValue(key, out value);

        // The keys in enumeration order, read from the maps' keys: no live value is read.
        public IEnumerable<string> Keys
        {
            get
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in live.Keys)
                {
                    seen.Add(key);
                    yield return key;
                }
                foreach (var key in stored.Keys)
                {
                    if (!seen.Contains(key)) yield return key;
                }
            }
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in live)
            {
                seen.Add(entry.Key);
                yield return entry;
            }
            foreach (var entry in stored)
            {
                if (!seen.Contains(entry.Key)) yield return entry;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>JSON for plain values (<see cref="JsonTree"/> forms); a number JSON cannot hold is null.</summary>
    internal static JsonNode? FromPlain(object? value) => value switch
    {
        null => null,
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        double d => double.IsFinite(d) ? JsonValue.Create(d) : null,
        System.Numerics.BigInteger big => JsonNode.Parse(big.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        Dictionary<string, object?> o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, FromPlain(p.Value)))),
        List<object?> a => new JsonArray([.. a.Select(FromPlain)]),
        _ => null,
    };

    internal static object? Plain(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => o.ToDictionary(p => p.Key, p => Plain(p.Value), StringComparer.Ordinal),
        JsonArray a => a.Select(Plain).ToList(),
        JsonValue v => v.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => v.GetValue<string>(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Number => long.TryParse(v.ToJsonString(), out var l) ? l : double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        },
        _ => null,
    };
}
