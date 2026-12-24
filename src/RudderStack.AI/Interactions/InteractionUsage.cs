namespace RudderStack.AI;

/// <summary>A detached snapshot of model usage and cost for one interaction segment.</summary>
public sealed record InteractionUsage
{
    /// <summary>The number of recorded model calls.</summary>
    public long CallCount { get; init; }

    /// <summary>Input tokens, including cache reads and writes.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output tokens, including reasoning.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Reported reasoning tokens, or null if none were reported.</summary>
    public long? ReasoningTokens { get; init; }

    /// <summary>Input plus output tokens.</summary>
    public long TotalTokens { get; init; }

    /// <summary>Input tokens read from the cache.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Input tokens written to the cache.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>Total USD cost, or null when unknown (including when any successful call has no price).</summary>
    public double? CostUsd { get; init; }

    /// <summary>The least certain cost source, as named on the event, or null when cost is unknown.</summary>
    public string? CostSource { get; init; }

    /// <summary>Total credits, or null when unknown.</summary>
    public double? Credits { get; init; }

    /// <summary>The segment's usage groups.</summary>
    public IReadOnlyList<InteractionUsageEntry> Breakdown { get; init; } = [];
}

/// <summary>Usage for a group of calls sharing an agent, purpose, provider, model, requested model and service tier.</summary>
public sealed record InteractionUsageEntry
{
    /// <summary>The agent that made the calls, if named.</summary>
    public string? AgentName { get; init; }

    /// <summary>The purpose of the calls, if set.</summary>
    public string? CallPurpose { get; init; }

    /// <summary>The provider that served the calls, or null if unknown.</summary>
    public string? Provider { get; init; }

    /// <summary>The model that served the calls, or null if unknown.</summary>
    public string? Model { get; init; }

    /// <summary>The requested model, when it differs from the served model.</summary>
    public string? RequestedModel { get; init; }

    /// <summary>The provider's service tier, if known.</summary>
    public string? ServiceTier { get; init; }

    /// <summary>The number of model calls in the group.</summary>
    public long CallCount { get; init; }

    /// <summary>The number of failed model calls in the group.</summary>
    public long ErrorCount { get; init; }

    /// <summary>Input tokens, including cache reads and writes.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output tokens, including reasoning.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Reported reasoning tokens, or null if none were reported.</summary>
    public long? ReasoningTokens { get; init; }

    /// <summary>Input plus output tokens.</summary>
    public long TotalTokens { get; init; }

    /// <summary>Input tokens read from the cache.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Input tokens written to the cache.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>Input tokens written to the cache for one hour, or null when none were recorded.</summary>
    public long? CacheWrite1hTokens { get; init; }

    /// <summary>The number of provider-run tool calls, or null when none were recorded.</summary>
    public long? ServerToolCallCount { get; init; }

    /// <summary>The USD cost of provider-run tools, or null when no fee is available.</summary>
    public double? ServerToolCostUsd { get; init; }

    /// <summary>The group's USD cost, or null when unknown.</summary>
    public double? CostUsd { get; init; }

    /// <summary>The least certain cost source, as named on the event, or null when cost is unknown.</summary>
    public string? CostSource { get; init; }

    /// <summary>The group's credits, or null when unknown.</summary>
    public double? Credits { get; init; }
}
