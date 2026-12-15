using System.Text.Json;
using System.Text.Json.Nodes;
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
    public void DefaultPricing_UsesDefaultPricesOnlyWhenEnabled()
    {
        SetDefaults("""[{"provider":"openai","model":"m","input_per_mtok":2,"output_per_mtok":0}]""");
        RudderStackAI.Configure(o => o.DefaultPrices = false);
        Assert.Null(Cost("openai", "m", 1_000_000));
        RudderStackAI.RegisterPrice("m", new ModelPrice(3, 8));
        Assert.Equal(3, Cost("openai", "m", 1_000_000));
        RudderStackAI.ClearPrices();
        RudderStackAI.Configure(o => o.DefaultPrices = true);
        Assert.Equal(2, Cost("openai", "m", 1_000_000));
    }

    [Theory]
    [InlineData(true, true, false, 1000, null, 0.5, 0.007, "registered")]
    [InlineData(false, true, false, 1000, null, 0.5, 0.5, "reported")]
    [InlineData(true, false, false, 1000, null, 0.5, 0.5, "reported")]
    [InlineData(true, true, true, 1000, null, 0.5, 0.5, "reported")]
    [InlineData(true, true, false, 0, null, 0.5, 0.5, "reported")]
    [InlineData(true, true, false, 1000, "api_error", 0.5, 0.007, "registered")]
    [InlineData(true, true, false, 1000, "api_error", null, null, null)]
    [InlineData(true, false, false, 1000, "api_error", 0.5, 0.5, "reported")]
    [InlineData(true, true, false, 1000, "cancelled", null, null, null)]
    [InlineData(true, true, false, 1000, "cancelled", 0.5, 0.5, "reported")]
    public void PreferRegisteredPrices_OverridesOnlyApplicableReportedCosts(
        bool preferRegistered, bool registered, bool usageUnknown, long tokens, string? errorType,
        double? reportedCost, double? expectedCost, string? expectedSource)
    {
        SetDefaults("""[{"provider":"openai","model":"m","input_per_mtok":2,"output_per_mtok":0}]""");
        var inputs = new List<CreditsInput>();
        var recorder = Captured.Configure(o =>
        {
            o.PreferRegisteredPrices = preferRegistered;
            o.EmitLlmCalls = true;
            o.Credits = input =>
            {
                inputs.Add(input);
                return null;
            };
        });
        if (registered) RudderStackAI.RegisterPrice("m", new ModelPrice(7, 0));
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new()
        {
            Provider = "openai",
            Model = "m",
            InputTokens = tokens,
            UsageUnknown = usageUnknown,
            ErrorType = errorType,
            CostUsd = reportedCost,
        });
        interaction.End();

        var response = recorder.Response();
        Assert.Equal(expectedCost, (double?)response["total_cost_usd"]);
        Assert.Equal(expectedSource, (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        Assert.Equal(expectedCost, (double?)entry["cost_usd"]);
        Assert.Equal(expectedSource, (string?)entry["cost_source"]);
        var emitted = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(expectedCost, (double?)emitted["cost_usd"]);
        Assert.Equal(expectedSource, (string?)emitted["cost_source"]);
        if (errorType is null && !usageUnknown)
        {
            var input = Assert.Single(inputs);
            Assert.Equal(expectedCost, input.CostUsd);
            Assert.Equal(expectedSource, input.CostSource);
        }
    }

    [Theory]
    [InlineData(true, true, 1000, null, 0.5, 0.007, "registered")]
    [InlineData(true, false, 1000, null, 0.5, 0.007, "registered")]
    [InlineData(false, true, 1000, null, 0.5, 0.5, "reported")]
    [InlineData(true, true, 0, null, 0.5, 0.5, "reported")]
    [InlineData(true, false, 0, null, 0.5, 0.5, "reported")]
    [InlineData(true, true, 1000, "api_error", 0.5, 0.007, "registered")]
    [InlineData(true, false, 1000, "api_error", 0.5, 0.007, "registered")]
    [InlineData(false, true, 1000, "api_error", 0.5, 0.5, "reported")]
    [InlineData(true, true, 1000, "api_error", null, null, null)]
    public void PreferRegisteredPrices_TwinCosts(
        bool preferRegistered, bool spanFirst, long tokens, string? errorType, double? reportedCost,
        double? expectedCost, string? expectedSource)
    {
        var inputs = new List<CreditsInput>();
        var recorder = Captured.Configure(o =>
        {
            o.PreferRegisteredPrices = preferRegistered;
            o.Credits = input =>
            {
                inputs.Add(input);
                return null;
            };
        });
        RudderStackAI.RegisterPrice("m", new ModelPrice(7, 0));
        var span = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            Integration = "tracing",
            ResponseId = "twin",
            UsageUnknown = reportedCost is not null,
            InputTokens = tokens,
            CostUsd = errorType is null ? reportedCost : null,
        };
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            Integration = "openai",
            ResponseId = "twin",
            InputTokens = tokens,
            ErrorType = errorType,
            CostUsd = errorType is not null ? reportedCost : null,
        };
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(spanFirst ? span : wrapper);
        interaction.RecordCall(spanFirst ? wrapper : span);
        interaction.End();

        var response = recorder.Response();
        Assert.Equal(expectedCost, (double?)response["total_cost_usd"]);
        Assert.Equal(expectedSource, (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        Assert.Equal(expectedCost, (double?)entry["cost_usd"]);
        Assert.Equal(expectedSource, (string?)entry["cost_source"]);
        if (errorType is null)
        {
            Assert.Equal(expectedCost, inputs[^1].CostUsd);
            Assert.Equal(expectedSource, inputs[^1].CostSource);
        }
    }

    [Theory]
    [InlineData(true, "cancelled", 1000, "gpt-4o", "gpt-4o", 0.5, "reported")]
    [InlineData(false, "cancelled", 1000, "gpt-4o", "gpt-4o", 0.5, "reported")]
    [InlineData(true, null, 0, "gpt-4o", "gpt-4o", 0.5, "reported")]
    [InlineData(false, null, 0, "gpt-4o", "gpt-4o", 0.5, "reported")]
    [InlineData(true, null, 1000, "gpt-4o-2024-08-06", "gpt-4o", 0.5, "reported")]
    [InlineData(false, null, 1000, "gpt-4o-2024-08-06", "gpt-4o", 0.5, "reported")]
    [InlineData(true, null, 1000, "gpt-4o-2024-08-06", null, 0.007, "registered")]
    [InlineData(false, null, 1000, "gpt-4o-2024-08-06", null, 0.007, "registered")]
    public void PreferRegisteredPrices_ReconcilesReportedSpanCostWithCostlessWrapper(
        bool spanFirst, string? wrapperError, long wrapperTokens, string spanModel, string? wrapperModel, double cost, string source)
    {
        SetDefaults("""[{"provider":"openai","model":"gpt-4o","input_per_mtok":2,"output_per_mtok":0}]""");
        var recorder = Captured.Configure(o =>
        {
            o.PreferRegisteredPrices = true;
            o.EmitLlmCalls = true;
        });
        RudderStackAI.RegisterPrice(spanModel, new ModelPrice(7, 0));
        var span = new LlmCall
        {
            Provider = "openai",
            Model = spanModel,
            Integration = "tracing",
            ResponseId = "twin",
            InputTokens = 1000,
            CostUsd = 0.5,
            StartedAt = DateTimeOffset.UtcNow,
        };
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = wrapperModel,
            Integration = "openai",
            ResponseId = "twin",
            InputTokens = wrapperTokens,
            ErrorType = wrapperError,
        };
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(spanFirst ? span : wrapper);
        Assert.Equal(spanFirst ? 0 : 1, recorder.Named("ai_llm_response_received").Count);
        interaction.RecordCall(spanFirst ? wrapper : span);
        interaction.End();

        var model = spanFirst ? spanModel : wrapperModel ?? spanModel;
        var response = recorder.Response();
        Assert.Equal(cost, (double?)response["total_cost_usd"]);
        Assert.Equal(source, (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        Assert.Equal(model, (string?)entry["model"]);
        Assert.Equal(wrapperTokens, (long?)entry["input_tokens"]);
        Assert.Equal(cost, (double?)entry["cost_usd"]);
        Assert.Equal(source, (string?)entry["cost_source"]);
        var emitted = Assert.Single(recorder.Named("ai_llm_response_received"));
        if (spanFirst)
        {
            Assert.Equal(model, (string?)emitted["model"]);
            Assert.Equal(cost, (double?)emitted["cost_usd"]);
            Assert.Equal(source, (string?)emitted["cost_source"]);
        }
    }

    [Theory]
    [InlineData(true, true, true, 0.00072, "registered")]
    [InlineData(false, true, true, 0.00072, "registered")]
    [InlineData(true, true, false, 0.00072, "registered")]
    [InlineData(false, true, false, 0.00072, "registered")]
    [InlineData(true, false, true, 0.0072, "registered")]
    [InlineData(false, false, true, 0.0072, "registered")]
    public void PreferRegisteredPrices_PricesMergedUsageWithDeployedWrapperModel(
        bool spanFirst, bool registerDeployment, bool registerFamily, double cost, string source)
    {
        const string family = "claude-sonnet-4-5";
        const string deployment = "us.anthropic.claude-sonnet-4-5-20250929-v1:0";
        CreditsInput? pricedUsage = null;
        var recorder = Captured.Configure(o =>
        {
            o.PreferRegisteredPrices = true;
            o.EmitLlmCalls = true;
            o.Credits = input =>
            {
                pricedUsage = input;
                return null;
            };
        });
        if (registerDeployment) RudderStackAI.RegisterPrice(deployment, new ModelPrice(3, 12));
        if (registerFamily) RudderStackAI.RegisterPrice(family, new ModelPrice(30, 120));
        var span = new LlmCall
        {
            Provider = "aws.bedrock",
            Model = family,
            Integration = "tracing",
            ResponseId = "twin",
            InputTokens = 50,
            StartedAt = DateTimeOffset.UtcNow,
        };
        var wrapper = span with { Model = deployment, Integration = "bedrock", InputTokens = 120, OutputTokens = 30, CostUsd = 0.5 };
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(spanFirst ? span : wrapper);
        Assert.Equal(spanFirst ? 0 : 1, recorder.Named("ai_llm_response_received").Count);
        interaction.RecordCall(spanFirst ? wrapper : span);
        interaction.End();

        Assert.NotNull(pricedUsage);
        Assert.Equal(deployment, pricedUsage.Model);
        var response = recorder.Response();
        Assert.Equal(cost, (double?)response["total_cost_usd"]);
        Assert.Equal(source, (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        Assert.Equal(120, (long?)entry["input_tokens"]);
        foreach (var properties in new[] { entry, Assert.Single(recorder.Named("ai_llm_response_received")) })
        {
            Assert.Equal(family, (string?)properties["model"]);
            Assert.Equal(cost, (double?)properties["cost_usd"]);
            Assert.Equal(source, (string?)properties["cost_source"]);
        }
    }

    [Theory]
    [InlineData(true, false, 1000, 1, 0.017, 0.01)]
    [InlineData(false, false, 2000, 2, 0.0305, 0.02)]
    [InlineData(true, true, 2000, 2, 0.034, 0.02)]
    [InlineData(false, true, 2000, 2, 0.034, 0.02)]
    public void PreferRegisteredPrices_FailedTwinsPriceRetainedUsageAndToolFees(
        bool spanFirst, bool spanUsageUnknown, long tokens, long toolCount, double cost, double fee)
    {
        var recorder = Captured.Configure(o =>
        {
            o.PreferRegisteredPrices = true;
            o.EmitLlmCalls = true;
        });
        RudderStackAI.RegisterPrice("m", new ModelPrice(7, 0,
            TierMultipliers: new Dictionary<string, decimal> { ["flex"] = 0.75m, ["fast"] = 2m },
            ServerToolFees: new Dictionary<string, decimal> { ["web_search"] = 0.01m }));
        var span = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            Integration = "tracing",
            ResponseId = "twin",
            InputTokens = 1000,
            UsageUnknown = spanUsageUnknown,
            ServiceTier = spanUsageUnknown ? "fast" : null,
            ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 1 },
            ErrorType = "api_error",
            CostUsd = 0.5,
            StartedAt = DateTimeOffset.UtcNow,
        };
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            Integration = "openai",
            ResponseId = "twin",
            InputTokens = 2000,
            ServiceTier = spanUsageUnknown ? null : "flex",
            ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 2 },
            ErrorType = "api_error",
            CostUsd = 0.6,
        };
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(spanFirst ? span : wrapper);
        Assert.Equal(spanFirst ? 0 : 1, recorder.Named("ai_llm_response_received").Count);
        interaction.RecordCall(spanFirst ? wrapper : span);
        interaction.End();

        var response = recorder.Response();
        Assert.Equal(cost, (double?)response["total_cost_usd"]);
        Assert.Equal("registered", (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        if (spanUsageUnknown) Assert.False(entry.AsObject().ContainsKey("service_tier"));
        var emitted = Assert.Single(recorder.Named("ai_llm_response_received"));
        JsonNode[] priced = spanFirst ? [entry, emitted] : [entry];
        foreach (var properties in priced)
        {
            Assert.Equal(tokens, (long?)properties["input_tokens"]);
            Assert.Equal(toolCount, (long?)properties["server_tool_call_count"]);
            Assert.Equal(fee, (double?)properties["server_tool_cost_usd"]);
            Assert.Equal(cost, (double?)properties["cost_usd"]);
            Assert.Equal("registered", (string?)properties["cost_source"]);
        }
    }

    [Fact]
    public void DefaultPricing_MatchesServiceCandidatesTagsAndRegisteredOverrides()
    {
        SetDefaults("""
            [
              {"provider":"google","model":"m","input_per_mtok":1,"output_per_mtok":0},
              {"provider":"gcp.gemini","model":"m","input_per_mtok":2,"output_per_mtok":0},
              {"provider":"gcp.gemini","model":"m-20251201","input_per_mtok":3,"output_per_mtok":0},
              {"provider":"gcp.gemini","model":"m:free","input_per_mtok":0,"output_per_mtok":0},
              {"provider":"aws.bedrock","model":"m","input_per_mtok":4,"output_per_mtok":0},
              {"provider":"aws.bedrock","model":"anthropic.m","input_per_mtok":5,"output_per_mtok":0},
              {"provider":"azure.ai.openai","model":"m","input_per_mtok":6,"output_per_mtok":0},
              {"provider":"openrouter","model":"m","input_per_mtok":7,"output_per_mtok":0},
              {"provider":"openai","model":"bad","input_per_mtok":0,"output_per_mtok":-1},
              {"provider":"openai","model":"incomplete","input_per_mtok":0},
              {"model":"m","input_per_mtok":0,"output_per_mtok":0},
              null
            ]
            """);
        RudderStackAI.Configure(o => o.AzureDeploymentModels = new Dictionary<string, string> { ["prod"] = "m" });

        Assert.Equal(1, Cost("google", "m-20251101", 1_000_000));
        Assert.Equal(2, Cost("GCP.GEMINI", "M", 1_000_000));
        Assert.Equal(3, Cost("google", "m-20251201", 1_000_000));
        Assert.Equal(0, Cost("google", "m:FREE", 1_000_000));
        Assert.Null(Cost("google", "m-20251201:free", 1_000_000));
        Assert.Null(Cost("google", "m-mini", 1_000_000));
        Assert.Null(Cost("google.vertex", "m", 1_000_000));
        Assert.Null(Cost(null, "m", 1_000_000));
        Assert.Null(Cost("openai", "bad", 1_000_000));
        Assert.Null(Cost("openai", "incomplete", 1_000_000));
        Assert.Equal(5, Cost("aws.bedrock", "us.anthropic.m-20251201-v1:0", 1_000_000));
        Assert.Equal(6, Cost("azure.ai.openai", "PROD", 1_000_000));
        Assert.Equal(7, Cost("openrouter", "vendor/m", 1_000_000));

        RudderStackAI.RegisterPrice("m", new ModelPrice(9, 0));
        Assert.Equal(9, Cost("google", "m-20251201", 1_000_000));
        Assert.Equal(9, Cost("google", "m-20251201:free", 1_000_000));
        RudderStackAI.ClearPrices();
        Assert.Equal(3, Cost("google", "m-20251201", 1_000_000));
        SetDefaults("[]");
        Assert.Null(Cost("google", "m", 1_000_000));
    }

    [Fact]
    public void DefaultPricing_ParsesAllRateDimensions()
    {
        SetDefaults("""
            [{"provider":"openai","model":"m","input_per_mtok":1,"output_per_mtok":2,
              "tier_multipliers":{"batch":0.5},"server_tool_per_call":{"web_search":0.01},
              "long_context":{"threshold_tokens":100,"input_per_mtok":10,"output_per_mtok":20,
                "cached_input_per_mtok":1,"cache_write_per_mtok":15,"cache_write_1h_per_mtok":25}}]
            """);
        var input = new CostInput
        {
            Provider = "openai",
            Model = "m",
            InputTokens = 1_000_000,
            CachedInputTokens = 200_000,
            CacheWriteTokens = 200_000,
            CacheWrite1hTokens = 100_000,
            OutputTokens = 100_000,
            ServiceTier = "batch",
            ServerToolCalls = new Dictionary<string, int> { ["web_search"] = 2 },
        };
        var priced = Assert.IsType<CallCost>(CostCalculator.Price(input));
        Assert.Equal(CostSource.Default, priced.Source);
        Assert.Equal(6.12m, priced.CostUsd);
        Assert.Equal(0.02m, priced.ServerToolCostUsd);
        Assert.Equal(0.0001, Cost("openai", "m", 100));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultPricing_TwinCreditsUseReportedCostWithWrapperUsage(bool spanFirst)
    {
        SetDefaults("""[{"provider":"openai","model":"m","input_per_mtok":2,"output_per_mtok":0}]""");
        var inputs = new List<CreditsInput>();
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.Credits = input =>
            {
                inputs.Add(input);
                return (decimal?)input.CostUsd * input.InputTokens;
            };
        });
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            Integration = "tracing",
            CostUsd = 0.5,
            UsageUnknown = true,
            StartedAt = now,
            EndedAt = now,
        };
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            Integration = "openai",
            InputTokens = 1000,
            StartedAt = now,
            EndedAt = now,
        };
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(spanFirst ? span : wrapper);
        interaction.RecordCall(spanFirst ? wrapper : span);
        interaction.End();

        Assert.Equal("reported", inputs[^1].CostSource);
        Assert.Equal(0.5, inputs[^1].CostUsd);
        Assert.Equal(1000, inputs[^1].InputTokens);
        if (!spanFirst) Assert.Equal("default", inputs[0].CostSource);
        var response = recorder.Response();
        Assert.Equal(0.5, (double?)response["total_cost_usd"]);
        Assert.Equal("reported", (string?)response["total_cost_source"]);
        Assert.Equal("reported", (string?)response["usage_breakdown"]![0]!["cost_source"]);
        Assert.Equal(500, (double?)response["total_credits"]);
        var emitted = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(spanFirst ? "reported" : "default", (string?)emitted["cost_source"]);
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData(5.0, 5)]
    public void DefaultPricing_TwinArrivingDuringWrapperHookRepricesMergedInput(double? explicitCredits, int expectedCredits)
    {
        SetDefaults("""[{"provider":"openai","model":"m","input_per_mtok":2,"output_per_mtok":0}]""");
        var now = RudderStackAI.Clock.GetUtcNow();
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            Integration = "openai",
            InputTokens = 100,
            StartedAt = now,
            EndedAt = now,
        };
        Interaction? interaction = null;
        var inputs = new List<CreditsInput>();
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.Credits = input =>
            {
                inputs.Add(input);
                if (inputs.Count == 1)
                {
                    interaction!.RecordCall(wrapper with
                    {
                        Integration = "tracing",
                        InputTokens = 10,
                        CostUsd = 0.5,
                        Credits = explicitCredits,
                        CallPurpose = "answer",
                    });
                }
                return input.InputTokens;
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        Assert.True(interaction.RecordCall(wrapper));
        interaction.End();

        if (explicitCredits is null)
        {
            Assert.Equal(2, inputs.Count);
            Assert.Equal(100, inputs[^1].InputTokens);
            Assert.Equal(0.5, inputs[^1].CostUsd);
            Assert.Equal("reported", inputs[^1].CostSource);
            Assert.Equal("answer", inputs[^1].CallPurpose);
        }
        else
        {
            Assert.Single(inputs);
        }
        var response = recorder.Response();
        Assert.Equal(expectedCredits, (double?)response["total_credits"]);
        Assert.Equal(0.5, (double?)response["total_cost_usd"]);
        Assert.Equal("reported", (string?)response["total_cost_source"]);
        var breakdown = Assert.Single(response["usage_breakdown"]!.AsArray());
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        foreach (var entry in new[] { breakdown!, call })
        {
            Assert.Equal(expectedCredits, (double?)entry["credits"]);
            Assert.Equal(0.5, (double?)entry["cost_usd"]);
            Assert.Equal("reported", (string?)entry["cost_source"]);
        }
    }

    [Theory]
    [InlineData(null, null, 50.0)]
    [InlineData(0.0, null, 0.0)]
    [InlineData(null, "throw", null)]
    [InlineData(null, "negative", null)]
    public void DefaultPricing_TwinArrivingDuringSpanHookRepricesMergedInput(double? explicitCredits, string? failure, double? expectedCredits)
    {
        var now = RudderStackAI.Clock.GetUtcNow();
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            Integration = "openai",
            InputTokens = 100,
            OutputTokens = 20,
            ReasoningTokens = 5,
            CachedInputTokens = 2,
            CacheWriteTokens = 3,
            ServiceTier = "priority",
            Credits = explicitCredits,
            StartedAt = now,
            EndedAt = now,
        };
        var span = wrapper with
        {
            Model = "m-2025-01-01",
            Integration = "tracing",
            InputTokens = 10,
            ServiceTier = "flex",
            CostUsd = 0.5,
            Credits = null,
            CallPurpose = "answer",
        };
        Interaction? interaction = null;
        var inputs = new List<CreditsInput>();
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.Credits = input =>
            {
                inputs.Add(input);
                if (inputs.Count == 1) interaction!.RecordCall(wrapper);
                if (input.InputTokens == 100 && failure == "throw") throw new InvalidOperationException("credits failed");
                if (input.InputTokens == 100 && failure == "negative") return -1;
                return input.InputTokens * (decimal)(input.CostUsd ?? 0);
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(span);
        interaction.End();

        if (explicitCredits is null)
        {
            Assert.Equal(2, inputs.Count);
            Assert.Equal(new CreditsInput
            {
                Provider = "openai",
                Model = "m",
                InputTokens = 100,
                OutputTokens = 20,
                ReasoningTokens = 5,
                CachedInputTokens = 2,
                CacheWriteTokens = 3,
                ServiceTier = "fast",
                CostUsd = 0.5,
                CostSource = "reported",
                CallPurpose = "answer",
            }, inputs[^1]);
        }
        else
        {
            Assert.Single(inputs);
        }
        var response = recorder.Response();
        var breakdown = Assert.Single(response["usage_breakdown"]!.AsArray());
        Assert.Equal(expectedCredits, (double?)response["total_credits"]);
        Assert.Equal(expectedCredits, (double?)breakdown!["credits"]);
        Assert.Equal(0.5, (double?)response["total_cost_usd"]);
        Assert.Equal("reported", (string?)breakdown["cost_source"]);
    }

    [Fact]
    public void DefaultPricing_ThrowingOnWrapperUsageDropsSpanCredits()
    {
        var now = RudderStackAI.Clock.GetUtcNow();
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            Integration = "openai",
            InputTokens = 100,
            StartedAt = now,
            EndedAt = now,
        };
        var inputs = new List<CreditsInput>();
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.OnError = (error, info) => reported.Add((error, info));
            options.Credits = input =>
            {
                inputs.Add(input);
                if (input.InputTokens == 100) throw new InvalidOperationException("credits failed");
                return input.InputTokens;
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(wrapper with { Integration = "tracing", InputTokens = 10, CostUsd = 3 });
        interaction.RecordCall(wrapper);
        interaction.End();

        Assert.Equal([10L, 100L], inputs.Select(input => input.InputTokens));
        Assert.Equal(3, inputs[^1].CostUsd);
        Assert.Equal(ErrorKind.UserCallback, Assert.Single(reported).Info.Kind);
        var response = recorder.Response();
        Assert.Null(response["total_credits"]);
        Assert.Equal(3, (double?)response["total_cost_usd"]);
        var breakdown = Assert.Single(response["usage_breakdown"]!.AsArray());
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        foreach (var entry in new[] { breakdown!, call })
        {
            Assert.Null(entry["credits"]);
            Assert.Equal(3, (double?)entry["cost_usd"]);
            Assert.Equal("reported", (string?)entry["cost_source"]);
        }
    }

    [Theory]
    [InlineData(true, false, 7.0, 0)]
    [InlineData(false, false, 7.0, 0)]
    [InlineData(true, true, 7.0, 0)]
    [InlineData(false, true, 7.0, 7)]
    [InlineData(true, true, null, 0)]
    [InlineData(false, true, null, 0)]
    public void TwinPricing_ExplicitPrecedenceIncludesZeroAndFailedCalls(bool spanFirst, bool failed, double? spanCredits, double expected)
    {
        var recorder = Captured.Configure(options => options.EmitLlmCalls = true);
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall
        {
            Model = "m",
            ResponseId = "explicit",
            Integration = "tracing",
            InputTokens = 10,
            CostUsd = 0.50,
            Credits = spanCredits,
            ErrorType = failed ? "provider_error" : null,
            StartedAt = now,
            EndedAt = now,
        };
        var wrapper = span with { Integration = "openai", InputTokens = 100, CostUsd = null, Credits = 0 };
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(spanFirst ? span : wrapper);
        interaction.RecordCall(spanFirst ? wrapper : span);
        interaction.End();

        var response = recorder.Response();
        Assert.Equal(expected, (double?)response["total_credits"]);
        Assert.Equal(0.50, (double?)response["total_cost_usd"]);
        Assert.Equal("reported", (string?)response["total_cost_source"]);
    }

    [Fact]
    public async Task TwinPricing_EndDoesNotWaitForAStreamReportsMergedHook()
    {
        var timeout = TimeSpan.FromSeconds(3);
        var cancellation = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var recorder = Captured.Configure(options => options.Credits = input =>
        {
            if (input.InputTokens == 100)
            {
                entered.SetResult();
                release.Wait(timeout + timeout, cancellation);
            }
            return input.InputTokens;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var span = new LlmCall { Model = "m", ResponseId = "stream", Integration = "tracing", InputTokens = 10, CostUsd = 0.50 };
        interaction.RecordCall(span);
        var streamReport = Task.Run(() =>
        {
            using var report = interaction.BeginReport();
            interaction.RecordCall(span with { Integration = "openai", InputTokens = 100, CostUsd = null });
        }, cancellation);
        try
        {
            await entered.Task.WaitAsync(timeout, cancellation);
            await Task.Run(() => interaction.End(), cancellation).WaitAsync(timeout, cancellation);
        }
        finally
        {
            release.Set();
            await streamReport.WaitAsync(timeout, cancellation);
        }
        var response = recorder.Response();
        Assert.Equal(1, (long?)response["llm_call_count"]);
        Assert.Equal(0.50, (double?)response["total_cost_usd"]);
        Assert.Null(response["total_credits"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DefaultPricing_TwinRetryAndByokEnrichmentShareAttemptLimit(bool spanUsageUnknown)
    {
        var now = RudderStackAI.Clock.GetUtcNow();
        var wrapper = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            Integration = "openai",
            InputTokens = 100,
            StartedAt = now,
            EndedAt = now,
        };
        var span = wrapper with { Integration = "tracing", InputTokens = 10, CostUsd = 3, UsageUnknown = spanUsageUnknown };
        Interaction? interaction = null;
        var inputs = new List<CreditsInput>();
        var wrapperAttempts = 0;
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.OnError = (error, info) => reported.Add((error, info));
            options.Credits = input =>
            {
                inputs.Add(input);
                if (input.InputTokens == 100)
                {
                    switch (++wrapperAttempts)
                    {
                        case 1: interaction!.RecordCall(span); break;
                        case 2: interaction!.RecordCall(span with { Byok = true }); break;
                        case 3: interaction!.RecordCall(span with { Byok = false }); break;
                    }
                }
                return input.InputTokens;
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(wrapper);
        interaction.End();

        Assert.Equal(3, wrapperAttempts);
        Assert.Equal(3, inputs.Count);
        Assert.Equal(100, inputs[^1].InputTokens);
        Assert.Equal(3, inputs[^1].CostUsd);
        Assert.True(inputs[^1].Byok);
        Assert.Equal(ErrorKind.CreditsUnstable, Assert.Single(reported).Info.Kind);
        var response = recorder.Response();
        Assert.Null(response["total_credits"]);
        Assert.Equal(3, (double?)response["total_cost_usd"]);
        Assert.Null(Assert.Single(response["usage_breakdown"]!.AsArray())!["credits"]);
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.False((bool?)call["byok"]);
        Assert.Null(call["credits"]);
    }

    [Fact]
    public void DefaultPricing_FailedAndFoldedCallsKeepTheRightSource()
    {
        SetDefaults("""[{"provider":"openai","model":"m","input_per_mtok":2,"output_per_mtok":0}]""");
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.Limits = new Limits { MaxCallsPerInteraction = 1 };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new() { Provider = "openai", Model = "failed", ErrorType = "api_error" });
        interaction.RecordCall(new() { Provider = "openai", Model = "m", ErrorType = "api_error", InputTokens = 1000, CostUsd = 0.5 });
        interaction.RecordCall(new() { Provider = "openai", Model = "m", ErrorType = "api_error", InputTokens = 1000 });
        interaction.RecordCall(new() { Provider = "openai", Model = "m", InputTokens = 1000 });
        interaction.End();

        var response = recorder.Response();
        Assert.Equal(0.502, (double?)response["total_cost_usd"]);
        Assert.Equal("default", (string?)response["total_cost_source"]);
        var entries = response["usage_breakdown"]!.AsArray();
        Assert.Null(entries.Single(entry => (string?)entry!["model"] == "failed")!["cost_source"]);
        Assert.Equal("default", (string?)entries.Single(entry => (string?)entry!["model"] == "m")!["cost_source"]);
    }

    [Fact]
    public void DefaultPricing_EmbedsTableAndCanRestoreItAfterAnOverride()
    {
        using var stream = typeof(PriceRegistry).Assembly.GetManifestResourceStream("model-prices-v1.json");
        Assert.NotNull(stream);
        using var document = JsonDocument.Parse(stream);
        var entry = document.RootElement.GetProperty("prices")[0];
        var provider = entry.GetProperty("provider").GetString();
        var model = entry.GetProperty("model").GetString();
        SetDefaults("[]");
        Assert.Null(PriceRegistry.Lookup(provider, model));
        PriceRegistry.SetDefaultPrices();
        Assert.Equal(CostSource.Default, PriceRegistry.Lookup(provider, model)?.Source);
    }

    [Fact]
    public void DefaultPricing_TotalsHandleManyPricedGroups()
    {
        var calls = new RecordedCall[150_000];
        Array.Fill(calls, new RecordedCall { CostUsd = 1, CostSource = CostSource.Reported });
        calls[^2] = new RecordedCall { CostUsd = 1, CostSource = CostSource.Registered };
        Assert.Equal((150_000m, CostSource.Registered), Totals.Priced(calls));
        calls[^1] = new RecordedCall { CostUsd = 1, CostSource = CostSource.Default };
        Assert.Equal((150_000m, CostSource.Default), Totals.Priced(calls));
    }

    private static void SetDefaults(string json)
    {
        using var document = JsonDocument.Parse(json);
        PriceRegistry.SetDefaultPrices(document.RootElement);
    }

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
        var recorder = Captured.Configure(options =>
            options.Credits = input =>
            {
                calls++;
                return input.InputTokens / 100m;
            });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new LlmCall { Model = "m", InputTokens = 250 });
        interaction.End();

        Assert.Equal(2.5, (double?)recorder.Response()["total_credits"]);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Credits_ThreeAttemptsThenUnstable()
    {
        var call = new LlmCall { Model = "m", InputTokens = 10, ResponseId = "unstable" };
        Interaction? interaction = null;
        var calls = 0;
        var enrich = false;
        var recorder = Captured.Configure(options =>
        {
            options.OnError = (error, info) => reported.Add((error, info));
            options.Credits = _ =>
            {
                if (!enrich) return 10;
                calls++;
                interaction!.RecordCall(call with { Byok = calls % 2 == 0 });
                return 1m;
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(call);
        enrich = true;
        interaction.RecordCall(call with { Byok = true });
        interaction.End();

        Assert.Null(recorder.Response()["total_credits"]);
        Assert.Equal(CreditsRunner.MaxAttempts, calls);
        var (error, info) = Assert.Single(reported);
        Assert.Equal(ErrorKind.CreditsUnstable, info.Kind);
        Assert.Equal("credits", info.Where);
        Assert.IsType<RudderStackAIException>(error);
    }

    [Fact]
    public void Credits_BasisSettlesOnSecondAttempt()
    {
        var call = new LlmCall { Model = "m", InputTokens = 10, ResponseId = "settled" };
        Interaction? interaction = null;
        var seen = new List<bool?>();
        var enrich = false;
        var recorder = Captured.Configure(options =>
            options.Credits = input =>
            {
                if (!enrich) return 10;
                seen.Add(input.Byok);
                if (input.Byok is true) return 20;
                interaction!.RecordCall(call with { Byok = true });
                return 10;
            });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(call);
        enrich = true;
        interaction.RecordCall(call with { CallPurpose = "answer" });
        interaction.End();

        Assert.Equal(20, (double?)recorder.Response()["total_credits"]);
        Assert.Equal([null, true], seen);
    }

    [Fact]
    public void Credits_ThrowingOrNegativeHook_ReportsUserCallback()
    {
        RudderStackAI.Configure(o => o.OnError = (e, info) => reported.Add((e, info)));
        var boom = new InvalidOperationException("boom");

        Assert.Equal((null, true), CreditsRunner.Invoke(_ => throw boom, new CreditsInput()));
        Assert.Same(boom, reported[0].Error);
        Assert.Equal(ErrorKind.UserCallback, reported[0].Info.Kind);

        ErrorReporter.Rearm();
        Assert.Equal((null, true), CreditsRunner.Invoke(_ => -1m, new CreditsInput()));
        Assert.Equal(ErrorKind.UserCallback, reported[1].Info.Kind);

        Assert.Equal((null, false), CreditsRunner.Invoke(_ => null, new CreditsInput()));
        Assert.Equal(2, reported.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Credits_FailingHookDoesNotRetryAfterAnEnrichment(bool throws)
    {
        var call = new LlmCall { Model = "m", ResponseId = "repeat", InputTokens = 10 };
        Interaction? interaction = null;
        var attempts = 0;
        var recorder = Captured.Configure(options => options.Credits = _ =>
        {
            if (++attempts == 1) return 10;
            interaction!.RecordCall(call with { Byok = true });
            return throws ? throw new InvalidOperationException("credits") : -1;
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(call);
        interaction.RecordCall(call with { CallPurpose = "answer" });
        interaction.End();

        Assert.Equal(2, attempts);
        Assert.Null(recorder.Response()["total_credits"]);
    }

    private static double? Cost(string? provider, string? model, long input, long output = 0) =>
        RudderStackAI.EstimateCost(new CostInput { Provider = provider, Model = model, InputTokens = input, OutputTokens = output });

    private static double? Estimate(CostInput input) => RudderStackAI.EstimateCost(input);
}
