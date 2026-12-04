using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ConformanceTests : IDisposable
{
    private const string Conformance = "conformance-v0.4.json";
    private const string TwinFixture = "twin-credits-v0.1.json";
    private const string StructuredFixture = "structured-output-v0.1.json";
    private const string AuditFixture = "audit-normalisation-v0.1.json";

    public ConformanceTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    public static TheoryData<string> CoreScenarios() => Names(Conformance, null, CoreOps.Registry());

    [Theory]
    [MemberData(nameof(CoreScenarios))]
    public async Task Conformance_CoreScenarios(string name)
    {
        var ops = CoreOps.Registry();
        var c = Case(Conformance, null, name, ops);
        await new ScenarioRunner(ops).RunAsync(Conformance, c);
    }

    public static TheoryData<string> TwinCases() => Names(TwinFixture, null, new OpRegistry());

    [Theory]
    [MemberData(nameof(TwinCases))]
    public void TwinCredits_Fixture(string name)
    {
        var c = Case(TwinFixture, null, name, new OpRegistry()).Json;
        var hook = c.GetProperty("hook").EnumerateObject().ToDictionary(p => long.Parse(p.Name, CultureInfo.InvariantCulture), p => p.Value.GetDecimal());
        var recorder = Captured.Configure(o => o.Credits = input => hook.TryGetValue(input.InputTokens, out var v) ? v : null);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var now = RudderStackAI.Clock.GetUtcNow();

        foreach (var r in c.GetProperty("reports").EnumerateArray())
        {
            interaction.RecordCall(new LlmCall
            {
                Provider = "openai",
                Model = "m",
                InputTokens = r.GetProperty("input_tokens").GetInt64(),
                UsageUnknown = r.TryGetProperty("usage_known", out var known) && !known.GetBoolean(),
                Credits = r.TryGetProperty("credits", out var credits) ? credits.GetDouble() : null,
                StartedAt = now,
                EndedAt = now,
                Integration = r.GetProperty("from_span").GetBoolean() ? "tracing" : "openai",
            });
        }
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal(c.GetProperty("input_tokens").GetInt64(), (long)p["total_input_tokens"]!);
        var group = p["usage_breakdown"]![0]!.AsObject();
        if (c.TryGetProperty("credits", out var expected))
        {
            Assert.Equal(expected.GetDouble(), (double)p["total_credits"]!);
            Assert.Equal(expected.GetDouble(), (double)group["credits"]!);
        }
        else
        {
            Assert.False(p.ContainsKey("total_credits"));
            Assert.False(group.ContainsKey("credits"));
        }
    }

    public static TheoryData<string, string> StructuredCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var section in new[] { "cases", "lifecycle_cases", "span_cases" })
        {
            foreach (var name in Names(StructuredFixture, section == "cases" ? null : section, new OpRegistry())) data.Add(section, name);
        }
        return data;
    }

    // Pauses run in process (End with status paused, then the next report); the JSON snapshot round trip is Task 10's.
    [Theory]
    [MemberData(nameof(StructuredCases))]
    public void StructuredOutput_Fixture(string section, string name)
    {
        var c = Case(StructuredFixture, section == "cases" ? null : section, name, new OpRegistry()).Json;
        var suppressed = Flag(c, "suppressed_event");
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.ToolBreakdown = true;
            o.EventRules = new Dictionary<string, ToolEventRule>
            {
                ["Schema"] = new("schema_returned") { When = suppressed ? (_, _) => false : null },
                ["lookup"] = "looked_up",
            };
        });
        var forced = StructuredOutput.ForcedToolName(c.GetProperty("request"));
        var expected = c.GetProperty("expected");
        Assert.Equal(expected.GetProperty("forced_tool").GetString(), forced);
        var tool = c.GetProperty("response_tool");
        var id = tool.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
        var toolName = tool.GetProperty("name").GetString();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        void Result() => interaction.RecordToolResult(new ToolResult
        {
            Id = id,
            Name = c.TryGetProperty("result_name", out var n) ? n.GetString() : null,
            Result = c.TryGetProperty("result", out var r) && r.ValueKind != JsonValueKind.Null ? r.Clone() : null,
        });

        if (Flag(c, "emitted")) interaction.RecordToolCall(new ToolCall { Id = id, Name = toolName, Error = false });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 10, OutputTokens = 5 });
        if (!Flag(c, "no_tool"))
        {
            interaction.RecordToolCall(new ToolCall
            {
                Id = id,
                Name = toolName,
                Arguments = tool.GetProperty("args").Clone(),
                StructuredCandidate = forced is not null && toolName == forced,
            });
        }
        var hasResult = c.TryGetProperty("result", out _) || Flag(c, "empty_result");
        if (hasResult && Flag(c, "result_before_pause")) Result();
        if (Flag(c, "pause")) interaction.End(new EndOptions { Status = "paused" });
        if (hasResult && !Flag(c, "result_before_pause")) Result();
        interaction.End();
        interaction.End();

        var responses = recorder.Named("ai_response_received");
        static long Breakdown(JsonObject p) => p["tool_breakdown"] is JsonArray b ? b.Sum(g => (long)g!["call_count"]!) : 0;
        var final = responses[^1];
        Assert.Equal(expected.GetProperty("tool_call_count").GetInt64(), (long)final["tool_call_count"]!);
        Assert.Equal(expected.GetProperty("tool_call_count").GetInt64(), Breakdown(final));
        Assert.Equal(expected.GetProperty("tool_events").GetInt32(), recorder.Named("schema_returned").Count + recorder.Named("looked_up").Count);
        Assert.Equal(10, responses.Sum(p => (long)p["total_input_tokens"]!));
        if (expected.TryGetProperty("segment_tool_call_counts", out var segments))
        {
            Assert.Equal([.. segments.EnumerateArray().Select(s => s.GetInt64())], responses.Select(p => (long)p["tool_call_count"]!));
            Assert.Equal([.. segments.EnumerateArray().Select(s => s.GetInt64())], responses.Select(Breakdown));
            Assert.Equal(expected.GetProperty("total_tool_call_count").GetInt64(), responses.Sum(p => (long)p["tool_call_count"]!));
        }
    }

    public static TheoryData<string, string> AuditCases()
    {
        var data = new TheoryData<string, string>();
        var fixture = FixtureLoader.Load(AuditFixture);
        foreach (var c in fixture.Section("property_names")) data.Add("property_names", c.Json.GetProperty("input").GetString()!);
        foreach (var c in fixture.Section("canonical_models")) data.Add("canonical_models", c.Json.GetProperty("input").GetString()!);
        foreach (var section in new[] { "calls", "statuses", "claude_turn_edges" })
        {
            foreach (var name in Names(AuditFixture, section, new OpRegistry())) data.Add(section, name);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(AuditCases))]
    public void AuditNormalisation_Fixture(string section, string name)
    {
        switch (section)
        {
            case "property_names":
                PropertyName(FixtureLoader.Load(AuditFixture).Section(section).Single(c => c.Json.GetProperty("input").GetString() == name).Json);
                break;
            case "canonical_models":
                CanonicalModel(FixtureLoader.Load(AuditFixture).Section(section).Single(c => c.Json.GetProperty("input").GetString() == name).Json);
                break;
            case "calls":
                AuditCalls(Case(AuditFixture, section, name, new OpRegistry()).Json);
                break;
            case "statuses":
                Statuses(Case(AuditFixture, section, name, new OpRegistry()).Json);
                break;
            default:
                Case(AuditFixture, section, name, new OpRegistry());
                Assert.Fail($"{section} has no .NET driver: list its cases in tests/conformance-skips.json with a reason");
                break;
        }
    }

    // Capture off drops content keys with one warning per key; capture on still never lets a key spoof an SDK field.
    private static void PropertyName(JsonElement c)
    {
        var key = c.GetProperty("input").GetString()!;
        var expected = c.GetProperty("expected");
        Assert.Equal(expected.GetProperty("normalized").GetString(), ContentProperties.NormalizePropertyKey(key));
        var warnings = new List<string>();
        Warnings.Sink = warnings.Add;
        var off = Captured.Configure();
        for (var n = 0; n < 2; n++)
        {
            RudderStackAI.StartInteraction(new() { UserId = "u" }).End(new EndOptions { ExtraProperties = new Dictionary<string, object?> { [key] = "private" } });
        }
        var content = expected.GetProperty("content").GetBoolean();
        var reserved = expected.GetProperty("reserved").GetBoolean();
        // The content rule only: reservation depends on which SDK fields are set, checked below with them set (Node's split).
        foreach (var p in off.Named("ai_response_received"))
        {
            if (content) Assert.Null(p[key]);
            else if (!reserved) Assert.Equal("private", (string?)p[key]);
        }
        Assert.Equal(content ? 1 : 0, warnings.Count(w => w.Contains($"custom property {key} ", StringComparison.Ordinal)));

        var on = Captured.Configure(o =>
        {
            o.CaptureContent = CaptureContentPolicy.All;
            o.EventRules = new Dictionary<string, ToolEventRule>
            {
                ["search"] = new("searched") { Properties = (_, _) => new Dictionary<string, object?> { [key] = "private" } },
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", AgentVersion = "v1" });
        var tool = c.TryGetProperty("scope", out var scope) && scope.GetString() == "tool";
        if (tool)
        {
            interaction.RecordToolCall(new ToolCall { Id = "t", Name = "search" });
            interaction.RecordToolResult(new ToolResult { Id = "t", Error = false, Result = "ok" });
        }
        interaction.End(new EndOptions { ExtraProperties = new Dictionary<string, object?> { [key] = "private" } });
        var sent = tool ? Assert.Single(on.Named("searched")) : on.Response();
        Assert.Equal(!reserved, (string?)sent[key] == "private");
    }

    // Normalisation never changes what pricing and the credits hook see.
    private static void CanonicalModel(JsonElement c)
    {
        var input = c.GetProperty("input").GetString()!;
        var expected = c.GetProperty("expected").GetString();
        Assert.Equal(expected, ProviderNormalization.CanonicalModel(input));
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.Prices = new Dictionary<string, ModelPrice> { [input] = new(2, 4) };
            o.Credits = call => call.Model == input ? 7 : null;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new LlmCall { Model = input, InputTokens = 1000, OutputTokens = 500 });
        interaction.SetPrimaryModel(input);
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(expected, (string?)p["primary_model"]);
        Assert.Equal(0.004, (double)p["total_cost_usd"]!);
        Assert.Equal(7, (double)p["total_credits"]!);
        Assert.Equal(expected, (string?)p["usage_breakdown"]![0]!["model"]);
        Assert.Equal(expected, (string?)Assert.Single(recorder.Named("ai_llm_response_received"))["model"]);
    }

    private static void AuditCalls(JsonElement c)
    {
        var input = c.GetProperty("input");
        var prices = input.TryGetProperty("prices", out var table)
            ? table.EnumerateObject().ToDictionary(
                p => p.Name,
                p => new ModelPrice(p.Value.GetProperty("input_per_mtok").GetDecimal(), p.Value.GetProperty("output_per_mtok").GetDecimal()))
            : null;
        var credits = input.TryGetProperty("credits", out var byModel) ? byModel.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDecimal()) : null;
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            if (prices is not null) o.Prices = prices;
            o.Credits = call => credits is not null && call.Model is { } m && credits.TryGetValue(m, out var v) ? v : null;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        foreach (var r in input.GetProperty("reports").EnumerateArray())
        {
            interaction.RecordCall(new LlmCall
            {
                Provider = r.TryGetProperty("provider", out var provider) ? provider.GetString() : input.GetProperty("provider").GetString(),
                Model = r.TryGetProperty("model", out var model) ? model.GetString() : null,
                ResponseId = r.TryGetProperty("response_id", out var responseId) ? responseId.GetString() : null,
                InputTokens = r.GetProperty("input_tokens").GetInt64(),
                OutputTokens = r.GetProperty("output_tokens").GetInt64(),
                StartedAt = r.TryGetProperty("started_at", out var start) ? DateTimeOffset.FromUnixTimeMilliseconds(start.GetInt64()) : null,
                EndedAt = r.TryGetProperty("ended_at", out var end) ? DateTimeOffset.FromUnixTimeMilliseconds(end.GetInt64()) : null,
                Integration = r.GetProperty("source").GetString() == "span" ? "tracing" : "anthropic",
            });
        }
        interaction.End();

        var expected = c.GetProperty("expected");
        var p = recorder.Response();
        foreach (var field in expected.EnumerateObject())
        {
            switch (field.Name)
            {
                case "call_events":
                    Assert.Equal(field.Value.GetInt32(), recorder.Named("ai_llm_response_received").Count);
                    break;
                case "groups":
                    Assert.Equal(
                        [.. field.Value.EnumerateArray().Select(g => (g.GetProperty("model").GetString(), g.GetProperty("call_count").GetInt64()))],
                        p["usage_breakdown"]!.AsArray().Select(g => ((string?)g!["model"], (long)g["call_count"]!)));
                    break;
                default:
                    Assert.True(JsonNode.DeepEquals(JsonNode.Parse(field.Value.GetRawText()), p[field.Name]), $"{field.Name}: {p[field.Name]?.ToJsonString()}");
                    break;
            }
        }
    }

    private static void Statuses(JsonElement c)
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        foreach (var step in c.GetProperty("input").EnumerateArray())
        {
            var status = step.TryGetProperty("status", out var s) ? s.GetString() : null;
            var errorType = step.TryGetProperty("error_type", out var e) ? e.GetString() : null;
            switch (step.GetProperty("op").GetString())
            {
                case "call":
                    interaction.RecordCall(new LlmCall
                    {
                        Model = "m",
                        ErrorType = errorType,
                        FinishReason = step.TryGetProperty("finish_reason", out var f) ? f.GetString() : null,
                    });
                    break;
                case "end":
                    interaction.End(new EndOptions { Status = status, ErrorType = errorType });
                    break;
                default:
                    interaction.HintOutcome(status!, errorType);
                    break;
            }
        }
        interaction.End();

        var p = recorder.Response();
        var expected = c.GetProperty("expected");
        Assert.Equal(expected.GetProperty("response_status").GetString(), (string?)p["response_status"]);
        Assert.Equal(expected.TryGetProperty("error_type", out var type) ? type.GetString() : null, (string?)p["error_type"]);
    }

    // Every case name of a section (null: the main array); throws when the skip list leaves none to run.
    private static TheoryData<string> Names(string fixture, string? section, OpRegistry ops)
    {
        var loaded = FixtureLoader.Load(fixture);
        var cases = section is null ? loaded.Cases : loaded.Section(section);
        if (section is null && !cases.Any(c => Applicability.Check(fixture, c, ops) is null))
        {
            throw new InvalidOperationException($"{fixture}: no case runs on .NET");
        }
        return [.. cases.Select(c => c.Name)];
    }

    private static FixtureCase Case(string fixture, string? section, string name, OpRegistry ops)
    {
        var loaded = FixtureLoader.Load(fixture);
        var c = (section is null ? loaded.Cases : loaded.Section(section)).Single(x => x.Name == name);
        if (Applicability.Check(fixture, c, ops, section: section) is { } skip) Assert.Skip(skip.Reason);
        return c;
    }

    private static bool Flag(JsonElement c, string key) => c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
}
