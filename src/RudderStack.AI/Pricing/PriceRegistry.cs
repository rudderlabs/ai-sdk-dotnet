using System.Collections.Frozen;
using System.Text.Json;

namespace RudderStack.AI;

/// <summary>Token rates in USD per one million tokens; <see langword="null"/> cache rates fall back as documented on <see cref="ModelPrice"/>.</summary>
internal sealed record TokenRates(decimal Input, decimal Output, decimal? CachedInput, decimal? CacheWrite, decimal? CacheWrite1h);

/// <summary>A validated price, copied from the app's <see cref="ModelPrice"/> so later changes to its tables have no effect.</summary>
internal sealed record PriceEntry(
    TokenRates Rates,
    FrozenDictionary<string, decimal>? Tiers,
    TokenRates? LongContext,
    long LongContextThreshold,
    FrozenDictionary<string, decimal>? ServerTools);

/// <summary>
/// Registered and default prices, keyed <c>provider|model</c> lower-cased (Node <c>pricing.ts</c>).
/// Writes replace the registered table whole, so lookups read a snapshot without locking.
/// </summary>
internal static class PriceRegistry
{
    private static readonly FrozenSet<string> ServiceTiers = FrozenSet.ToFrozenSet(["batch", "flex", "standard", "fast", "other"], StringComparer.Ordinal);

    // Labels naming the same service share prices; the Gemini API and Vertex AI are priced separately.
    private static readonly FrozenDictionary<string, string> SameService = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["gcp.gemini"] = "google",
        ["gcp.vertex_ai"] = "google.vertex",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Bedrock cross-region inference profile prefixes (`us.anthropic.claude-...`).
    private static readonly string[] BedrockProfiles = ["us.", "us-gov.", "eu.", "apac.", "jp.", "au.", "in.", "global."];

    private static readonly object WriteGate = new();
    private static Dictionary<string, PriceEntry> prices = new(StringComparer.Ordinal);
    private static readonly Lazy<Dictionary<string, Dictionary<string, PriceEntry>>> ShippedDefaults =
        new(DefaultPrices.Load);
    private static Lazy<Dictionary<string, Dictionary<string, PriceEntry>>> defaults = ShippedDefaults;

    /// <summary>
    /// Validates one price. <paramref name="param"/> is the argument or option named by the
    /// <see cref="ArgumentException"/>; <paramref name="label"/> prefixes its message. Messages never echo a value.
    /// </summary>
    internal static KeyValuePair<string, PriceEntry> Entry(string? model, ModelPrice? price, string param, string label)
    {
        if (string.IsNullOrEmpty(model)) throw new ArgumentException($"{label}: a model name is required.", param);
        if (price is null) throw new ArgumentException($"{label}: a price is required.", param);

        var rates = Rates(price.InputPerMillion, price.OutputPerMillion, price.CacheReadPerMillion, price.CacheWritePerMillion,
            price.CacheWrite1hPerMillion, param, label);
        FrozenDictionary<string, decimal>? tiers = null;
        if (price.TierMultipliers is { } multipliers)
        {
            foreach (var (tier, multiplier) in multipliers)
            {
                if (!ServiceTiers.Contains(tier))
                {
                    throw new ArgumentException($"{label}: unknown service tier in TierMultipliers ({tier}); use batch, flex, standard, fast or other.", param);
                }
                if (multiplier < 0) throw new ArgumentException($"{label}: TierMultipliers[\"{tier}\"] must be >= 0.", param);
            }
            tiers = multipliers.ToFrozenDictionary(StringComparer.Ordinal);
        }
        TokenRates? longContext = null;
        long threshold = 0;
        if (price.LongContext is { } lc)
        {
            if (lc.ThresholdTokens < 0) throw new ArgumentException($"{label}.LongContext: ThresholdTokens must be >= 0.", param);
            longContext = Rates(lc.InputPerMillion, lc.OutputPerMillion, lc.CacheReadPerMillion, lc.CacheWritePerMillion,
                lc.CacheWrite1hPerMillion, param, label + ".LongContext");
            threshold = lc.ThresholdTokens;
        }
        FrozenDictionary<string, decimal>? serverTools = null;
        if (price.ServerToolFees is { } fees)
        {
            foreach (var (kind, fee) in fees)
            {
                if (fee < 0) throw new ArgumentException($"{label}: ServerToolFees[\"{kind}\"] must be >= 0.", param);
            }
            serverTools = fees.ToFrozenDictionary(StringComparer.Ordinal);
        }
        // Node: `${provider ?? ''}|${model}`, lower-cased; no provider is a generic price.
        var key = (price.Provider ?? "").ToLowerInvariant() + "|" + model.ToLowerInvariant();
        return new(key, new PriceEntry(rates, tiers, longContext, threshold, serverTools));
    }

    /// <summary>Validates every price of a table, keyed by model name, each for its own provider; nothing is registered.</summary>
    internal static List<KeyValuePair<string, PriceEntry>> Entries(IReadOnlyDictionary<string, ModelPrice> table, string param)
    {
        var entries = new List<KeyValuePair<string, PriceEntry>>(table.Count);
        foreach (var (model, price) in table) entries.Add(Entry(model, price, param, $"{param}[\"{model}\"]"));
        return entries;
    }

    /// <summary>Adds or replaces validated prices, all at once.</summary>
    internal static void Publish(IEnumerable<KeyValuePair<string, PriceEntry>> entries)
    {
        lock (WriteGate)
        {
            var next = new Dictionary<string, PriceEntry>(Volatile.Read(ref prices), StringComparer.Ordinal);
            foreach (var (key, entry) in entries) next[key] = entry;
            Volatile.Write(ref prices, next);
        }
    }

    internal static void Clear()
    {
        lock (WriteGate) Volatile.Write(ref prices, new Dictionary<string, PriceEntry>(StringComparer.Ordinal));
    }

    internal static void ResetForTests()
    {
        Clear();
        SetDefaultPrices(default(JsonElement));
    }

    internal static void SetDefaultPrices(JsonElement? entries = null)
    {
        if (entries is not { } json)
        {
            Volatile.Write(ref defaults, ShippedDefaults);
            return;
        }
        var copy = json.ValueKind == JsonValueKind.Undefined ? json : json.Clone();
        Volatile.Write(ref defaults, new(() => DefaultPrices.Index(copy)));
    }

    /// <summary>
    /// The price of a call, from registered prices first, then defaults. A name matches exactly or with a version suffix.
    /// The longest name wins, then a price for the call's provider, then its alias, then a generic one, then the more literal model
    /// form, whatever the registration order. For <c>aws.bedrock</c> the model also matches without its inference-profile
    /// prefix and then without its vendor prefix; for <c>azure.ai.openai</c> a mapped deployment is priced as its base
    /// model; a router's vendor-prefixed name (<c>openai/gpt-4o</c>) also matches the bare name's price.
    /// </summary>
    internal static (PriceEntry Price, CostSource Source)? Lookup(string? provider, string? model, bool registeredOnly = false)
    {
        if (string.IsNullOrEmpty(model)) return null;
        var p = (provider ?? "").ToLowerInvariant();
        var m = model.ToLowerInvariant();
        if (p == "azure.ai.openai" && RudderStackAI.Options.AzureDeploymentModels is { } deployments && deployments.TryGetValue(m, out var baseModel))
        {
            m = baseModel;
        }
        var candidates = new List<string>(4) { m };
        if (p == "aws.bedrock")
        {
            if (BedrockProfiles.FirstOrDefault(prefix => m.StartsWith(prefix, StringComparison.Ordinal)) is { } profile)
            {
                m = m[profile.Length..];
                candidates.Add(m);
            }
            var dot = m.IndexOf('.', StringComparison.Ordinal);
            if (dot >= 0) candidates.Add(m[(dot + 1)..]);
        }
        var slash = m.LastIndexOf('/');
        if (slash >= 0 && slash < m.Length - 1) candidates.Add(m[(slash + 1)..]);

        if (Best(Volatile.Read(ref prices), p, candidates, shipped: false) is { } registered)
            return (registered, CostSource.Registered);
        if (registeredOnly || !RudderStackAI.Options.DefaultPrices) return null;
        return Volatile.Read(ref defaults).Value.TryGetValue(Service(p), out var bucket) &&
            Best(bucket, p, candidates, shipped: true) is { } fallback ? (fallback, CostSource.Default) : null;
    }

    private static PriceEntry? Best(Dictionary<string, PriceEntry> table, string provider, List<string> candidates, bool shipped)
    {
        PriceEntry? best = null;
        int bestLength = -1, bestRank = -1, bestIndex = int.MaxValue;
        var tagged = shipped ? candidates.Select(HasLetterTag).ToArray() : null;
        foreach (var (key, entry) in table)
        {
            var sep = key.IndexOf('|', StringComparison.Ordinal);
            var kp = key[..sep];
            var km = key[(sep + 1)..];
            var rank = kp == provider ? 2 : kp.Length == 0 ? 0 : shipped || Service(kp) == Service(provider) ? 1 : -1;
            if (rank < 0) continue;
            for (var index = 0; index < candidates.Count; index++)
            {
                if (tagged?[index] == true ? candidates[index] != km : !ProviderNormalization.IsVersionOf(candidates[index], km)) continue;
                if (km.Length > bestLength ||
                    (km.Length == bestLength && (rank != bestRank ? rank > bestRank : index < bestIndex)))
                {
                    (best, bestLength, bestRank, bestIndex) = (entry, km.Length, rank, index);
                }
            }
        }
        return best;
    }

    internal static string Service(string provider) => SameService.GetValueOrDefault(provider, provider);

    private static bool HasLetterTag(string model)
    {
        for (var index = 1; index < model.Length; index++)
            if (model[index - 1] == ':' && model[index] is >= 'a' and <= 'z') return true;
        return false;
    }

    private static TokenRates Rates(decimal input, decimal output, decimal? cachedInput, decimal? cacheWrite, decimal? cacheWrite1h, string param, string label)
    {
        if (input < 0 || output < 0)
        {
            throw new ArgumentException($"{label}: InputPerMillion and OutputPerMillion must be >= 0.", param);
        }
        if (cachedInput < 0) throw new ArgumentException($"{label}: CacheReadPerMillion must be >= 0.", param);
        if (cacheWrite < 0) throw new ArgumentException($"{label}: CacheWritePerMillion must be >= 0.", param);
        if (cacheWrite1h < 0) throw new ArgumentException($"{label}: CacheWrite1hPerMillion must be >= 0.", param);
        return new TokenRates(input, output, cachedInput, cacheWrite, cacheWrite1h);
    }
}
