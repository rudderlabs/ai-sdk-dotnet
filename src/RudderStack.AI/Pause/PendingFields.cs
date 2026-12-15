using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>How a pending record's field is written and checked (Node <c>PENDING_*_FIELDS</c> kinds).</summary>
internal enum PendingKind
{
    /// <summary>A string, written when nonempty.</summary>
    Str,

    /// <summary>A boolean, always written.</summary>
    Bool,

    /// <summary>A boolean, written only when set.</summary>
    OptBool,

    /// <summary>A nonnegative safe integer, always written.</summary>
    Int,

    /// <summary>A nonnegative safe integer, written only when set.</summary>
    OptInt,

    /// <summary>A finite nonnegative number, written only when set.</summary>
    OptFloat,
}

/// <summary>The portable keys of <c>pending_calls</c> and <c>pending_tools</c> records, and their value checks.</summary>
internal static class PendingFields
{
    internal static readonly (string Key, PendingKind Kind)[] Call =
    [
        ("call_event_pending", PendingKind.Bool),
        ("call_event_emitted", PendingKind.Bool),
        ("provider", PendingKind.Str),
        ("model", PendingKind.Str),
        ("raw_model", PendingKind.Str),
        ("requested_model", PendingKind.Str),
        ("agent_name", PendingKind.Str),
        ("call_count", PendingKind.Int),
        ("call_index", PendingKind.OptInt),
        ("report_sequence", PendingKind.OptInt),
        ("span_id", PendingKind.Str),
        ("error_count", PendingKind.Int),
        ("input_tokens", PendingKind.Int),
        ("output_tokens", PendingKind.Int),
        ("reasoning_tokens", PendingKind.OptInt),
        ("cached_input_tokens", PendingKind.Int),
        ("cache_write_tokens", PendingKind.Int),
        ("cache_write_1h_tokens", PendingKind.Int),
        ("cost_usd", PendingKind.OptFloat),
        ("cost_explicit", PendingKind.OptBool),
        ("cost_source", PendingKind.Str),
        ("credits", PendingKind.OptFloat),
        ("credits_explicit", PendingKind.OptBool),
        ("call_purpose", PendingKind.Str),
        ("fallback_used", PendingKind.OptBool),
        ("byok", PendingKind.OptBool),
        ("latency_ms", PendingKind.OptFloat),
        ("time_to_first_token_ms", PendingKind.OptFloat),
        ("finish_reason", PendingKind.Str),
        ("error_type", PendingKind.Str),
        ("response_id", PendingKind.Str),
        ("service_tier", PendingKind.Str),
        ("server_tool_call_count", PendingKind.Int),
        ("server_tool_cost_usd", PendingKind.OptFloat),
        ("usage_known", PendingKind.OptBool),
        ("from_span", PendingKind.OptBool),
        ("matched", PendingKind.OptBool),
        ("started_at", PendingKind.OptFloat),
        ("ended_at", PendingKind.OptFloat),
    ];

    internal static readonly (string Key, PendingKind Kind)[] Tool =
    [
        ("tool_name", PendingKind.Str),
        ("raw_name", PendingKind.Str),
        ("tool_call_id", PendingKind.Str),
        ("agent_name", PendingKind.Str),
        ("agent_key", PendingKind.Str),
        ("mcp_server", PendingKind.Str),
        ("parent_tool", PendingKind.Str),
        ("call_count", PendingKind.Int),
        ("error", PendingKind.OptBool),
        ("error_type", PendingKind.Str),
        ("duration_ms", PendingKind.OptFloat),
        ("settled", PendingKind.Bool),
        ("fired", PendingKind.Bool),
        ("structured_candidate", PendingKind.OptBool),
        ("result_seen", PendingKind.OptBool),
        ("tool_event_emitted", PendingKind.OptBool),
        ("error_count", PendingKind.OptInt),
        ("measured_count", PendingKind.OptInt),
        ("total_duration_ms", PendingKind.OptFloat),
        ("max_duration_ms", PendingKind.OptFloat),
    ];

    internal static readonly string[] CallFlags = ["last", "last_ok", "history_only", "unpriced", "fees_unknown", "input_truncated"];

    internal static readonly string[] ToolFlags = ["overflow"];

    private static readonly string[] LegacyKept =
    [
        .. Call.Select(f => f.Key), "last", "last_ok", "history_only", "unpriced", "fees_unknown", "span_source", "rule_outcome",
        "uncredited", "input_messages", "input_truncated", "output_text", "output_tool_calls",
    ];

    private const double MaxSafe = 9007199254740991;

    private static readonly Regex Rfc3339 = new(
        @"^(\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2})(?:\.(\d+))?([Zz]|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool Number(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    internal static bool SafeInt(JsonNode? node, double min, out double value) =>
        Number(node, out value) && value >= min && value == Math.Truncate(value) && value <= MaxSafe;

    internal static bool Text(JsonNode? node, out string value)
    {
        value = "";
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return false;
        value = v.GetValue<string>();
        return true;
    }

    internal static bool NonEmpty(JsonNode? node) => Text(node, out var s) && s.Length > 0;

    internal static bool Boolean(JsonNode? node) => node is JsonValue v && (v.GetValueKind() is JsonValueKind.True or JsonValueKind.False);

    /// <summary>Whether <paramref name="p"/>'s fields hold what their kind says (a key that is absent passes).</summary>
    internal static bool Fields((string Key, PendingKind Kind)[] fields, JsonObject p)
    {
        foreach (var (key, kind) in fields)
        {
            if (!p.ContainsKey(key)) continue;
            var v = p[key];
            var ok = kind switch
            {
                PendingKind.Str => Text(v, out _),
                PendingKind.Bool or PendingKind.OptBool => Boolean(v),
                PendingKind.Int or PendingKind.OptInt => SafeInt(v, 0, out _),
                _ => Number(v, out var d) && d >= 0,
            };
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// A pending call written by Go (<c>twin_matched</c>, <c>usage_unknown</c>, RFC 3339 times) or Python (<c>*_ns</c>) as
    /// current keys; other records pass unchanged. Only keys the SDK reads are copied.
    /// </summary>
    internal static JsonNode? Canonical(JsonNode? record)
    {
        if (record is not JsonObject r) return record;
        string[] edges = ["started", "ended"];
        var legacy = (!r.ContainsKey("matched") && r.ContainsKey("twin_matched")) ||
            (!r.ContainsKey("usage_known") && Boolean(r["usage_unknown"])) ||
            edges.Any(e => (r[e + "_at"] is JsonValue s && s.GetValueKind() == JsonValueKind.String) ||
                (!r.ContainsKey(e + "_at") && r[e + "_ns"] is JsonValue n && n.GetValueKind() == JsonValueKind.Number));
        if (!legacy) return record;
        var p = new JsonObject();
        foreach (var key in LegacyKept)
        {
            if (r.ContainsKey(key)) p[key] = r[key]?.DeepClone();
        }
        if (!r.ContainsKey("matched") && r.ContainsKey("twin_matched")) p["matched"] = r["twin_matched"]?.DeepClone();
        if (!r.ContainsKey("usage_known") && Boolean(r["usage_unknown"])) p["usage_known"] = !r["usage_unknown"]!.GetValue<bool>();
        foreach (var edge in edges)
        {
            var key = edge + "_at";
            if (r.ContainsKey(key))
            {
                // An unreadable time stays text, which no field check accepts: the snapshot is unusable.
                if (Text(p[key], out var at) && Rfc3339Ms(at) is { } ms) p[key] = ms;
            }
            else if (Number(r[edge + "_ns"], out var ns))
            {
                p[key] = ns / 1e6;
            }
        }
        return p;
    }

    // RFC 3339 text as epoch milliseconds, keeping sub-millisecond digits; null when it is not RFC 3339.
    private static JsonValue? Rfc3339Ms(string text)
    {
        var m = Rfc3339.Match(text);
        if (!m.Success) return null;
        if (!DateTimeOffset.TryParse(m.Groups[1].Value + m.Groups[3].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var whole)) return null;
        var fraction = m.Groups[2].Success ? double.Parse("0." + m.Groups[2].Value, CultureInfo.InvariantCulture) * 1000 : 0;
        return JsonValue.Create(whole.ToUnixTimeMilliseconds() + fraction);
    }
}
