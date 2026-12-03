using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI.TestKit;

/// <summary>Normalises emitted track calls for comparison with a fixture's <c>expected</c> (FIXTURE-FORMAT.md, "`expected` and normalisation").</summary>
public static partial class EventNormalizer
{
    private static readonly string[] Measured =
        ["latency_ms", "time_to_first_token_ms", "tool_duration_ms", "classifier_duration_ms", "total_paused_ms"];

    /// <summary>
    /// Keeps <c>event</c>, <c>userId</c>, <c>anonymousId</c>, <c>properties</c> and <c>context</c> (without
    /// <c>library</c> and <c>wrapperLibrary.name</c>/<c>version</c>); SDK-minted UUIDs become <c>$intN</c>/<c>$convN</c>
    /// in order of first appearance; measured durations become <c>"&lt;number&gt;"</c>; <c>call_index</c> is dropped
    /// unless <paramref name="perCallContent"/>; <paramref name="exactCallTiming"/> keeps LLM call latency and TTFT.
    /// </summary>
    public static IReadOnlyList<JsonObject> Normalize(
        IEnumerable<RecordedTrack> events, bool perCallContent = false, bool exactCallTiming = false)
    {
        ArgumentNullException.ThrowIfNull(events);
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["int"] = 0, ["conv"] = 0 };

        void Symbolize(JsonObject properties, string key, string kind)
        {
            if (properties[key] is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return;
            var id = value.GetValue<string>();
            if (!UuidV4().IsMatch(id)) return;
            // A one-shot interaction's conversation_id is its interaction_id.
            if (kind == "conv" && symbols.TryGetValue("int:" + id, out var asInteraction))
            {
                properties[key] = asInteraction;
                return;
            }
            if (!symbols.TryGetValue(kind + ":" + id, out var symbol))
            {
                symbol = $"${kind}{++counts[kind]}";
                symbols[kind + ":" + id] = symbol;
            }
            properties[key] = symbol;
        }

        var normalized = new List<JsonObject>();
        foreach (var e in events)
        {
            var properties = Copy(e.Properties);
            Symbolize(properties, "interaction_id", "int");
            Symbolize(properties, "parent_interaction_id", "int");
            Symbolize(properties, "conversation_id", "conv");
            var llmCall = e.Event == "ai_llm_response_received";
            if (llmCall && !perCallContent) properties.Remove("call_index");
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
