namespace RudderStack.AI;

/// <summary>The usage of one model call, priced by <see cref="RudderStackAI.EstimateCost(CostInput)"/>.</summary>
public sealed record CostInput
{
    /// <summary>The call's provider, for example <c>openai</c> or <c>aws.bedrock</c>.</summary>
    public string? Provider { get; init; }

    /// <summary>The model the call used; without one the call is unpriced.</summary>
    public string? Model { get; init; }

    /// <summary>Input tokens, including cache-read and cache-write tokens. Negative counts as 0.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output tokens. Negative counts as 0.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Cache-read input tokens, a part of <see cref="InputTokens"/>.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Cache-write input tokens, a part of <see cref="InputTokens"/>.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>Anthropic 1-hour cache writes, a part of <see cref="CacheWriteTokens"/>.</summary>
    public long CacheWrite1hTokens { get; init; }

    /// <summary>
    /// The service tier as the provider reports it (<c>default</c>, <c>flex</c>, <c>priority</c>, <c>batch</c>...) or
    /// normalised; applies the price's <see cref="ModelPrice.TierMultipliers"/>.
    /// </summary>
    public string? ServiceTier { get; init; }

    /// <summary>Provider-hosted tool calls by kind (<c>{ web_search: 2 }</c>), priced with <see cref="ModelPrice.ServerToolFees"/>.</summary>
    public IReadOnlyDictionary<string, int>? ServerToolCalls { get; init; }
}
