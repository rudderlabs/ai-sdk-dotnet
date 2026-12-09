using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI.TestKit;

/// <summary>Normalises emitted track calls for comparison with a fixture's <c>expected</c> (FIXTURE-FORMAT.md, "`expected` and normalisation").</summary>
public static partial class EventNormalizer
{
    private static readonly string[] Measured =
        ["latency_ms", "time_to_first_token_ms", "tool_duration_ms", "classifier_duration_ms", "total_paused_ms"];
    private static readonly string[] SpanSummary =
        ["interaction_id", "conversation_id", "trace_id", "span_id", "parent_span_id", "span_name", "span_kind",
         "status_code", "status_message", "duration_ms", "gen_ai", "session_id", "span_source"];

    /// <summary>
    /// Keeps <c>event</c>, <c>userId</c>, <c>anonymousId</c>, <c>properties</c> and <c>context</c> (without
    /// <c>library</c> and <c>wrapperLibrary.name</c>/<c>version</c>); SDK-minted UUIDs become <c>$intN</c>/<c>$convN</c>
    /// in order of first appearance; measured durations become <c>"&lt;number&gt;"</c>; <c>call_index</c> is dropped
    /// unless <paramref name="perCallContent"/>; <paramref name="exactCallTiming"/> keeps LLM call latency and TTFT;
    /// a non-empty <c>output_tool_calls</c> <c>id</c> becomes <c>"&lt;id&gt;"</c> unless <paramref name="exactToolCallIds"/>.
    /// Spans retain only their summary, with trace/span IDs symbolized in span emission order and shared with calls.
    /// </summary>
    public static IReadOnlyList<JsonObject> Normalize(
        IEnumerable<RecordedTrack> events, bool perCallContent = false, bool exactCallTiming = false, bool exactToolCallIds = false)
    {
        ArgumentNullException.ThrowIfNull(events);
        var recorded = events.ToList();
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["int"] = 0, ["conv"] = 0, ["trace"] = 0, ["span"] = 0 };

        string Symbol(string id, string kind)
        {
            if (!symbols.TryGetValue(kind + ":" + id, out var symbol))
            {
                symbol = $"${kind}{++counts[kind]}";
                symbols[kind + ":" + id] = symbol;
            }
            return symbol;
        }

        // Calls can precede their span; parents can be emitted after children.
        foreach (var span in recorded.Where(e => e.Event == "ai_otel_span"))
        {
            foreach (var (key, kind) in new[] { ("trace_id", "trace"), ("span_id", "span") })
            {
                if (span.Properties[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                {
                    Symbol(value.GetValue<string>(), kind);
                }
            }
        }

        void Symbolize(JsonObject properties, string key, string kind)
        {
            if (properties[key] is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return;
            var id = value.GetValue<string>();
            if (kind is "int" or "conv" && !UuidV4().IsMatch(id)) return;
            // A one-shot interaction's conversation_id is its interaction_id.
            if (kind == "conv" && symbols.TryGetValue("int:" + id, out var asInteraction))
            {
                properties[key] = asInteraction;
                return;
            }
            properties[key] = Symbol(id, kind);
        }

        var normalized = new List<JsonObject>();
        foreach (var e in recorded)
        {
            var properties = Copy(e.Properties);
            Symbolize(properties, "interaction_id", "int");
            Symbolize(properties, "parent_interaction_id", "int");
            Symbolize(properties, "conversation_id", "conv");
            if (e.Event == "ai_otel_span")
            {
                Symbolize(properties, "trace_id", "trace");
                Symbolize(properties, "span_id", "span");
                Symbolize(properties, "parent_span_id", "span");
                if (properties["otlp"]?["resourceSpans"]?[0]?["scopeSpans"]?[0]?["spans"]?[0]?["attributes"] is JsonArray attributes)
                {
                    var source = attributes.OfType<JsonObject>().FirstOrDefault(a =>
                        a["key"]?.GetValue<string>() == "rudderstack.span_source");
                    if (source?["value"]?["stringValue"] is { } value) properties["span_source"] = value.DeepClone();
                }
                foreach (var key in properties.Select(p => p.Key).Except(SpanSummary).ToList()) properties.Remove(key);
                Measure(properties, "duration_ms");
                var span = new JsonObject { ["event"] = e.Event, ["properties"] = properties };
                if (!string.IsNullOrEmpty(e.UserId)) span["userId"] = e.UserId;
                if (!string.IsNullOrEmpty(e.AnonymousId)) span["anonymousId"] = e.AnonymousId;
                normalized.Add(span);
                continue;
            }
            foreach (var (key, kind) in new[] { ("trace_id", "trace"), ("span_id", "span") })
            {
                if (properties[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
                    && symbols.TryGetValue(kind + ":" + value.GetValue<string>(), out var symbol))
                {
                    properties[key] = symbol;
                }
            }
            var llmCall = e.Event == "ai_llm_response_received";
            if (llmCall && !perCallContent) properties.Remove("call_index");
            // Mock providers mint random tool-call IDs.
            if (llmCall && !exactToolCallIds && properties["output_tool_calls"] is JsonArray toolCalls)
            {
                foreach (var call in toolCalls.OfType<JsonObject>())
                {
                    if (call["id"] is JsonValue id && id.TryGetValue<string>(out var text) && text.Length > 0) call["id"] = "<id>";
                }
            }
            foreach (var key in Measured)
            {
                if (!(exactCallTiming && llmCall && key is "latency_ms" or "time_to_first_token_ms")) Measure(properties, key);
            }
            if (properties["tool_breakdown"] is JsonArray breakdown)
            {
                foreach (var entry in breakdown.OfType<JsonObject>())
                {
                    Measure(entry, "duration_ms");
                    Measure(entry, "max_duration_ms");
                }
            }

            var context = Copy(e.Context);
            context.Remove("library");
            if (context["wrapperLibrary"] is JsonObject wrapper)
            {
                wrapper.Remove("name");
                wrapper.Remove("version");
            }

            var message = new JsonObject { ["event"] = e.Event };
            if (!string.IsNullOrEmpty(e.UserId)) message["userId"] = e.UserId;
            if (!string.IsNullOrEmpty(e.AnonymousId)) message["anonymousId"] = e.AnonymousId;
            message["properties"] = properties;
            message["context"] = context;
            normalized.Add(message);
        }
        return normalized;
    }

    // A JSON round trip, so every value reads back the same whatever CLR type built it.
    private static JsonObject Copy(JsonObject o) => JsonNode.Parse(o.ToJsonString())!.AsObject();

    private static void Measure(JsonObject o, string key)
    {
        if (o[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.GetValue<double>() >= 0)
        {
            o[key] = "<number>";
        }
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex UuidV4();
}
