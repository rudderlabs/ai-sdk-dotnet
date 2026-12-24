using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace RudderStack.AI.TestKit;

internal static class UsageParity
{
    private static readonly JsonSerializerOptions UsageJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static IEnumerable<string> Differences(InteractionUsage usage, JsonObject response)
    {
        var breakdown = JsonSerializer.SerializeToNode(usage.Breakdown, UsageJson)!.AsArray();
        foreach (var entry in breakdown.Cast<JsonObject>())
        {
            if (entry.TryGetPropertyValue("cache_write1h_tokens", out var tokens))
            {
                entry.Remove("cache_write1h_tokens");
                entry["cache_write_1h_tokens"] = tokens;
            }
            entry.TryAdd("provider", null);
            entry.TryAdd("model", null);
        }

        (string Key, JsonNode? Snapshot, JsonNode? Default)[] fields =
        [
            ("llm_call_count", usage.CallCount, 0),
            ("total_input_tokens", usage.InputTokens, 0),
            ("total_output_tokens", usage.OutputTokens, 0),
            ("total_reasoning_tokens", usage.ReasoningTokens, null),
            ("total_tokens", usage.TotalTokens, 0),
            ("total_cached_input_tokens", usage.CachedInputTokens, 0),
            ("total_cache_write_tokens", usage.CacheWriteTokens, 0),
            ("total_cost_usd", usage.CostUsd, null),
            ("total_cost_source", usage.CostSource, null),
            ("total_credits", usage.Credits, null),
            ("usage_breakdown", breakdown, new JsonArray()),
        ];
        foreach (var (key, snapshot, missing) in fields)
        {
            var expected = response[key] ?? missing;
            if (!JsonNode.DeepEquals(expected, snapshot)) yield return $"GetUsage() {key}: expected {expected}, got {snapshot}";
        }
    }
}
