using System.Globalization;
using System.Text.Json;

namespace RudderStack.AI;

/// <summary>The cost of a call in USD and, separately, its server-tool fees (null when none or one kind had no fee).</summary>
internal readonly record struct CallCost(decimal CostUsd, decimal? ServerToolCostUsd, CostSource Source);

/// <summary>Prices calls from the registered or default prices (Node <c>pricing.ts</c> <c>priceCall</c>), in <see langword="decimal"/>.</summary>
internal static class CostCalculator
{
    private const decimal TokensPerUnit = 1_000_000m;

    /// <summary>
    /// The cost of a call, or <see langword="null"/> for an unpriced model (never a placeholder 0). Token counts are
    /// non-negative and <paramref name="serviceTier"/> normalised. Long-context rates apply above the threshold, the tier
    /// multiplier to token cost only, and server-tool fees only when every kind used has one; rounded to 8 places.
    /// </summary>
    internal static CallCost? Price(
        string? provider,
        string? model,
        long inputTokens,
        long outputTokens,
        long cachedInputTokens,
        long cacheWriteTokens,
        long cacheWrite1hTokens,
        string? serviceTier,
        IReadOnlyDictionary<string, int>? serverToolCalls,
        bool registeredOnly = false)
    {
        if (PriceRegistry.Lookup(provider, model, registeredOnly) is not { } match) return null;
        var (price, source) = match;
        try
        {
            var rates = price.LongContext is { } longContext && inputTokens > price.LongContextThreshold ? longContext : price.Rates;
            var uncached = Math.Max(inputTokens - cachedInputTokens - cacheWriteTokens, 0);
            var write1h = Math.Min(cacheWrite1hTokens, cacheWriteTokens);
            var writeRate = rates.CacheWrite ?? rates.Input;
            var tokens = ((uncached * rates.Input)
                + (cachedInputTokens * (rates.CachedInput ?? rates.Input))
                + ((cacheWriteTokens - write1h) * writeRate)
                + (write1h * (rates.CacheWrite1h ?? writeRate))
                + (outputTokens * rates.Output)) / TokensPerUnit;
            var multiplier = !string.IsNullOrEmpty(serviceTier) && price.Tiers is { } tiers && tiers.TryGetValue(serviceTier, out var m) ? m : 1m;

            decimal? fees = null;
            var used = serverToolCalls?.Where(c => c.Value > 0).ToList() ?? [];
            if (used.Count > 0 && price.ServerTools is { } serverTools && used.TrueForAll(c => serverTools.ContainsKey(c.Key)))
            {
                fees = used.Sum(c => c.Value * serverTools[c.Key]);
            }
            return new CallCost(Round8((tokens * multiplier) + (fees ?? 0)), fees is { } f ? Round8(f) : null, source);
        }
        catch (OverflowException)
        {
            // Rates near decimal.MaxValue: no cost rather than a wrong one.
            return null;
        }
    }

    /// <summary>
    /// <see cref="RudderStackAI.EstimateCost(CostInput)"/>: negative counts are 0, 1-hour writes at most the cache
    /// writes, and the service tier is normalised for the call's provider.
    /// </summary>
    internal static double? Estimate(CostInput input) => Price(input) is { } cost ? (double)cost.CostUsd : null;

    internal static CallCost? Price(CostInput input)
    {
        var cacheWrite = Math.Max(input.CacheWriteTokens, 0);
        return Price(
            input.Provider,
            input.Model,
            Math.Max(input.InputTokens, 0),
            Math.Max(input.OutputTokens, 0),
            Math.Max(input.CachedInputTokens, 0),
            cacheWrite,
            Math.Min(Math.Max(input.CacheWrite1hTokens, 0), cacheWrite),
            ProviderNormalization.NormalizeServiceTier(input.ServiceTier, input.Provider),
            input.ServerToolCalls);
    }

    /// <summary>
    /// A cost a provider or gateway reported: a number or a decimal string
    /// (<c>"0.0012"</c>, <c>"1.2e-05"</c>). Anything else (null, blank, negative, not finite) is no cost.
    /// </summary>
    internal static double? ReportedCost(object? value)
    {
        var cost = value switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            int i => i,
            long l => l,
            string s => Parse(s),
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
            JsonElement { ValueKind: JsonValueKind.String } e => Parse(e.GetString()),
            _ => double.NaN,
        };
        return double.IsFinite(cost) && cost >= 0 ? cost : null;
    }

    internal static decimal Round8(decimal value) => Math.Round(value, 8, MidpointRounding.AwayFromZero);

    private static double Parse(string? text) =>
        !string.IsNullOrWhiteSpace(text) && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : double.NaN;
}
