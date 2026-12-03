using System.Text.Json;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class PricingTests : IDisposable
{
    private readonly List<(Exception Error, ErrorInfo Info)> reported = [];

    public PricingTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = _ => { };
        DebugLog.Sink = _ => { };
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public void Pricing_VersionSuffixAndBedrockProfile()
    {
        RudderStackAI.RegisterPrice("claude-x", new ModelPrice(3, 15));

        Assert.Equal(3, Cost("aws.bedrock", "us.anthropic.claude-x-20250101-v1:0", 1_000_000));
        Assert.Equal(15, Cost("AWS.Bedrock", "US.ANTHROPIC.CLAUDE-X-20250101-V1:0", 0, 1_000_000));
        Assert.Equal(3, Cost("aws.bedrock", "anthropic.claude-x-20250101-v1:0", 1_000_000));
        Assert.Equal(3, Cost("anthropic", "claude-x-20250101", 1_000_000));
        Assert.Equal(3, Cost("gcp.vertex_ai", "claude-x@20250101", 1_000_000));
        // Profile and vendor prefixes are stripped for aws.bedrock only; a longer name is another model.
        Assert.Null(Cost("anthropic", "us.anthropic.claude-x-20250101-v1:0", 1_000_000));
        Assert.Null(Cost("aws.bedrock", "us.anthropic.claude-x-mini-v1:0", 1_000_000));
        Assert.Null(Cost("aws.bedrock", "xx.anthropic.us.claude-x", 1_000_000));
    }

    [Theory]
    [InlineData("")]
    [InlineData("us.")]
    [InlineData("us-gov.")]
    [InlineData("eu.")]
    [InlineData("apac.")]
    [InlineData("jp.")]
    [InlineData("au.")]
    [InlineData("in.")]
    [InlineData("global.")]
    public void Pricing_EveryBedrockProfilePrefix(string prefix)
    {
        RudderStackAI.RegisterPrice("claude-sonnet-4-5", new ModelPrice(3, 15));

        Assert.Equal(3, Cost("aws.bedrock", prefix + "anthropic.claude-sonnet-4-5-20250929-v1:0", 1_000_000));
    }

    [Fact]
    public void Pricing_LongestNameThenMoreLiteralCandidate()
    {
        RudderStackAI.RegisterPrices(new Dictionary<string, ModelPrice>
        {
            ["nova-pro"] = new(0.8m, 3.2m),
            ["claude-sonnet-4-5"] = new(3, 15),
            ["anthropic.claude-sonnet-4-5"] = new(4, 15),
            ["us.anthropic.claude-sonnet-4-5"] = new(5, 15),
        });

        Assert.Equal(0.8, Cost("aws.bedrock", "amazon.nova-pro-v1:0", 1_000_000));
        Assert.Equal(0.8, Cost("aws.bedrock", "us.amazon.nova-pro-v1:0", 1_000_000));
        Assert.Equal(5, Cost("aws.bedrock", "us.anthropic.claude-sonnet-4-5-20250929-v1:0", 1_000_000));
        Assert.Equal(4, Cost("aws.bedrock", "eu.anthropic.claude-sonnet-4-5-20250929-v1:0", 1_000_000));
        Assert.Equal(3, Cost("aws.bedrock", "claude-sonnet-4-5-20250929-v1:0", 1_000_000));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pricing_ProviderSpecificBeatsGeneric_EitherRegistrationOrder(bool genericFirst)
    {
        void Generic() => RudderStackAI.RegisterPrice("claude-haiku-4-5", new ModelPrice(1, 5));
        void Specific() => RudderStackAI.RegisterPrice("claude-haiku-4-5", new ModelPrice(2, 10) { Provider = "anthropic" });
        if (genericFirst)
        {
            Generic();
            Specific();
        }
        else
        {
            Specific();
            Generic();
        }

        Assert.Equal(2, Cost("anthropic", "claude-haiku-4-5", 1_000_000));
        Assert.Equal(2, Cost("Anthropic", "claude-haiku-4-5-20251001", 1_000_000));
        Assert.Equal(1, Cost("aws.bedrock", "claude-haiku-4-5", 1_000_000));
    }

    [Fact]
    public void Pricing_ProviderSpecificPrice_MatchesOnlyItsProvider()
    {
        // Node keys `${provider ?? ''}|${model}`, both lower-cased.
        RudderStackAI.RegisterPrice("claude-haiku-4-5", new ModelPrice(2, 10) { Provider = "Anthropic" });

        Assert.Equal(2, Cost("anthropic", "claude-haiku-4-5", 1_000_000));
        Assert.Null(Cost("aws.bedrock", "claude-haiku-4-5", 1_000_000));
        Assert.Null(Cost("openai", "claude-haiku-4-5", 1_000_000));
        Assert.Null(Cost(null, "claude-haiku-4-5", 1_000_000));

        // An empty provider is a generic price, as in Node.
        RudderStackAI.RegisterPrice("gpt-4o", new ModelPrice(1, 0) { Provider = "" });
        Assert.Equal(1, Cost("openai", "gpt-4o", 1_000_000));
        Assert.Equal(1, Cost(null, "gpt-4o", 1_000_000));
    }

    [Fact]
    public void Pricing_SameServiceLabelsShareProviderPrices()
    {
        RudderStackAI.RegisterPrice("gemini-2.5-flash", new ModelPrice(1, 0) { Provider = "google" });
        Assert.Equal(1, Cost("google", "gemini-2.5-flash-001", 1_000_000));
        Assert.Equal(1, Cost("gcp.gemini", "gemini-2.5-flash-001", 1_000_000));
        Assert.Null(Cost("google.vertex", "gemini-2.5-flash-001", 1_000_000));
        Assert.Null(Cost("gcp.vertex_ai", "gemini-2.5-flash-001", 1_000_000));
        Assert.Null(Cost("openai", "gemini-2.5-flash", 1_000_000));

        RudderStackAI.RegisterPrice("gemini-2.5-flash", new ModelPrice(3, 0) { Provider = "gcp.vertex_ai" });
        Assert.Equal(3, Cost("google.vertex", "gemini-2.5-flash", 1_000_000));

        // The call's own provider beats its alias.
        RudderStackAI.RegisterPrice("gemini-2.5-flash", new ModelPrice(5, 0) { Provider = "gcp.gemini" });
        Assert.Equal(5, Cost("gcp.gemini", "gemini-2.5-flash", 1_000_000));
        Assert.Equal(1, Cost("google", "gemini-2.5-flash", 1_000_000));
    }

    [Fact]
    public void Pricing_RouterSuffixAndVendorPrefixedNames()
    {
        RudderStackAI.RegisterPrice("gpt-4o", new ModelPrice(99, 99) { Provider = "openai" });
        RudderStackAI.RegisterPrice("openai/gpt-4o", new ModelPrice(3, 7) { Provider = "openai" });

        Assert.Equal(10, Cost("openai", "openai/gpt-4o", 1_000_000, 1_000_000));
        Assert.Equal(3, Cost("openai", "openai/gpt-4o-2024-08-06", 1_000_000));
        Assert.Null(Cost("openai", "openai/gpt-4o-mini", 1_000_000));

        RudderStackAI.ClearPrices();
        RudderStackAI.RegisterPrice("gpt-4o", new ModelPrice(1, 2));
        Assert.Equal(1, Cost("openrouter", "openai/gpt-4o", 1_000_000));
        Assert.Null(Cost("openrouter", "openai/gpt-4o-mini", 1_000_000));
    }

    [Fact]
    public void Pricing_AzureDeploymentModels()
    {
        RudderStackAI.Configure(o => o.AzureDeploymentModels = new Dictionary<string, string> { ["Support-Prod"] = "GPT-4o" });
        RudderStackAI.RegisterPrice("gpt-4o", new ModelPrice(2.5m, 10));

        Assert.Equal(2.5, Cost("azure.ai.openai", "support-prod", 1_000_000));
        Assert.Equal(2.5, Cost("azure.ai.openai", "SUPPORT-PROD", 1_000_000));
        Assert.Null(Cost("openai", "support-prod", 1_000_000));
        Assert.Null(Cost("azure.ai.openai", "unmapped", 1_000_000));
    }

    [Fact]
    public void Pricing_TierMultiplierLongContextAndServerToolFees()
    {
        RudderStackAI.RegisterPrice("m", new ModelPrice(
            2,
            10,
            LongContext: new LongContextPrice(200_000, 4, 20),
            TierMultipliers: new Dictionary<string, decimal> { ["flex"] = 0.5m, ["fast"] = 2 },
            ServerToolFees: new Dictionary<string, decimal> { ["web_search"] = 0.01m }));

        Assert.Equal(0.2, Cost("openai", "m", 100_000));
        Assert.Equal(0.1, Estimate(new CostInput { Provider = "openai", Model = "m", InputTokens = 100_000, ServiceTier = "flex" }));
        Assert.Equal(0.4, Estimate(new CostInput { Provider = "openai", Model = "m", InputTokens = 100_000, ServiceTier = "fast" }));
        // A provider tier is normalised first (OpenAI priority is fast); a tier without a multiplier is 1.
        Assert.Equal(0.4, Estimate(new CostInput { Provider = "openai", Model = "m", InputTokens = 100_000, ServiceTier = "priority" }));
        Assert.Equal(0.2, Estimate(new CostInput { Provider = "openai", Model = "m", InputTokens = 100_000, ServiceTier = "batch" }));
        // Above the threshold every token uses the long-context rates.
        Assert.Equal(1.22, Cost("openai", "m", 300_000, 1_000));
        Assert.Equal(0.03, Estimate(new CostInput { Provider = "openai", Model = "m", ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 3 } }));
        // A kind without a fee leaves the fees out; zero counts are not uses.
        Assert.Equal(0, Estimate(new CostInput
        {
            Provider = "openai",
            Model = "m",
            ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 3, ["web_fetch"] = 1 },
        }));
        Assert.Equal(0.03, Estimate(new CostInput
        {
            Provider = "openai",
            Model = "m",
            ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 3, ["web_fetch"] = 0 },
        }));
        // The multiplier applies to token cost only, not to fees.
        Assert.Equal(0.13, Estimate(new CostInput
        {
            Provider = "openai",
            Model = "m",
            InputTokens = 100_000,
            ServiceTier = "flex",
            ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 3 },
        }));
    }

    [Fact]
    public void Pricing_CacheRatesAndFallbacks()
    {
        RudderStackAI.RegisterPrice("claude-sonnet-4-5", new ModelPrice(3, 15, CacheReadPerMillion: 0.3m, CacheWritePerMillion: 3.75m));
        RudderStackAI.RegisterPrice("other-model", new ModelPrice(3, 15));
        RudderStackAI.RegisterPrice("claude-x", new ModelPrice(3, 15, CacheWritePerMillion: 3.75m, CacheWrite1hPerMillion: 6));

        // 1M input = 100k uncached + 400k cache read + 500k cache write.
        Assert.Equal(2.295, Estimate(new CostInput
        {
            Provider = "anthropic",
            Model = "claude-sonnet-4-5",
            InputTokens = 1_000_000,
            CachedInputTokens = 400_000,
            CacheWriteTokens = 500_000,
        }));
        Assert.Equal(3, Estimate(new CostInput { Model = "other-model", InputTokens = 1_000_000, CacheWriteTokens = 500_000 }));
        // 500 uncached at 3, 300 five-minute writes at 3.75, 200 one-hour writes at 6, 100 output at 15.
        Assert.Equal(0.005325, Estimate(new CostInput
        {
            Provider = "anthropic",
            Model = "claude-x",
            InputTokens = 1_000,
            OutputTokens = 100,
            CacheWriteTokens = 500,
            CacheWrite1hTokens = 200,
        }));
        // One-hour writes never exceed the cache writes; they fall back to the cache-write rate.
        Assert.Equal(0.0033, Estimate(new CostInput
        {
            Model = "claude-sonnet-4-5",
            InputTokens = 1_000,
            CacheWriteTokens = 400,
            CacheWrite1hTokens = 900,
        }));
    }

    [Fact]
    public void Pricing_RoundsToEightPlacesAndClampsNegativeTokens()
    {
        RudderStackAI.RegisterPrice("m", new ModelPrice(1.23456789123m, 0));

        Assert.Equal(0.00000123, Cost(null, "m", 1));
        Assert.Equal(0, Estimate(new CostInput { Model = "m", InputTokens = -5, OutputTokens = -1 }));
    }

    [Fact]
    public void Pricing_UnpricedIsNull()
    {
        Assert.Null(Cost("openai", "gpt-4o", 10, 5));
        RudderStackAI.RegisterPrice("acme", new ModelPrice(1, 1));
        Assert.Equal(2, Cost("x", "acme", 1_000_000, 1_000_000));
        Assert.Null(Estimate(new CostInput { Provider = "x", InputTokens = 1 }));
        Assert.Null(Estimate(new CostInput { Provider = "x", Model = "", InputTokens = 1 }));
    }

    [Fact]
    public void RegisterPrice_InvalidPrice_ThrowsAndRegistersNothing()
    {
        Assert.Throws<ArgumentException>(() => RudderStackAI.RegisterPrice("", new ModelPrice(1, 1)));
        Assert.Throws<ArgumentNullException>(() => RudderStackAI.RegisterPrice("m", null!));
        var invalid = new ModelPrice[]
        {
            new(-1, 1),
            new(1, -1),
            new(1, 1, CacheReadPerMillion: -1),
            new(1, 1, CacheWritePerMillion: -1),
            new(1, 1, CacheWrite1hPerMillion: -1),
            new(1, 1, LongContext: new LongContextPrice(-1, 1, 1)),
            new(1, 1, LongContext: new LongContextPrice(10, -1, 1)),
            new(1, 1, LongContext: new LongContextPrice(10, 1, 1, CacheWrite1hPerMillion: -1)),
            new(1, 1, TierMultipliers: new Dictionary<string, decimal> { ["turbo"] = 2 }),
            new(1, 1, TierMultipliers: new Dictionary<string, decimal> { ["flex"] = -0.5m }),
            new(1, 1, ServerToolFees: new Dictionary<string, decimal> { ["web_search"] = -1 }),
        };
        foreach (var price in invalid)
        {
            var ex = Assert.Throws<ArgumentException>(() => RudderStackAI.RegisterPrice("m", price));
            Assert.Equal("price", ex.ParamName);
        }

        var batch = Assert.Throws<ArgumentException>(() => RudderStackAI.RegisterPrices(new Dictionary<string, ModelPrice>
        {
            ["a"] = new(1, 1),
            ["b"] = new(-1, 1),
        }));
        Assert.Equal("prices", batch.ParamName);
        Assert.Null(Cost(null, "a", 1_000_000));
        Assert.Null(Cost(null, "m", 1_000_000));
    }

    [Fact]
    public void RegisterPrice_KeepsItsOwnCopyOfTheTables()
    {
        var tiers = new Dictionary<string, decimal> { ["flex"] = 0.5m };
        RudderStackAI.RegisterPrice("m", new ModelPrice(1, 0, TierMultipliers: tiers));
        tiers["flex"] = 4;

        Assert.Equal(0.5, Estimate(new CostInput { Model = "m", InputTokens = 1_000_000, ServiceTier = "flex" }));
    }

    [Fact]
    public void Configure_Prices_MergedIntoRegisteredPrices()
    {
        RudderStackAI.RegisterPrice("gpt-4.1-mini", new ModelPrice(0.4m, 1.6m));
        RudderStackAI.Configure(o => o.Prices = new Dictionary<string, ModelPrice> { ["gpt-4.1"] = new(2, 8) });

        Assert.Equal(0.4, Cost("openai", "gpt-4.1-mini-2025-04-14", 1_000_000));
        Assert.Equal(2, Cost("openai", "gpt-4.1-2025-04-14", 1_000_000));

        RudderStackAI.ClearPrices();
        Assert.Null(Cost("openai", "gpt-4.1", 1_000_000));
    }

    [Fact]
    public void Configure_PricesWithProvider_KeyedByProvider()
    {
        RudderStackAI.Configure(o => o.Prices = new Dictionary<string, ModelPrice>
        {
            ["claude-sonnet-4-5"] = new(3, 15) { Provider = "anthropic" },
            ["gpt-4.1"] = new(2, 8),
        });

        Assert.Equal(3, Cost("anthropic", "claude-sonnet-4-5-20250929", 1_000_000));
        Assert.Null(Cost("aws.bedrock", "claude-sonnet-4-5", 1_000_000));
        Assert.Equal(2, Cost("azure.ai.openai", "gpt-4.1", 1_000_000));

        // A generic price for the same model prices other providers; the provider price still wins for its own.
        RudderStackAI.RegisterPrice("claude-sonnet-4-5", new ModelPrice(9, 45));
        Assert.Equal(3, Cost("anthropic", "claude-sonnet-4-5", 1_000_000));
        Assert.Equal(9, Cost("aws.bedrock", "claude-sonnet-4-5", 1_000_000));
    }

    [Fact]
    public void Configure_WithoutPrices_DoesNotRestoreClearedPrices()
    {
        RudderStackAI.Configure(o => o.Prices = new Dictionary<string, ModelPrice> { ["gpt-4.1"] = new(2, 8) });
        RudderStackAI.ClearPrices();

        RudderStackAI.Configure(o => o.Redact = false);
        Assert.Null(Cost("openai", "gpt-4.1", 1_000_000));

        // Setting prices again registers them again.
        RudderStackAI.Configure(o => o.Prices = new Dictionary<string, ModelPrice> { ["gpt-4.1"] = new(2, 8) });
        Assert.Equal(2, Cost("openai", "gpt-4.1", 1_000_000));
    }

    [Fact]
    public void Configure_InvalidPrice_ThrowsAndChangesNothing()
    {
        var before = RudderStackAI.Options;

        var ex = Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.Prices = new Dictionary<string, ModelPrice>
            {
                ["gpt-4.1"] = new(2, 8),
                ["gpt-4.1-mini"] = new(0.4m, 1.6m, TierMultipliers: new Dictionary<string, decimal> { ["turbo"] = 2 }),
            };
        }));

        Assert.Equal(nameof(AIOptions.Prices), ex.ParamName);
        Assert.Same(before, RudderStackAI.Options);
        Assert.Null(Cost("openai", "gpt-4.1", 1_000_000));
    }

    [Fact]
    public void ReportedCost_AcceptsNonNegativeNumbersAndDecimalStrings()
    {
        Assert.Equal(0.0012, CostCalculator.ReportedCost(0.0012));
        Assert.Equal(0, CostCalculator.ReportedCost(0));
        Assert.Equal(2, CostCalculator.ReportedCost(2L));
        Assert.Equal(0.5, CostCalculator.ReportedCost(0.5m));
        Assert.Equal(0.0012, CostCalculator.ReportedCost("0.0012"));
        Assert.Equal(1.2e-05, CostCalculator.ReportedCost(" 1.2e-05 "));
        Assert.Equal(0.25, CostCalculator.ReportedCost(JsonDocument.Parse("0.25").RootElement));
        Assert.Equal(0.25, CostCalculator.ReportedCost(JsonDocument.Parse("\"0.25\"").RootElement));
        foreach (var bad in new object?[] { null, "", "  ", "abc", -1, "-0.5", double.NaN, double.PositiveInfinity, true })
        {
            Assert.Null(CostCalculator.ReportedCost(bad));
        }
    }

    [Fact]
    public void Credits_StableHook_PricedOnce()
    {
        var calls = 0;
        var credits = CreditsRunner.Price(
            input =>
            {
                calls++;
                return input.InputTokens / 100m;
            },
            () => (new CreditsInput { Model = "m", InputTokens = 250 }, 7),
            () => 7);

        Assert.Equal(2.5m, credits);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Credits_ThreeAttemptsThenUnstable()
    {
        RudderStackAI.Configure(o => o.OnError = (e, info) => reported.Add((e, info)));
        var revision = 0;
        var calls = 0;
        // Each attempt, a re-entrant enrichment changes the pricing basis while the hook runs.
        var credits = CreditsRunner.Price(
            _ =>
            {
                calls++;
                revision++;
                return 1m;
            },
            () => (new CreditsInput { Model = "m" }, revision),
            () => revision);

        Assert.Null(credits);
        Assert.Equal(CreditsRunner.MaxAttempts, calls);
        var (error, info) = Assert.Single(reported);
        Assert.Equal(ErrorKind.CreditsUnstable, info.Kind);
        Assert.Equal("credits", info.Where);
        Assert.IsType<RudderStackAIException>(error);
    }

    [Fact]
    public void Credits_BasisSettlesOnSecondAttempt()
    {
        var revision = 0;
        var seen = new List<long>();
        var credits = CreditsRunner.Price(
            input =>
            {
                seen.Add(input.InputTokens);
                if (revision == 0) revision = 1;
                return input.InputTokens;
            },
            () => (new CreditsInput { Model = "m", InputTokens = revision == 0 ? 10 : 20 }, revision),
            () => revision);

        Assert.Equal(20m, credits);
        Assert.Equal([10L, 20L], seen);
    }

    [Fact]
    public void Credits_ThrowingOrNegativeHook_ReportsUserCallback()
    {
        RudderStackAI.Configure(o => o.OnError = (e, info) => reported.Add((e, info)));
        var boom = new InvalidOperationException("boom");

        Assert.Null(CreditsRunner.Price(_ => throw boom, () => (new CreditsInput(), 0), () => 0));
        Assert.Same(boom, reported[0].Error);
        Assert.Equal(ErrorKind.UserCallback, reported[0].Info.Kind);

        ErrorReporter.Rearm();
        Assert.Null(CreditsRunner.Price(_ => -1m, () => (new CreditsInput(), 0), () => 0));
        Assert.Equal(ErrorKind.UserCallback, reported[1].Info.Kind);

        Assert.Null(CreditsRunner.Price(_ => null, () => (new CreditsInput(), 0), () => 0));
        Assert.Equal(2, reported.Count);
    }

    private static double? Cost(string? provider, string? model, long input, long output = 0) =>
        RudderStackAI.EstimateCost(new CostInput { Provider = provider, Model = model, InputTokens = input, OutputTokens = output });

    private static double? Estimate(CostInput input) => RudderStackAI.EstimateCost(input);
}
