namespace RudderStack.AI;

/// <summary>
/// A model's price in USD per one million tokens. No prices ship with the SDK: list prices change and customers
/// negotiate their own, so cost is only reported for models you price.
/// </summary>
/// <param name="InputPerMillion">USD per million uncached input tokens.</param>
/// <param name="OutputPerMillion">USD per million output tokens.</param>
/// <param name="CacheReadPerMillion">USD per million cache-read input tokens; defaults to <paramref name="InputPerMillion"/>.</param>
/// <param name="CacheWritePerMillion">USD per million cache-write input tokens; defaults to <paramref name="InputPerMillion"/>.</param>
/// <param name="CacheWrite1hPerMillion">
/// USD per million Anthropic 1-hour cache-write input tokens; defaults to <paramref name="CacheWritePerMillion"/>.
/// </param>
/// <param name="LongContext">
/// Rates for every token of a call whose input tokens exceed its threshold (long-context pricing). The tier multiplier
/// still applies.
/// </param>
/// <param name="TierMultipliers">
/// Token-cost multiplier per service tier (<c>batch</c>, <c>flex</c>, <c>standard</c>, <c>fast</c>, <c>other</c>), for
/// example <c>{ batch: 0.5, fast: 2 }</c>. A tier without one is priced at 1. Server-tool fees are not multiplied.
/// </param>
/// <param name="ServerToolFees">
/// USD per call of a provider-hosted tool, by tool kind: <c>{ web_search: 0.01 }</c>. Added to a call's cost only when
/// every kind the call used has a fee.
/// </param>
public sealed record ModelPrice(
    decimal InputPerMillion,
    decimal OutputPerMillion,
    decimal? CacheReadPerMillion = null,
    decimal? CacheWritePerMillion = null,
    decimal? CacheWrite1hPerMillion = null,
    LongContextPrice? LongContext = null,
    IReadOnlyDictionary<string, decimal>? TierMultipliers = null,
    IReadOnlyDictionary<string, decimal>? ServerToolFees = null)
{
    /// <summary>
    /// Only price calls from this provider (for example <c>anthropic</c>) and its alias (<c>gcp.gemini</c> and
    /// <c>google</c>, <c>gcp.vertex_ai</c> and <c>google.vertex</c>), compared case-insensitively. Omitted or empty, the
    /// price matches any provider. For the same model, a provider price beats a generic one.
    /// </summary>
    public string? Provider { get; init; }
}

/// <summary>
/// Long-context rates of a <see cref="ModelPrice"/>, in USD per one million tokens, for every token of a call whose
/// input tokens exceed <paramref name="ThresholdTokens"/>. Its cache rates default to its own
/// <paramref name="InputPerMillion"/> (1-hour writes to its <paramref name="CacheWritePerMillion"/>).
/// </summary>
/// <param name="ThresholdTokens">Input tokens above which these rates apply.</param>
/// <param name="InputPerMillion">USD per million uncached input tokens.</param>
/// <param name="OutputPerMillion">USD per million output tokens.</param>
/// <param name="CacheReadPerMillion">USD per million cache-read input tokens.</param>
/// <param name="CacheWritePerMillion">USD per million cache-write input tokens.</param>
/// <param name="CacheWrite1hPerMillion">USD per million Anthropic 1-hour cache-write input tokens.</param>
public sealed record LongContextPrice(
    long ThresholdTokens,
    decimal InputPerMillion,
    decimal OutputPerMillion,
    decimal? CacheReadPerMillion = null,
    decimal? CacheWritePerMillion = null,
    decimal? CacheWrite1hPerMillion = null);
