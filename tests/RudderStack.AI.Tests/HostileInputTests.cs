using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace RudderStack.AI.Tests;

/// <summary>Shapes an app or a provider controls must never blank a field, stall a thread or grow process state.</summary>
public sealed class HostileInputTests : IDisposable
{
    public HostileInputTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    private static JsonElement LoneSurrogate() => JsonDocument.Parse("\"\\ud800\"").RootElement;

    private static JsonElement Disposed()
    {
        var doc = JsonDocument.Parse("\"gone\"");
        var element = doc.RootElement;
        doc.Dispose();
        return element;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ValueCapture_UnreadableElementInArray_DropsThatValueOnly(bool disposed)
    {
        object?[] value = ["keep me", disposed ? Disposed() : LoneSurrogate(), "keep me too"];

        var captured = ValueCapture.Capture(value, new CaptureBudget());

        Assert.Equal("""["keep me",null,"keep me too"]""", captured!.ToJsonString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ValueCapture_UnreadableElementInAppMap_KeepsLaterKeys(bool disposed)
    {
        var map = new Dictionary<string, object?> { ["a"] = "keep", ["b"] = disposed ? Disposed() : LoneSurrogate(), ["c"] = "later" };

        var captured = ValueCapture.AppMap(map);

        Assert.Equal("""{"a":"keep","b":null,"c":"later"}""", captured.ToJsonString());
    }

    [Fact]
    public void ValueCapture_ElementWithLoneSurrogateKey_SkipsThatEntryOnly()
    {
        var element = JsonDocument.Parse("""{"a":"keep","\ud800":"x","c":"later"}""").RootElement;

        var captured = ValueCapture.Capture(element, new CaptureBudget());

        Assert.Equal("""{"a":"keep","c":"later"}""", captured!.ToJsonString());
    }

    [Fact]
    public void CanonicalModel_FiftyKilobyteModel_IsFastAndUnchanged()
    {
        var model = "anthropic.claude-" + string.Concat(Enumerable.Repeat("-v1:0", 10_000));
        var clock = Stopwatch.StartNew();

        var canonical = ProviderNormalization.CanonicalModel(model);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
        Assert.Equal(model, canonical);
    }

    [Fact]
    public void ContentProperty_DistinctSpellings_WarnOncePerField()
    {
        var warnings = new List<string>();
        Warnings.Sink = warnings.Add;
        var off = CapturePolicyResolver.Resolve(CaptureContentPolicy.None);

        foreach (var key in new[] { "PromptText", "prompt-text", "prompt__text" })
        {
            Assert.True(ContentProperties.DropContentProperty(key, off));
        }

        Assert.Single(warnings);
    }

    private static List<object?> Messages(IEnumerable<string> parts) =>
        [new Dictionary<string, object?> { ["role"] = "user", ["response"] = parts.Cast<object?>().ToList() }];

    [Fact]
    public void InputTrimmer_CutsLongestStringsFirst()
    {
        var trimmed = InputTrimmer.Trim(Messages(["aaaa", "bb", "cccccc"]), 7);

        var response = (List<object?>)((Dictionary<string, object?>)trimmed![0]!)["response"]!;
        Assert.Equal(new object?[] { "aaa", "bb", "" }, response);
    }

    [Fact]
    public void InputTrimmer_TwentyThousandShortStrings_IsFast()
    {
        var parts = Enumerable.Range(0, 20_000).Select(i => "row-" + i).ToList();
        var clock = Stopwatch.StartNew();

        var trimmed = InputTrimmer.Trim(Messages(parts), 100_000);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
        Assert.NotNull(trimmed);
    }

    [Theory]
    [InlineData("""{"interaction_id":"i0","interaction_id":"i1","schema_version":1}""")]
    [InlineData("""{"interaction_id":"i0","pending_calls":[{"call_id":"a","call_id":"b"}]}""")]
    [InlineData("""{"interaction_id":"i0","context":{"app":{"a":1,"a":2}}}""")]
    public async Task Snapshot_RepeatedKey_IsUnusableAndStartsAFreshRun(string json)
    {
        var warnings = new List<string>();
        Warnings.Sink = warnings.Add;

        Assert.False(PausedInteraction.TryParse(json, out var snapshot, out var error));
        Assert.Null(snapshot);
        Assert.NotNull(error);

        var resume = PausedInteraction.ParseOrWarn(json);
        Assert.Null(resume);
        Assert.Single(warnings);

        var ran = false;
        var id = await RudderStackAI.RunInteractionAsync(new() { Resume = resume }, interaction =>
        {
            ran = true;
            return Task.FromResult(interaction.Id);
        });
        Assert.True(ran);
        Assert.NotEqual("i0", id);
    }

    [Fact]
    public void RecordCall_AmountPastDecimalRange_KeepsTheCallWithoutTheAmount()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        Assert.True(interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", CostUsd = 1e30, Credits = 1e30 }));
        interaction.End();

        Assert.Equal(1, (long)recorder.Response()["llm_call_count"]!);
    }

    [Fact]
    public void Snapshot_PausedTimeBeyondTimeSpan_IsInvalid()
    {
        Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", ConversationId = "c" });
        var json = JsonNode.Parse(interaction.Pause()!.ToJson())!;
        json["total_paused_ms"] = 9.5e14;

        Assert.False(PausedInteraction.TryParse(json.ToJsonString(), out _, out var error));
        Assert.Contains("total_paused_ms", error);
    }

    [Fact]
    public void ToolEventRule_LazyResult_IsNotEnumerated()
    {
        var recorder = Captured.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["fetch"] = "fetched" });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var enumerated = false;
        IEnumerable<int> Lazy()
        {
            enumerated = true;
            yield return 1;
        }

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "fetch", Error = false, Result = Lazy() });
        interaction.End();

        Assert.False(enumerated);
        Assert.Single(recorder.Named("fetched"));
    }

    [Fact]
    public void AIContextValues_ToString_OmitsCookies()
    {
        var values = new AIContextValues
        {
            UserId = "u1",
            CookieHeader = "rl_session=secret",
            Cookies = new Dictionary<string, string> { ["rl_user_id"] = "secret" },
        };

        var text = values.ToString();

        Assert.Contains("UserId = u1", text);
        Assert.DoesNotContain("secret", text);
    }
}
