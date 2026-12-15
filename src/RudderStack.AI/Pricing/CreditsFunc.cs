namespace RudderStack.AI;

/// <summary>
/// Prices one successful model call in your own credits; <see langword="null"/> when the call has no credit price. Keep it
/// free of side effects and idempotent: concurrent or re-entrant enrichment can run it again, with at most three attempts
/// per call. If the basis still changes, credits are omitted and <see cref="ErrorKind.CreditsUnstable"/> is reported.
/// </summary>
/// <param name="input">The call to price.</param>
/// <returns>Credits, 0 or more, or <see langword="null"/>.</returns>
public delegate decimal? CreditsFunc(CreditsInput input);

/// <summary>The successful call <see cref="CreditsFunc"/> prices.</summary>
public sealed record CreditsInput
{
    /// <summary>The call's provider.</summary>
    public string? Provider { get; init; }

    /// <summary>The model the call used, as deployed (before canonicalisation).</summary>
    public string? Model { get; init; }

    /// <summary>Input tokens, including cache-read and cache-write tokens.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output tokens.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Reasoning tokens, a part of <see cref="OutputTokens"/>; <see langword="null"/> when the provider reports none.</summary>
    public long? ReasoningTokens { get; init; }

    /// <summary>Cache-read input tokens.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Cache-write input tokens.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>The normalised service tier.</summary>
    public string? ServiceTier { get; init; }

    /// <summary>The call's USD cost, when known.</summary>
    public double? CostUsd { get; init; }

    /// <summary>The source of <see cref="CostUsd"/>: <c>reported</c>, <c>registered</c> or <c>default</c>.</summary>
    public string? CostSource { get; init; }

    /// <summary>Calls this record stands for.</summary>
    public int CallCount { get; init; } = 1;

    /// <summary>The agent that made the call.</summary>
    public string? AgentName { get; init; }

    /// <summary>What the call was for.</summary>
    public string? CallPurpose { get; init; }

    /// <summary>Whether a fallback model served the call.</summary>
    public bool? FallbackUsed { get; init; }

    /// <summary>Whether the call used the customer's own provider key.</summary>
    public bool? Byok { get; init; }
}
