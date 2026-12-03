using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ConfigureTests : IDisposable
{
    public ConfigureTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public void Defaults_MatchNode()
    {
        var o = RudderStackAI.Options;
        Assert.Null(o.Analytics);
        Assert.Equal(CaptureContentPolicy.None, o.CaptureContent);
        Assert.False(o.EmitLlmCalls);
        Assert.False(o.EmitSpans);
        Assert.False(o.EmitTaskStarted);
        Assert.False(o.ToolBreakdown);
        Assert.True(o.IdentityFromCookies);
        Assert.True(o.Redact);
        Assert.Null(o.RedactHook);
        Assert.Null(o.EventRules);
        Assert.Null(o.Classifier);
        Assert.Null(o.Evaluator);
        Assert.Null(o.Credits);
        Assert.Null(o.AzureDeploymentModels);
        Assert.True(o.ServerFeedback);
        Assert.Null(o.OnError);
        Assert.True(o.FlushOnExit);
        Assert.Null(o.SampleRates);
        Assert.Null(o.Prices);
        Assert.Equal(new Limits(10000, null, 1000, 10000), o.Limits);
        Assert.Equal(TimeSpan.FromHours(1), o.Limits.Ttl);
    }

    [Fact]
    public void Configure_PartialUpdate_KeepsOtherOptions()
    {
        Action<Exception, ErrorInfo> hook = (_, _) => { };
        RudderStackAI.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.OnError = hook;
            o.SampleRates = new Dictionary<string, double> { ["ai_llm_response_received"] = 0.5 };
        });
        RudderStackAI.Configure(o => o.Redact = false);

        var current = RudderStackAI.Options;
        Assert.True(current.EmitLlmCalls);
        Assert.False(current.Redact);
        Assert.Same(hook, current.OnError);
        Assert.Equal(0.5, current.SampleRates!["ai_llm_response_received"]);
        Assert.True(current.ServerFeedback);
        Assert.True(current.IdentityFromCookies);
    }

    [Fact]
    public void Configure_InvalidSampleRate_ThrowsAndChangesNothing()
    {
        RudderStackAI.Configure(o =>
        {
            o.EmitSpans = true;
            o.SampleRates = new Dictionary<string, double> { ["mcp_tool_called"] = 0.05 };
        });
        var before = RudderStackAI.Options;

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => RudderStackAI.Configure(o =>
        {
            o.EmitSpans = false;
            o.Redact = false;
            o.SampleRates = new Dictionary<string, double> { ["ai_llm_response_received"] = 1.5 };
        }));

        Assert.Equal(nameof(AIOptions.SampleRates), ex.ParamName);
        Assert.Same(before, RudderStackAI.Options);
        Assert.True(RudderStackAI.Options.EmitSpans);
        Assert.True(RudderStackAI.Options.Redact);
        Assert.Equal(0.05, RudderStackAI.Options.SampleRates!["mcp_tool_called"]);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Configure_SampleRateOutsideZeroToOne_Throws(double rate) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RudderStackAI.Configure(o =>
            o.SampleRates = new Dictionary<string, double> { ["ai_llm_response_received"] = rate }));

    [Fact]
    public void Configure_SampleRatesEmptyEventName_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
            o.SampleRates = new Dictionary<string, double> { [""] = 0.5 }));
        Assert.Equal(nameof(AIOptions.SampleRates), ex.ParamName);
    }

    [Fact]
    public void Configure_ZeroLimit_Throws()
    {
        var limits = new[]
        {
            ("Limits.MaxOpenInteractions", new Limits(MaxOpenInteractions: 0)),
            ("Limits.MaxCallsPerInteraction", new Limits(MaxCallsPerInteraction: 0)),
            ("Limits.MaxMapEntries", new Limits(MaxMapEntries: 0)),
            ("Limits.InteractionTtl", new Limits(InteractionTtl: TimeSpan.Zero)),
            ("Limits.MaxMapEntries", new Limits(MaxMapEntries: -5)),
            ("Limits.InteractionTtl", new Limits(InteractionTtl: TimeSpan.FromSeconds(-1))),
        };
        foreach (var (name, value) in limits)
        {
            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => RudderStackAI.Configure(o => o.Limits = value));
            Assert.Equal(name, ex.ParamName);
        }
        Assert.Equal(new Limits(), RudderStackAI.Options.Limits);
    }

    [Fact]
    public void Configure_LimitsMergeWithAndNullRestoresDefaults()
    {
        RudderStackAI.Configure(o => o.Limits = o.Limits with { MaxMapEntries = 5, InteractionTtl = TimeSpan.FromMinutes(2) });
        Assert.Equal(new Limits(10000, TimeSpan.FromMinutes(2), 1000, 5), RudderStackAI.Options.Limits);
        Assert.Equal(TimeSpan.FromMinutes(2), RudderStackAI.Options.Limits.Ttl);

        RudderStackAI.Configure(o => o.Limits = null!);
        Assert.Equal(new Limits(), RudderStackAI.Options.Limits);
    }

    [Fact]
    public void Configure_EventRuleStartingWithAiOrMcp_Throws()
    {
        RudderStackAI.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["create_ticket"] = "ticket_created" });
        var before = RudderStackAI.Options;

        foreach (var reserved in new[] { "ai_x", "mcp_x" })
        {
            var ex = Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
                o.EventRules = new Dictionary<string, ToolEventRule> { ["save_memory"] = new ToolEventRule(reserved) }));
            Assert.Equal(nameof(AIOptions.EventRules), ex.ParamName);
            Assert.Contains("save_memory", ex.Message, StringComparison.Ordinal);
            Assert.Contains("reserved", ex.Message, StringComparison.Ordinal);
        }
        Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
            o.EventRules = new Dictionary<string, ToolEventRule> { ["save_memory"] = new ToolEventRule("") }));
        Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
            o.EventRules = new Dictionary<string, ToolEventRule> { ["save_memory"] = null! }));

        Assert.Same(before, RudderStackAI.Options);
        Assert.Equal("ticket_created", RudderStackAI.Options.EventRules!["create_ticket"].Event);
    }

    [Fact]
    public void Configure_InvalidValue_MessageDoesNotEchoValue()
    {
        var thrown = new List<ArgumentException>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => RudderStackAI.Configure(o =>
                o.SampleRates = new Dictionary<string, double> { ["ai_llm_response_received"] = 7.25 })),
            Assert.Throws<ArgumentOutOfRangeException>(() => RudderStackAI.Configure(o => o.Limits = new Limits(MaxMapEntries: -42))),
            Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
                o.EventRules = new Dictionary<string, ToolEventRule> { ["save_memory"] = new ToolEventRule("ai_sk_live_9f8e7d") })),
            Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
                o.AzureDeploymentModels = new Dictionary<string, string> { ["support-prod"] = "" })),
        };

        foreach (var ex in thrown)
        {
            Assert.DoesNotContain("7.25", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("-42", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("sk_live_9f8e7d", ex.Message, StringComparison.Ordinal);
            if (ex is ArgumentOutOfRangeException range) Assert.Null(range.ActualValue);
        }
    }

    [Fact]
    public void Configure_ThrowingCallback_ChangesNothing()
    {
        var before = RudderStackAI.Options;
        var boom = new InvalidOperationException("app bug");

        var ex = Assert.Throws<InvalidOperationException>(() => RudderStackAI.Configure(o =>
        {
            o.EmitSpans = true;
            throw boom;
        }));

        Assert.Same(boom, ex);
        Assert.Same(before, RudderStackAI.Options);
        Assert.False(RudderStackAI.Options.EmitSpans);
    }

    [Fact]
    public void Configure_KeptReferences_DoNotChangeLiveOptions()
    {
        AIOptions? kept = null;
        var rates = new Dictionary<string, double> { ["ai_llm_response_received"] = 0.5 };
        RudderStackAI.Configure(o =>
        {
            o.SampleRates = rates;
            kept = o;
        });

        kept!.Redact = false;
        rates["ai_llm_response_received"] = 9;
        rates["mcp_tool_called"] = 0.1;

        Assert.True(RudderStackAI.Options.Redact);
        Assert.Equal(0.5, RudderStackAI.Options.SampleRates!["ai_llm_response_received"]);
        Assert.False(RudderStackAI.Options.SampleRates.ContainsKey("mcp_tool_called"));
    }

    [Fact]
    public void Configure_AzureDeploymentModels_LowerCasedAndValidated()
    {
        RudderStackAI.Configure(o => o.AzureDeploymentModels = new Dictionary<string, string> { ["Support-Prod"] = "GPT-4o" });
        Assert.Equal("gpt-4o", RudderStackAI.Options.AzureDeploymentModels!["support-prod"]);

        var ex = Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
            o.AzureDeploymentModels = new Dictionary<string, string> { [""] = "gpt-4o" }));
        Assert.Equal(nameof(AIOptions.AzureDeploymentModels), ex.ParamName);
    }

    [Fact]
    public void Configure_PricesNeedModelNameAndPrice()
    {
        var ex = Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
            o.Prices = new Dictionary<string, ModelPrice> { ["gpt-4o"] = null! }));
        Assert.Equal(nameof(AIOptions.Prices), ex.ParamName);
        Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o =>
            o.Prices = new Dictionary<string, ModelPrice> { [""] = new ModelPrice(1, 2) }));
    }

    [Fact]
    public void Configure_NullCaptureContent_IsOff()
    {
        RudderStackAI.Configure(o => o.CaptureContent = true);
        Assert.Equal(CaptureContentPolicy.All, RudderStackAI.Options.CaptureContent);

        RudderStackAI.Configure(o => o.CaptureContent = null!);
        Assert.Equal(CaptureContentPolicy.None, RudderStackAI.Options.CaptureContent);
    }

    [Fact]
    public void CaptureContentPolicy_BoolConversion_SetsDefault()
    {
        CaptureContentPolicy on = true;
        CaptureContentPolicy off = false;
        SpanCapturePolicy spans = true;

        Assert.Equal(new CaptureContentPolicy { Default = true }, on);
        Assert.Equal(new CaptureContentPolicy { Default = false }, off);
        Assert.Same(CaptureContentPolicy.All, on);
        Assert.Same(CaptureContentPolicy.None, off);
        Assert.Equal(new SpanCapturePolicy { Default = true }, spans);
        Assert.Null(spans.Http);
    }

    [Fact]
    public void Configure_Null_Throws() => Assert.Throws<ArgumentNullException>(() => RudderStackAI.Configure(null!));

    [Fact]
    public void ResetForTests_RestoresDefaultsAndClock()
    {
        RudderStackAI.Clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        RudderStackAI.Configure(o => o.EmitSpans = true);

        RudderStackAI.ResetForTests();

        Assert.False(RudderStackAI.Options.EmitSpans);
        Assert.Same(TimeProvider.System, RudderStackAI.Clock);
    }
}
