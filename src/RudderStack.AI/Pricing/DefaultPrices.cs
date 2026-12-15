using System.Text.Json;

namespace RudderStack.AI;

internal static class DefaultPrices
{
    internal static Dictionary<string, Dictionary<string, PriceEntry>> Load()
    {
        using var stream = typeof(DefaultPrices).Assembly.GetManifestResourceStream("model-prices-v1.json")!;
        using var document = JsonDocument.Parse(stream);
        return Index(document.RootElement.GetProperty("prices"));
    }

    internal static Dictionary<string, Dictionary<string, PriceEntry>> Index(JsonElement entries)
    {
        var services = new Dictionary<string, Dictionary<string, PriceEntry>>(StringComparer.Ordinal);
        if (entries.ValueKind != JsonValueKind.Array) return services;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            try
            {
                var provider = entry.GetProperty("provider").GetString();
                var model = entry.GetProperty("model").GetString();
                if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(model)) continue;
                var rates = Rates(entry);
                LongContextPrice? context = null;
                if (entry.TryGetProperty("long_context", out var longContext))
                {
                    var longRates = Rates(longContext);
                    var threshold = longContext.GetProperty("threshold_tokens").GetDecimal();
                    context = new((long)Math.Clamp(Math.Floor(threshold), -1, long.MaxValue), longRates.Input, longRates.Output,
                        longRates.CachedInput, longRates.CacheWrite, longRates.CacheWrite1h);
                }
                var price = new ModelPrice(rates.Input, rates.Output, rates.CachedInput, rates.CacheWrite, rates.CacheWrite1h,
                    context, Map(entry, "tier_multipliers"), Map(entry, "server_tool_per_call"))
                { Provider = provider };
                var validated = PriceRegistry.Entry(model, price, nameof(entries), "Default price");
                var service = PriceRegistry.Service(provider.ToLowerInvariant());
                if (!services.TryGetValue(service, out var bucket)) services[service] = bucket = new(StringComparer.Ordinal);
                bucket[validated.Key] = validated.Value;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                continue;
            }
        }
        return services;
    }

    private static TokenRates Rates(JsonElement entry) => new(
        entry.GetProperty("input_per_mtok").GetDecimal(), entry.GetProperty("output_per_mtok").GetDecimal(),
        OptionalRate(entry, "cached_input_per_mtok"), OptionalRate(entry, "cache_write_per_mtok"),
        OptionalRate(entry, "cache_write_1h_per_mtok"));

    private static decimal? OptionalRate(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) ? value.GetDecimal() : null;

    private static Dictionary<string, decimal>? Map(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var map) && map.ValueKind != JsonValueKind.Null
            ? map.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetDecimal(), StringComparer.Ordinal)
            : null;
}
