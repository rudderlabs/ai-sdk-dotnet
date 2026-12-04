extern alias Rudder;

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Rudder::RudderStack.Model;

namespace RudderStack.AI;

/// <summary>What an SDK span reports when it ends.</summary>
/// <param name="Name">The span name.</param>
/// <param name="Attributes">The span's own attributes, including <c>gen_ai.operation.name</c> and <c>rudderstack.span_source</c>.</param>
/// <param name="EndedAt">When it ended.</param>
/// <param name="Failed">Its status is error.</param>
/// <param name="ErrorType">The <c>exception.type</c> of a failed span.</param>
/// <param name="ErrorMessage">The <c>exception.message</c> and status message of a failed span; kept only with span message capture on.</param>
/// <param name="ToolSpan">A manual span's declared operation determines its content kind.</param>
/// <param name="ContentMasked">The content attributes were masked already (a wrapper's call content).</param>
internal sealed record SpanDraft(
    string Name,
    IReadOnlyDictionary<string, JsonNode?> Attributes,
    DateTimeOffset EndedAt,
    bool Failed,
    string? ErrorType,
    string? ErrorMessage,
    bool ContentMasked,
    bool? ToolSpan = null);

/// <summary>The <c>ai_otel_span</c> track call, as plain values the client serialises.</summary>
internal sealed record SpanWire(
    string? UserId, string? AnonymousId, DateTimeOffset Timestamp, Dictionary<string, object?> Properties, RudderContext Context);

/// <summary>Maps one ended SDK span to its <c>ai_otel_span</c> message (Node <c>normalizedSpanToTrackMessage</c>).</summary>
internal static class SpanMessage
{
    /// <summary><c>properties.schema_version</c>: the <c>ai-otel-span-v0.1</c> schema.</summary>
    internal const string SchemaVersion = "0.1";

    /// <summary>The message budget in compact-JSON UTF-8 bytes (the event's own budget, 2000 above the 30000 bytes of an event's properties).</summary>
    internal const int MaxBytes = 32_000;

    internal const string EventName = "ai_otel_span";

    private const int MinValueBytes = 256;
    private const string Truncation = "...[truncated]";
    private const string IsoMilliseconds = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>The message, or null when it cannot fit <see cref="MaxBytes"/> even with its longest strings shortened.</summary>
    internal static SpanWire? Build(SdkSpan span, SpanDraft draft)
    {
        var attributes = new Dictionary<string, JsonNode?>(draft.Attributes, StringComparer.Ordinal);
        if (span.InteractionId is not null)
        {
            attributes["rudderstack.interaction_id"] = span.InteractionId;
            attributes["gen_ai.conversation.id"] = span.ConversationId;
        }
        if (span.UserId is not null) attributes["user.id"] = span.UserId;
        var anonymousId = span.AnonymousId ?? (span.UserId is null ? RudderStackAI.SystemAnonymousId : null);
        if (anonymousId is not null) attributes["rudderstack.anonymous_id"] = anonymousId;

        var client = Text(attributes, "gen_ai.operation.name") == "chat";
        var toolSpan = draft.ToolSpan ?? SpanContentKeys.IsToolSpan(attributes);
        const string scope = RudderStackAI.LibraryName;
        var kept = SpanContentKeys.Capture(attributes, span.Kinds, draft.ContentMasked, toolSpan, scope);
        var message = span.Kinds.Messages && !string.IsNullOrEmpty(draft.ErrorMessage) ? SpanContentKeys.Mask(draft.ErrorMessage) : null;

        var startNanos = UnixNanos(span.StartedAt);
        var endedAt = draft.EndedAt > span.StartedAt ? draft.EndedAt : span.StartedAt;
        var endNanos = UnixNanos(endedAt);
        var otlpSpan = new Dictionary<string, object?>
        {
            ["traceId"] = span.TraceId,
            ["spanId"] = span.SpanId,
        };
        if (span.ParentSpanId is not null) otlpSpan["parentSpanId"] = span.ParentSpanId;
        otlpSpan["name"] = draft.Name;
        otlpSpan["kind"] = client ? 3L : 1L;
        otlpSpan["startTimeUnixNano"] = startNanos.ToString(CultureInfo.InvariantCulture);
        otlpSpan["endTimeUnixNano"] = endNanos.ToString(CultureInfo.InvariantCulture);
        otlpSpan["attributes"] = KeyValues(kept);
        List<object?> events = draft.Failed ? [ExceptionEvent(span, draft, endNanos, toolSpan, scope)] : [];
        otlpSpan["events"] = events;
        otlpSpan["links"] = new List<object?>();
        otlpSpan["status"] = message is null
            ? new Dictionary<string, object?> { ["code"] = draft.Failed ? 2L : 1L }
            : new Dictionary<string, object?> { ["code"] = draft.Failed ? 2L : 1L, ["message"] = message };
        var otlp = new Dictionary<string, object?>
        {
            ["resourceSpans"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["resource"] = new Dictionary<string, object?> { ["attributes"] = new List<object?>() },
                    ["scopeSpans"] = new List<object?>
                    {
                        new Dictionary<string, object?>
                        {
                            ["scope"] = new Dictionary<string, object?> { ["name"] = scope, ["version"] = RudderStackAI.Version },
                            ["spans"] = new List<object?> { otlpSpan },
                        },
                    },
                },
            },
        };

        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema_version"] = SchemaVersion,
            ["trace_id"] = span.TraceId,
            ["span_id"] = span.SpanId,
            ["parent_span_id"] = span.ParentSpanId,
            ["span_name"] = draft.Name,
            ["span_kind"] = client ? "client" : "internal",
            ["start_time"] = Iso(span.StartedAt),
            ["end_time"] = Iso(endedAt),
            ["duration_ms"] = (endNanos - startNanos) / 1000 / 1000.0,
            ["status_code"] = draft.Failed ? "error" : "ok",
        };
        if (message is not null) properties["status_message"] = message;
        if (Text(attributes, "session.id") is { } sessionId) properties["session_id"] = sessionId;
        if (Text(attributes, "rudderstack.interaction_id") is { } interactionId) properties["interaction_id"] = interactionId;
        if (Text(attributes, "gen_ai.conversation.id") is { } conversationId) properties["conversation_id"] = conversationId;
        if (GenAi(attributes) is { Count: > 0 } genAi) properties["gen_ai"] = genAi;
        properties["truncated"] = false;
        properties["otlp"] = otlp;

        var wire = new SpanWire(span.UserId, anonymousId, endedAt, properties, WrapperContext(span));
        var envelope = Envelope(span, wire);
        var (truncated, fits) = TruncateToFit(otlp, () => JsonBytes.Of(envelope), MaxBytes);
        properties["truncated"] = truncated;
        if (fits) return wire;
        DebugLog.Write($"span {span.SpanId} exceeds {MaxBytes} bytes after truncation; dropped");
        return null;
    }

    /// <summary>The message as Node's <c>JSON.stringify</c> would size it: the track call plus the deterministic <c>messageId</c>.</summary>
    private static Dictionary<string, object?> Envelope(SdkSpan span, SpanWire wire)
    {
        var message = new Dictionary<string, object?>(StringComparer.Ordinal) { ["event"] = EventName };
        if (wire.UserId is not null) message["userId"] = wire.UserId;
        if (wire.AnonymousId is not null) message["anonymousId"] = wire.AnonymousId;
        message["messageId"] = span.TraceId + "-" + span.SpanId;
        message["timestamp"] = Iso(wire.Timestamp);
        message["properties"] = wire.Properties;
        message["context"] = wire.Context;
        return message;
    }

    // The app's context with our wrapperLibrary (integration tracing); an outer one in the app's context nests inside it.
    private static RudderContext WrapperContext(SdkSpan span)
    {
        Dictionary<string, object?>? app = null;
        if (span.Context is not null && JsonTree.TrySnapshot(span.Context, out var snapshot)) app = snapshot as Dictionary<string, object?>;
        return WrapperLibrary.MessageContext(app, Integration, app?.GetValueOrDefault(WrapperLibrary.Key));
    }

    /// <summary><c>context.wrapperLibrary.integration</c> of span events.</summary>
    internal const string Integration = "tracing";

    private static Dictionary<string, object?> ExceptionEvent(
        SdkSpan span, SpanDraft draft, long endNanos, bool toolSpan, string scope)
    {
        var raw = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["exception.type"] = draft.ErrorType };
        if (!string.IsNullOrEmpty(draft.ErrorMessage)) raw["exception.message"] = draft.ErrorMessage;
        return new Dictionary<string, object?>
        {
            ["timeUnixNano"] = endNanos.ToString(CultureInfo.InvariantCulture),
            ["name"] = "exception",
            ["attributes"] = KeyValues(SpanContentKeys.Capture(raw, span.Kinds, masked: false, toolSpan, scope)),
        };
    }

    // properties.gen_ai: the GenAI semantic-convention attributes, from the span's own (unfiltered) attributes.
    private static Dictionary<string, object?> GenAi(Dictionary<string, JsonNode?> a)
    {
        var summary = new Dictionary<string, object?>(StringComparer.Ordinal);
        void Set(string key, object? value)
        {
            if (value is not null) summary[key] = value;
        }
        Set("provider_name", Text(a, "gen_ai.provider.name") ?? Text(a, "gen_ai.system"));
        Set("operation_name", Text(a, "gen_ai.operation.name"));
        Set("request_model", Text(a, "gen_ai.request.model"));
        Set("response_model", Text(a, "gen_ai.response.model"));
        Set("input_tokens", Count(a, "gen_ai.usage.input_tokens") ?? Count(a, "gen_ai.usage.prompt_tokens"));
        Set("output_tokens", Count(a, "gen_ai.usage.output_tokens") ?? Count(a, "gen_ai.usage.completion_tokens"));
        if (a.TryGetValue("gen_ai.response.finish_reasons", out var reasons)) Set("finish_reasons", Strings(reasons));
        else if (Text(a, "gen_ai.response.finish_reason") is { } one) Set("finish_reasons", new List<object?> { one[(one.LastIndexOf('.') + 1)..].ToLowerInvariant() });
        Set("conversation_id", Text(a, "gen_ai.conversation.id"));
        return summary;
    }

    private static List<object?>? Strings(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var one)) return one.Length == 0 ? null : [one];
        if (node is not JsonArray array) return null;
        var strings = array.OfType<JsonValue>().Select(i => i.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList<object?>();
        return strings.Count == 0 ? null : strings;
    }

    // A non-empty string; a finite number reads as its text.
    private static string? Text(Dictionary<string, JsonNode?> a, string key)
    {
        if (!a.TryGetValue(key, out var node) || node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s.Length == 0 ? null : s;
        return v.GetValueKind() == System.Text.Json.JsonValueKind.Number && v.ToJsonString() is { } raw ? raw : null;
    }

    private static long? Count(Dictionary<string, JsonNode?> a, string key) =>
        a.TryGetValue(key, out var node) && node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
            && long.TryParse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= 0
            ? n
            : null;

    private static List<object?> KeyValues(Dictionary<string, JsonNode?> attributes) =>
        [.. attributes.Select(p => (object?)new Dictionary<string, object?> { ["key"] = p.Key, ["value"] = AnyValue(p.Value) })];

    // OTLP/JSON AnyValue: integers as int64 text, other numbers as doubles (non-finite ones as text).
    private static Dictionary<string, object?> AnyValue(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case System.Text.Json.JsonValueKind.String:
                        return new() { ["stringValue"] = v.GetValue<string>() };
                    case System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False:
                        return new() { ["boolValue"] = v.GetValue<bool>() };
                    case System.Text.Json.JsonValueKind.Number:
                        var raw = v.ToJsonString();
                        if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return new() { ["intValue"] = n.ToString(CultureInfo.InvariantCulture) };
                        var d = double.Parse(raw, CultureInfo.InvariantCulture);
                        if (double.IsInteger(d) && d >= -9.2233720368547758E+18 && d < 9.2233720368547758E+18) return new() { ["intValue"] = ((long)d).ToString(CultureInfo.InvariantCulture) };
                        return new() { ["doubleValue"] = double.IsNaN(d) ? "NaN" : double.IsInfinity(d) ? (d > 0 ? "Infinity" : "-Infinity") : d };
                    default:
                        return [];
                }
            case JsonArray a:
                return new() { ["arrayValue"] = new Dictionary<string, object?> { ["values"] = a.Select(i => (object?)AnyValue(i)).ToList() } };
            case JsonObject o:
                return new() { ["kvlistValue"] = new Dictionary<string, object?> { ["values"] = KeyValues(o.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)) } };
            default:
                return [];
        }
    }

    private static long UnixNanos(DateTimeOffset time) => (time.UtcTicks - DateTime.UnixEpoch.Ticks) * 100;

    private static string Iso(DateTimeOffset time) => DateTimeOffset.FromUnixTimeMilliseconds(time.ToUnixTimeMilliseconds()).ToString(IsoMilliseconds, CultureInfo.InvariantCulture);

    /// <summary>
    /// Shortens the longest attribute strings of <paramref name="otlp"/> (in place) until <paramref name="measure"/> fits
    /// <paramref name="max"/> bytes, none below 256 bytes plus the suffix. Reports whether anything was shortened and whether it fits.
    /// </summary>
    internal static (bool Truncated, bool Fits) TruncateToFit(Dictionary<string, object?> otlp, Func<int> measure, int max)
    {
        var truncated = false;
        var size = measure();
        var holders = new List<Dictionary<string, object?>>();
        CollectStrings(otlp, holders);
        var suffixBytes = Encoding.UTF8.GetByteCount(Truncation);
        // Longest first, earliest in traversal order on a tie; strings at the floor can never be cut, so they never enter.
        var queue = new PriorityQueue<(Dictionary<string, object?> Holder, int Bytes), (int NegBytes, int Index)>();
        for (var h = 0; h < holders.Count; h++)
        {
            var bytes = Encoding.UTF8.GetByteCount((string)holders[h]["stringValue"]!);
            if (bytes > MinValueBytes) queue.Enqueue((holders[h], bytes), (-bytes, h));
        }
        var order = new Dictionary<Dictionary<string, object?>, int>(ReferenceEqualityComparer.Instance);
        for (var h = 0; h < holders.Count; h++) order[holders[h]] = h;
        for (var i = 0; i < 1000 && size > max && queue.Count > 0; i++)
        {
            var (longest, longestBytes) = queue.Dequeue();
            var target = Math.Max(MinValueBytes, longestBytes - (size - max) - suffixBytes);
            var shortened = CutUtf8((string)longest["stringValue"]!, target) + Truncation;
            var shortenedBytes = Encoding.UTF8.GetByteCount(shortened);
            if (shortenedBytes >= longestBytes) continue; // At the floor already: dropped so the loop makes progress.
            longest["stringValue"] = shortened;
            truncated = true;
            size = measure();
            if (shortenedBytes > MinValueBytes) queue.Enqueue((longest, shortenedBytes), (-shortenedBytes, order[longest]));
        }
        return (truncated, size <= max);
    }

    // Every string value, in traversal order: the OTLP tree is plain dictionaries and lists.
    private static void CollectStrings(object? node, List<Dictionary<string, object?>> into)
    {
        switch (node)
        {
            case Dictionary<string, object?> o:
                if (o.TryGetValue("stringValue", out var s) && s is string) into.Add(o);
                else foreach (var value in o.Values) CollectStrings(value, into);
                break;
            case List<object?> list:
                foreach (var item in list) CollectStrings(item, into);
                break;
        }
    }

    // At most maxBytes UTF-8 bytes, not splitting a character.
    private static string CutUtf8(string value, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes) return value;
        var end = maxBytes;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }
}
