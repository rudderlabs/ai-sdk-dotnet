namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>
    /// Adds or replaces the price of a model. No prices ship with the SDK, so cost is only reported for models you price.
    /// <paramref name="model"/> prices calls to exactly that model or to it with a version suffix: <c>gpt-4o</c> also
    /// prices <c>gpt-4o-2024-08-06</c> and a router's <c>openai/gpt-4o</c>, never <c>gpt-4o-mini</c> (register that too).
    /// </summary>
    /// <example>
    /// <code>
    /// RudderStackAI.RegisterPrice("claude-sonnet-4-5", new ModelPrice(3, 15, CacheReadPerMillion: 0.3m, CacheWritePerMillion: 3.75m), "anthropic");
    /// </code>
    /// </example>
    /// <param name="model">The model name; compared case-insensitively.</param>
    /// <param name="price">The price in USD per million tokens.</param>
    /// <param name="provider">
    /// Only price calls from this provider (and its alias: <c>gcp.gemini</c> and <c>google</c>, <c>gcp.vertex_ai</c> and
    /// <c>google.vertex</c>); <see langword="null"/> prices any provider. A provider price beats a generic one.
    /// </param>
    /// <exception cref="ArgumentException">The model name is empty or a rate is negative; nothing was registered.</exception>
    public static void RegisterPrice(string model, ModelPrice price, string? provider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(model);
        ArgumentNullException.ThrowIfNull(price);
        PriceRegistry.Publish([PriceRegistry.Entry(model, price, provider, nameof(price), nameof(price))]);
    }

    /// <summary>Registers several prices, by model name, at once, keeping the ones already registered.</summary>
    /// <param name="prices">Prices by model name, for any provider.</param>
    /// <exception cref="ArgumentException">A price is invalid; none of them was registered.</exception>
    public static void RegisterPrices(IReadOnlyDictionary<string, ModelPrice> prices)
    {
        ArgumentNullException.ThrowIfNull(prices);
        PriceRegistry.Publish(PriceRegistry.Entries(prices, nameof(prices)));
    }

    /// <summary>Removes every registered price, including those set with <see cref="AIOptions.Prices"/>.</summary>
    public static void ClearPrices() => PriceRegistry.Clear();

    /// <summary>
    /// Estimates the cost of a call in USD from the registered prices, as a recorded call is priced: long-context rates,
    /// the service tier's multiplier and server-tool fees apply; rounded to 8 decimal places.
    /// </summary>
    /// <param name="input">The call's usage.</param>
    /// <returns>The cost, or <see langword="null"/> for an unpriced model, so totals are never silently understated.</returns>
    public static double? EstimateCost(CostInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return CostCalculator.Estimate(input);
    }
}
