using System.Text.Json.Nodes;

namespace RudderStack.AI;

public sealed partial class Interaction
{
    /// <summary>
    /// Usage and cost of the model calls finished so far: what <c>ai_response_received</c> would report now. Covers the
    /// current segment, so a pause starts it again from zero. Sends and changes nothing, and never waits for pricing.
    /// </summary>
    public InteractionUsage GetUsage()
    {
        var current = Resolve();
        lock (current.gate)
        {
            try
            {
                var records = current.calls.Calls.ConvertAll(call =>
                {
                    if (call.Span is not { } span) return call;
                    var copy = call.Clone();
                    copy.Span = span.Clone();
                    return copy;
                });
                if (!current.ended) // End already removed the redundant span calls.
                {
                    var skipped = current.FindSkippedSpanCalls(records);
                    records.RemoveAll(skipped.Contains);
                }
                records.AddRange(current.calls.Overflow.Values);
                // Merged reports past the cap wait for their credits; End counts them as they are.
                records.AddRange(current.calls.PendingTwinFolds);
                var properties = new JsonObject();
                CallAccounting.WriteUsage(properties, records);
                return ReadUsage(properties);
            }
            catch (Exception)
            {
                return new();
            }
        }
    }

    private static InteractionUsage ReadUsage(JsonObject properties) => new()
    {
        CallCount = (long?)properties["llm_call_count"] ?? 0,
        InputTokens = (long?)properties["total_input_tokens"] ?? 0,
        OutputTokens = (long?)properties["total_output_tokens"] ?? 0,
        ReasoningTokens = (long?)properties["total_reasoning_tokens"],
        TotalTokens = (long?)properties["total_tokens"] ?? 0,
        CachedInputTokens = (long?)properties["total_cached_input_tokens"] ?? 0,
        CacheWriteTokens = (long?)properties["total_cache_write_tokens"] ?? 0,
        CostUsd = (double?)properties["total_cost_usd"],
        CostSource = (string?)properties["total_cost_source"],
        Credits = (double?)properties["total_credits"],
        Breakdown = properties["usage_breakdown"] is JsonArray entries ? [.. entries.Select(ReadUsageEntry)] : [],
    };

    private static InteractionUsageEntry ReadUsageEntry(JsonNode? entry) => new()
    {
        AgentName = (string?)entry!["agent_name"],
        CallPurpose = (string?)entry["call_purpose"],
        Provider = (string?)entry["provider"],
        Model = (string?)entry["model"],
        RequestedModel = (string?)entry["requested_model"],
        ServiceTier = (string?)entry["service_tier"],
        CallCount = (long)entry["call_count"]!,
        ErrorCount = (long)entry["error_count"]!,
        InputTokens = (long)entry["input_tokens"]!,
        OutputTokens = (long)entry["output_tokens"]!,
        ReasoningTokens = (long?)entry["reasoning_tokens"],
        TotalTokens = (long)entry["total_tokens"]!,
        CachedInputTokens = (long)entry["cached_input_tokens"]!,
        CacheWriteTokens = (long)entry["cache_write_tokens"]!,
        CacheWrite1hTokens = (long?)entry["cache_write_1h_tokens"],
        ServerToolCallCount = (long?)entry["server_tool_call_count"],
        ServerToolCostUsd = (double?)entry["server_tool_cost_usd"],
        CostUsd = (double?)entry["cost_usd"],
        CostSource = (string?)entry["cost_source"],
        Credits = (double?)entry["credits"],
    };
}
