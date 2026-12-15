using System.Collections.Frozen;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>An interaction's fixed fields, as every event it sends carries them (Node <c>#base</c>).</summary>
internal sealed record InteractionInfo(
    string Id,
    string ConversationId,
    string Trigger,
    string? Feature,
    string? Surface,
    string? AccountId,
    string? OnBehalfOf,
    string? TriggerSource,
    string? TaskName,
    string? TriggerEventId,
    string? ParentInteractionId,
    string? AgentVersion,
    string? Variant);

/// <summary>Builds the properties of an interaction's events (Node <c>interaction.ts</c> <c>#base</c>, <c>#callEvent</c>, custom properties).</summary>
internal static class EventBuilder
{
    internal static JsonObject Base(InteractionInfo i)
    {
        var p = new JsonObject { ["conversation_id"] = i.ConversationId, ["interaction_id"] = i.Id };
        Set(p, "feature", i.Feature);
        Set(p, "surface", i.Surface);
        Set(p, "account_id", i.AccountId);
        Set(p, "on_behalf_of", i.OnBehalfOf);
        Set(p, "trigger_source", i.TriggerSource);
        Set(p, "task_name", i.TaskName);
        Set(p, "trigger_event_id", i.TriggerEventId);
        Set(p, "parent_interaction_id", i.ParentInteractionId);
        Set(p, "agent_version", i.AgentVersion);
        Set(p, "variant", i.Variant);
        return p;
    }

    /// <summary>The <c>ai_llm_response_received</c> properties of one call; content only when it was captured.</summary>
    internal static JsonObject CallEvent(InteractionInfo i, RecordedCall c, bool content)
    {
        var p = Base(i);
        Set(p, "agent_name", c.AgentName);
        p["provider"] = c.Provider;
        p["model"] = c.Model;
        Set(p, "requested_model", c.RequestedModel);
        p["input_tokens"] = c.InputTokens;
        p["output_tokens"] = c.OutputTokens;
        if (c.ReasoningTokens is { } reasoning) p["reasoning_tokens"] = reasoning;
        p["total_tokens"] = Totals.Add(c.InputTokens, c.OutputTokens);
        p["cached_input_tokens"] = c.CachedInputTokens;
        p["cache_write_tokens"] = c.CacheWriteTokens;
        if (c.CacheWrite1hTokens > 0) p["cache_write_1h_tokens"] = c.CacheWrite1hTokens;
        Set(p, "service_tier", c.ServiceTier);
        if (c.ServerToolCallCount > 0) p["server_tool_call_count"] = c.ServerToolCallCount;
        if (c.ServerToolCostUsd is { } fee) p["server_tool_cost_usd"] = (double)fee;
        if (c.CostUsd is { } cost)
        {
            p["cost_usd"] = (double)cost;
            p["cost_source"] = (c.CostSource ?? CostSource.Registered).Wire();
        }
        if (c.Credits is { } credits) p["credits"] = (double)credits;
        if (c.LatencyMs is { } latency) p["latency_ms"] = (long)Math.Round(latency, MidpointRounding.AwayFromZero);
        if (c.TimeToFirstTokenMs is { } ttft) p["time_to_first_token_ms"] = (long)Math.Round(ttft, MidpointRounding.AwayFromZero);
        Set(p, "call_purpose", c.CallPurpose);
        if (c.FallbackUsed is { } fallback) p["fallback_used"] = fallback;
        if (c.Byok is { } byok) p["byok"] = byok;
        Set(p, "response_id", c.ResponseId);
        Set(p, "finish_reason", c.FinishReason);
        Set(p, "error_type", c.ErrorType);
        if (c.CallIndex > 0) p["call_index"] = c.CallIndex;
        Set(p, "span_id", c.SpanId);
        if (content && c.Content is { } fields)
        {
            if (fields.InputMessages is { } messages)
            {
                p["input_messages"] = messages.DeepClone();
                if (fields.InputTruncated) p["input_truncated"] = true;
            }
            if (fields.OutputText is { } text) p["output_text"] = text;
            if (fields.OutputToolCalls is { } calls) p["output_tool_calls"] = calls.DeepClone();
        }
        return p;
    }

    /// <summary>
    /// Custom properties the app passed: SDK-owned names (<paramref name="reserved"/>, then <paramref name="sdk"/>) are
    /// ignored, content names need their capture, and values are copied as app maps are (cycles, depth, value bound).
    /// </summary>
    internal static JsonObject Custom(
        IReadOnlyDictionary<string, object?>? extra, ResolvedCapture capture, FrozenSet<string> reserved, JsonObject? sdk, CaptureReport report)
    {
        if (extra is null) return [];
        try
        {
            return ValueCapture.AppMap(
                extra,
                key =>
                {
                    var normalized = ContentProperties.NormalizePropertyKey(key);
                    return !ContentProperties.DropContentProperty(key, capture) && !reserved.Contains(normalized) &&
                        (sdk is null || !sdk.ContainsKey(normalized));
                },
                report);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "end", ex);
            return [];
        }
    }

    /// <summary>
    /// <paramref name="sdk"/> over <paramref name="custom"/>; a custom key whose snake_case form the SDK sends is dropped.
    /// Returns the custom keys kept, which go first when the event must shrink.
    /// </summary>
    internal static (JsonObject Properties, List<string> Custom) Merge(JsonObject custom, JsonObject sdk)
    {
        var p = new JsonObject();
        var kept = new List<string>();
        foreach (var (key, value) in custom.ToList())
        {
            if (sdk.ContainsKey(key) || sdk.ContainsKey(ContentProperties.NormalizePropertyKey(key))) continue;
            custom.Remove(key);
            p[key] = value;
            kept.Add(key);
        }
        foreach (var (key, value) in sdk.ToList())
        {
            sdk.Remove(key);
            p[key] = value;
        }
        return (p, kept);
    }

    /// <summary>
    /// When the event would stay over the properties budget after the SDK's own trimming, the custom keys go
    /// (Node <c>fitResponseProperties</c>/<c>fitToolEventProperties</c>); true when they went.
    /// </summary>
    internal static bool FitCustom(string eventName, JsonObject properties, IReadOnlyCollection<string> custom)
    {
        if (custom.Count == 0 || !JsonTree.TrySnapshot(properties, out var snapshot) || snapshot is not Dictionary<string, object?> plain) return false;
        var fitted = EventFitter.FitProperties(eventName, plain);
        if (JsonBytes.Of(fitted) <= EventFitter.MaxPropertiesBytes) return false;
        foreach (var key in custom) properties.Remove(key);
        return true;
    }

    /// <summary>Text masked as <c>prompt_text</c> is; null when masking withholds it.</summary>
    internal static string? Mask(string text)
    {
        try
        {
            var masked = Redactor.Apply(text, RudderStackAI.Options);
            return masked.Withheld ? null : masked.Text;
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "redact", ex);
            return null;
        }
    }

    /// <summary>
    /// Masks every string of captured call content (Node <c>buildCallContent</c>): a field whose masking withholds a
    /// string is left out (<c>input_messages</c> with <c>input_truncated</c>).
    /// </summary>
    internal static CallContentFields? MaskContent(CallContentFields? content)
    {
        if (content is null) return null;
        var raw = content.InputMessages?.DeepClone().AsArray();
        var messages = content.InputMessages is { } m && MaskStrings(m) ? WithoutUriQueries(raw!, m) : null;
        var text = content.OutputText is { } t ? Mask(t) : null;
        var calls = content.OutputToolCalls is { } c && MaskStrings(c) ? c : null;
        return messages is null && text is null && calls is null
            ? null
            : new CallContentFields(messages, messages is not null && content.InputTruncated, text, calls);
    }

    // Masked messages with each uri part's URL cut at its query string and fragment. raw is the same messages before
    // masking: it says which parts are uri parts (a redact hook can change type). Null when masking withholds a cut URL,
    // as for any withheld string.
    private static JsonArray? WithoutUriQueries(JsonArray raw, JsonArray masked)
    {
        for (var i = 0; i < masked.Count && i < raw.Count; i++)
        {
            if (masked[i] is not JsonObject { } m || m["parts"] is not JsonArray parts
                || raw[i] is not JsonObject { } r || r["parts"] is not JsonArray rawParts)
            {
                continue;
            }
            for (var j = 0; j < parts.Count && j < rawParts.Count; j++)
            {
                if (parts[j] is JsonObject p && p["uri"] is JsonValue u && u.TryGetValue<string>(out var uri)
                    && rawParts[j] is JsonObject rp && rp["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "uri"
                    && rp["uri"] is JsonValue ru && ru.TryGetValue<string>(out var rawUri))
                {
                    if (CutUri(rawUri, uri) is not { } cut) return null;
                    p["uri"] = cut;
                }
            }
        }
        return masked;
    }

    // A masked URI without its query string and fragment: the URI's part before the first ? or #, masked on its own, when
    // masking the rest on its own as well gives the masked URI. Otherwise a masked value runs across the cut and the URI
    // is sent as [secret]. Null when masking withholds either part.
    private static string? CutUri(string raw, string masked)
    {
        var at = raw.AsSpan().IndexOfAny('?', '#');
        if (at < 0) return masked;
        // Built-in patterns first, so RedactHook never sees a piece of a value they hide whole.
        if (RudderStackAI.Options.Redact && BuiltIn(raw[..at]) + BuiltIn(raw[at..]) != BuiltIn(raw)) return "[secret]";
        if (Mask(raw[..at]) is not { } head || Mask(raw[at..]) is not { } rest) return null;
        return head + rest == masked ? head : "[secret]";
    }

    private static string? BuiltIn(string text) => Redactor.MaskWith(RedactionRules.BuiltIn, text);

    // False when masking withholds one string (the whole field is left out).
    private static bool MaskStrings(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    if (o[key] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (Mask(s) is not { } masked) return false;
                        o[key] = masked;
                    }
                    else if (!MaskStrings(o[key]))
                    {
                        return false;
                    }
                }
                return true;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (Mask(s) is not { } masked) return false;
                        a[i] = masked;
                    }
                    else if (!MaskStrings(a[i]))
                    {
                        return false;
                    }
                }
                return true;
            default:
                return true;
        }
    }

    private static void Set(JsonObject p, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value)) p[key] = value;
    }
}
