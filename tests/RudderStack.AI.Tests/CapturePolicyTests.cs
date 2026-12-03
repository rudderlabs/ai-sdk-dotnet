using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class CapturePolicyTests : IDisposable
{
    private const string PolicyFixture = "capture-policy-v0.1.json";
    private static readonly string[] Sections = ["resolution", "custom_properties", "spans.cases", "invalid", "invalid_at_call_site"];

    public CapturePolicyTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    public static TheoryData<string, string> PolicyCases()
    {
        var data = new TheoryData<string, string>();
        var fixture = FixtureLoader.Load(PolicyFixture);
        foreach (var section in Sections)
        {
            foreach (var c in fixture.Section(section)) data.Add(section, c.Name);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(PolicyCases))]
    public void CapturePolicy_Fixture(string section, string name)
    {
        var c = FixtureLoader.Load(PolicyFixture).Section(section).Single(x => x.Name == name);
        if (Applicability.Check(PolicyFixture, c, new OpRegistry(), section: section) is { } skip) Assert.Skip(skip.Reason);

        switch (section)
        {
            case "resolution":
                var r = Resolve(c.Json);
                var actual = new JsonObject
                {
                    ["answer_text"] = r.AnswerText,
                    ["llm_calls"] = r.LlmCalls,
                    ["feedback_text"] = r.FeedbackText,
                    ["score_explanation"] = r.ScoreExplanation,
                    ["call_reason"] = r.CallReason,
                    ["error_message"] = r.ErrorMessage,
                    ["intent_summary"] = r.IntentSummary,
                    ["spans"] = new JsonObject { ["messages"] = r.Spans.Messages, ["tool_calls"] = r.Spans.ToolCalls, ["http"] = r.Spans.Http },
                };
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(c.Json.GetProperty("expected").GetRawText()), actual), actual.ToJsonString());
                break;
            case "custom_properties":
                Assert.Equal(c.Json.GetProperty("sent").GetBoolean(), Resolve(c.Json).CapturesField(c.Json.GetProperty("property").GetString()!));
                break;
            default:
                Assert.Fail($"{section} has no .NET driver: list its cases in tests/conformance-skips.json with a reason");
                break;
        }
    }

    [Fact]
    public void Resolve_NoLevels_AllOff()
    {
        var r = CapturePolicyResolver.Resolve();

        Assert.False(r.Any);
        Assert.Null(r.IntentSummary);
        Assert.False(r.CapturesField("custom_text"));
    }

    [Theory]
    [InlineData("promptText", "prompt_text")]
    [InlineData("PromptText", "prompt_text")]
    [InlineData("HTTPResponseText", "http_response_text")]
    [InlineData("response-text", "response_text")]
    [InlineData("__Intent  Summary__", "intent_summary")]
    [InlineData("outputToolCalls2", "output_tool_calls2")]
    public void NormalizePropertyKey_SnakeCases(string key, string expected) =>
        Assert.Equal(expected, ContentProperties.NormalizePropertyKey(key));

    [Fact]
    public void DropContentProperties_DropsContentNamesWhoseCaptureIsOff()
    {
        var warnings = new List<string>();
        Warnings.Sink = warnings.Add;
        var props = new JsonObject
        {
            ["promptText"] = "p",
            ["output_text"] = "o",
            ["input_truncated"] = true,
            ["intent_summary"] = "i",
            ["plan"] = "pro",
        };

        ContentProperties.DropContentProperties(props, CapturePolicyResolver.Resolve(new CaptureContentPolicy { LlmCalls = true }));

        Assert.Equal(["output_text", "input_truncated", "plan"], props.Select(p => p.Key));
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("custom property promptText was dropped", StringComparison.Ordinal));
    }

    [Fact]
    public void DropContentProperties_KeepsEverythingWhenCaptureIsOn()
    {
        var props = new JsonObject { ["prompt_text"] = "p", ["explanation"] = "e", ["callReason"] = "c" };

        ContentProperties.DropContentProperties(props, CapturePolicyResolver.Resolve(CaptureContentPolicy.All));

        Assert.Equal(3, props.Count);
    }

    [Fact]
    public void SkipList_SectionEntriesMatchOnlyTheirSection()
    {
        var c = FixtureLoader.Load(PolicyFixture).Section("invalid").Single(x => x.Name == "unknown_key");
        SkipEntry[] skips = [new(PolicyFixture, "unknown_key", "typed", "invalid"), new(PolicyFixture, SkipEntry.AnyCase, "whole", "spans.cases")];

        Assert.Equal("typed", Applicability.Check(PolicyFixture, c, new OpRegistry(), skips, "invalid")?.Reason);
        Assert.Null(Applicability.Check(PolicyFixture, c, new OpRegistry(), skips));
        Assert.Equal("whole", Applicability.Check(PolicyFixture, c, new OpRegistry(), skips, "spans.cases")?.Reason);
        Assert.Empty(Applicability.StaleEntries(skips));
        Assert.Equal(2, Applicability.StaleEntries(
        [
            new(PolicyFixture, "no_such_case", "gone", "invalid"),
            new(PolicyFixture, SkipEntry.AnyCase, "gone", "no_such_section"),
        ]).Count);
    }

    // A fixture case's levels, snake_case keys mapped to the typed policy; a key the mapping does not know fails.
    private static ResolvedCapture Resolve(JsonElement c) =>
        CapturePolicyResolver.Resolve([.. c.GetProperty("levels").EnumerateArray().Select(l => Policy(l.GetProperty("capture_content")))]);

    private static CaptureContentPolicy? Policy(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.True or JsonValueKind.False:
                return CaptureContentPolicy.FromBoolean(value.GetBoolean());
            case JsonValueKind.Object:
                var policy = new CaptureContentPolicy();
                foreach (var p in value.EnumerateObject())
                {
                    policy = p.Name switch
                    {
                        "default" => policy with { Default = p.Value.GetBoolean() },
                        "answer_text" => policy with { AnswerText = p.Value.GetBoolean() },
                        "llm_calls" => policy with { LlmCalls = p.Value.GetBoolean() },
                        "feedback_text" => policy with { FeedbackText = p.Value.GetBoolean() },
                        "score_explanation" => policy with { ScoreExplanation = p.Value.GetBoolean() },
                        "call_reason" => policy with { CallReason = p.Value.GetBoolean() },
                        "error_message" => policy with { ErrorMessage = p.Value.GetBoolean() },
                        "intent_summary" => policy with { IntentSummary = p.Value.GetBoolean() },
                        "spans" => policy with { Spans = SpanPolicy(p.Value) },
                        _ => throw new InvalidOperationException($"capture_content key {p.Name} has no .NET option"),
                    };
                }
                return policy;
            default:
                throw new InvalidOperationException($"capture_content {value.ValueKind} has no .NET option");
        }
    }

    private static SpanCapturePolicy SpanPolicy(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return SpanCapturePolicy.FromBoolean(value.GetBoolean());
        var policy = new SpanCapturePolicy();
        foreach (var p in value.EnumerateObject())
        {
            policy = p.Name switch
            {
                "default" => policy with { Default = p.Value.GetBoolean() },
                "messages" => policy with { Messages = p.Value.GetBoolean() },
                "tool_calls" => policy with { ToolCalls = p.Value.GetBoolean() },
                "http" => policy with { Http = p.Value.GetBoolean() },
                _ => throw new InvalidOperationException($"capture_content.spans key {p.Name} has no .NET option"),
            };
        }
        return policy;
    }
}
