using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class PauseResumeTests : IDisposable
{
    private const string Segments = "pause-segments-v0.1.json";
    private const string Snapshot = "pause-snapshot-v0.1.json";
    private const string PendingUsage = "pause-pending-usage-v0.1.json";
    private static readonly JsonDocumentOptions Deep = new() { MaxDepth = 256 };
    private readonly List<string> warnings = [];
    private readonly ConcurrentQueue<ErrorInfo> errors = new();

    public PauseResumeTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public void Restore_FailedPendingCallKeepsItsRegisteredCostWithOptionOff()
    {
        var recorder = Configure(o => o.PreferRegisteredPrices = true);
        RudderStackAI.RegisterPrice("m", new ModelPrice(7, 0));
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        recorder.OnNext("ai_response_received", () => interaction.RecordCall(new()
        {
            Provider = "openai",
            Model = "m",
            InputTokens = 1000,
            ErrorType = "api_error",
            CostUsd = 0.5,
        }));
        var snapshot = Portable(interaction.Pause());
        RudderStackAI.Configure(o => o.PreferRegisteredPrices = false);
        Restore(snapshot).End();

        var response = Last(recorder);
        Assert.Equal(0.007, (double?)response["total_cost_usd"]);
        Assert.Equal("registered", (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        Assert.Equal(0.007, (double?)entry["cost_usd"]);
        Assert.Equal("registered", (string?)entry["cost_source"]);
    }

    [Fact]
    public void Restore_ExplicitPendingCostCanBeRepricedAfterTwinMerge()
    {
        var recorder = Configure(o => o.PreferRegisteredPrices = true);
        RudderStackAI.RegisterPrice("m", new ModelPrice(7, 0));
        var restored = ReviewPending(recorder, "json", interaction => interaction.RecordCall(new()
        {
            Provider = "openai",
            Model = "m",
            Integration = "tracing",
            ResponseId = "twin",
            UsageUnknown = true,
            CostUsd = 0.5,
        }));
        restored.RecordCall(new()
        {
            Provider = "openai",
            Model = "m",
            Integration = "openai",
            ResponseId = "twin",
            InputTokens = 1000,
            ErrorType = "api_error",
        });
        restored.End();

        var response = Last(recorder);
        Assert.Equal(0.007, (double?)response["total_cost_usd"]);
        Assert.Equal("registered", (string?)response["total_cost_source"]);
        var entry = Assert.Single(response["usage_breakdown"]!.AsArray())!;
        Assert.Equal(0.007, (double?)entry["cost_usd"]);
        Assert.Equal("registered", (string?)entry["cost_source"]);
    }

    // Shared fixtures

    public static TheoryData<string> SegmentCases() => [.. FixtureLoader.Load(Segments).Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(SegmentCases))]
    public async Task PauseSegments_Fixture(string name)
    {
        var ops = CoreOps.Registry();
        var c = FixtureLoader.Load(Segments).Cases.First(x => x.Name == name);
        if (Applicability.Check(Segments, c, ops) is { } skip) Assert.Skip(skip.Reason);
        await new ScenarioRunner(ops).RunAsync(Segments, c);
    }

    // The case lists sdks ["python", "go"]: .NET pricing hooks also run on other threads, so it applies here too.
    // Task 18's spec PR adds dotnet to the case's sdks; delete this test then.
    [Fact]
    public async Task PauseSegments_PricingWaitBound_RunsForDotnet()
    {
        var c = FixtureLoader.Load(Segments).Cases.Single(x => x.Name.StartsWith("pricing wait bound", StringComparison.Ordinal));
        Assert.DoesNotContain("dotnet", c.Sdks!);
        await new ScenarioRunner(CoreOps.Registry()).RunAsync(Segments, c);
    }

    [Fact]
    public void PauseSnapshot_Fixture()
    {
        var fixture = Fixture(Snapshot);
        var seen = fixture["seen_response_ids"]!.AsArray();
        var recorder = Configure();
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        foreach (var pair in fixture["calls"]!.AsArray())
        {
            i.RecordCall(new LlmCall { Provider = (string)pair![0]!, Model = "m", InputTokens = 10, ResponseId = (string)pair[1]! });
        }
        var paused = i.Pause();
        Assert.True(JsonNode.DeepEquals(seen, Portable(paused)["seen_response_ids"]));

        var resumed = Restore(Portable(paused));
        Assert.True(JsonNode.DeepEquals(seen, Portable(resumed.Pause())["seen_response_ids"]));
        Assert.Equal(2, recorder.Named("ai_response_received").Count);
    }

    [Fact]
    public void PauseSnapshot_SpanExtension_JoinsPendingCallWithoutReplay()
    {
        var extension = Fixture(Snapshot)["sdk_span_snapshot"]!.AsObject();
        var pending = Fixture(PendingUsage)["snapshot"]!.AsObject();
        var call = (JsonObject)pending["pending_calls"]![0]!;
        foreach (var (key, value) in extension["pending_calls"]![0]!.AsObject()) call[key] = value!.DeepClone();
        pending["sdk_trace_id"] = extension["sdk_trace_id"]!.DeepClone();
        pending["pending_tools"] = new JsonArray();
        var recorder = Configure(o =>
        {
            o.EmitSpans = true;
            o.EmitLlmCalls = true;
        });

        Restore(pending).End();

        Assert.Equal(extension["expected_replayed_spans"]!.GetValue<int>(), recorder.Named("ai_otel_span").Count);
        Assert.Equal((string)extension["pending_calls"]![0]!["span_id"]!, (string)Assert.Single(recorder.Named("ai_llm_response_received"))["span_id"]!);
    }

    public static TheoryData<string> PendingUsageCases()
    {
        var root = Fixture(PendingUsage);
        var cases = new TheoryData<string> { "snapshot/priced", "snapshot/unpriced", "explicit_credits", "legacy_failed_credits" };
        var cross = root["cross_sdk"]!;
        var n = 0;
        foreach (var entry in cross["snapshots"]!.AsArray())
        {
            foreach (var order in new[] { "forward", "reverse" }) cases.Add($"cross_sdk/{n}/{entry!["written_by"]}/{order}");
            n++;
        }
        for (var a = 0; a < cross["aggregate_report_order"]!["snapshots"]!.AsArray().Count; a++) cases.Add($"aggregate_report_order/{a}");
        foreach (var v in cross["validation"]!.AsArray()) cases.Add($"validation/{v!["name"]}");
        n = 0;
        foreach (var entry in cross["roundtrip"]!["snapshots"]!.AsArray()) cases.Add($"roundtrip/{n++}/{entry!["written_by"]}");
        foreach (var mode in new[] { "segment", "in-process", "json" }) cases.Add($"aggregate_twin_metadata/{mode}");
        n = 0;
        foreach (var entry in root["fractional_timing"]!["snapshots"]!.AsArray()) cases.Add($"fractional_timing/{n++}/{entry!["written_by"]}");
        return cases;
    }

    [Theory]
    [MemberData(nameof(PendingUsageCases))]
    public void PausePendingUsage_Fixture(string key)
    {
        var root = Fixture(PendingUsage);
        var parts = key.Split('/');
        switch (parts[0])
        {
            case "snapshot":
                SharedSnapshot(root, unpriced: parts[1] == "unpriced");
                break;
            case "explicit_credits":
                ExplicitCredits(root["explicit_credits"]!.AsObject());
                break;
            case "legacy_failed_credits":
                LegacyFailedCredits(root["legacy_failed_credits"]!.AsObject());
                break;
            case "cross_sdk":
                CrossSdk(root["cross_sdk"]!.AsObject(), int.Parse(parts[1], CultureInfo.InvariantCulture), parts[3] == "reverse");
                break;
            case "aggregate_report_order":
                AggregateReportOrder(root["cross_sdk"]!["aggregate_report_order"]!.AsObject(), int.Parse(parts[1], CultureInfo.InvariantCulture));
                break;
            case "validation":
                Validation(root["cross_sdk"]!["validation"]!.AsArray().Single(v => (string)v!["name"]! == parts[1])!.AsObject());
                break;
            case "roundtrip":
                Roundtrip(root["cross_sdk"]!["roundtrip"]!.AsObject(), int.Parse(parts[1], CultureInfo.InvariantCulture));
                break;
            case "aggregate_twin_metadata":
                AggregateTwinMetadata(root["aggregate_twin_metadata"]!.AsObject(), parts[1]);
                break;
            case "fractional_timing":
                FractionalTiming(root["fractional_timing"]!.AsObject(), int.Parse(parts[1], CultureInfo.InvariantCulture));
                break;
            default:
                throw new InvalidOperationException(key);
        }
    }

    private void SharedSnapshot(JsonNode root, bool unpriced)
    {
        var snapshot = root["snapshot"]!.AsObject();
        var expected = root["expected"]!.AsObject();
        if (unpriced)
        {
            snapshot["pending_calls"]![0]!["unpriced"] = true;
            expected.Remove("total_cost_usd");
            expected.Remove("total_cost_source");
        }
        var ruleRuns = 0;
        var recorder = Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.ToolBreakdown = true;
            o.EventRules = new Dictionary<string, ToolEventRule>
            {
                ["late-tool"] = new("Late")
                {
                    When = (_, _) =>
                    {
                        ruleRuns++;
                        return true;
                    },
                    Properties = (_, _) =>
                    {
                        ruleRuns++;
                        return null;
                    },
                },
                ["overflow-tool"] = "Overflow",
            };
        });

        var i = Restore(snapshot);
        Assert.Empty(recorder.Tracks);
        Assert.False(i.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 10, OutputTokens = 2, ResponseId = "late" }));
        i.End();

        AssertMatches(expected, Last(recorder));
        var late = Assert.Single(recorder.Named("Late"));
        Assert.Equal("list", (string)late["result_kind"]!);
        Assert.Equal(42, (long)late["result_size_bytes"]!);
        Assert.Empty(recorder.Named("Overflow"));
        Assert.Equal(0, ruleRuns);
        if (unpriced) Assert.False(Last(recorder).ContainsKey("total_cost_usd"));
        Assert.Empty(recorder.Named("ai_llm_response_received"));
    }

    [Theory]
    [InlineData(false, "default", "default")]
    [InlineData(true, "reported", "reported")]
    [InlineData(true, "default", "default")]
    [InlineData(false, null, "registered")]
    [InlineData(false, "unknown", "registered")]
    [InlineData(true, null, "reported")]
    [InlineData(true, "unknown", "reported")]
    public void Pause_PendingCostSource_RoundTripsOrUsesLegacyFallback(bool reported, string? stored, string expected)
    {
        using var defaults = JsonDocument.Parse("""[{"provider":"openai","model":"m","input_per_mtok":2,"output_per_mtok":3}]""");
        PriceRegistry.SetDefaultPrices(defaults.RootElement);
        var recorder = Configure(o => o.EmitLlmCalls = true);
        var original = RudderStackAI.StartInteraction(new() { UserId = "u" });
        recorder.OnNext("ai_response_received", () => original.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputTokens = 1000,
            CostUsd = reported ? 0.5 : null,
        }));
        var snapshot = Portable(original.Pause());
        var pending = snapshot["pending_calls"]![0]!.AsObject();
        Assert.Equal(reported ? "reported" : "default", (string?)pending["cost_source"]);
        Assert.Equal(reported, (bool?)pending["cost_explicit"]);
        if (stored is null) pending.Remove("cost_source");
        else pending["cost_source"] = stored;

        PriceRegistry.SetDefaultPrices(default(JsonElement));
        Restore(snapshot).End();

        var response = Last(recorder);
        Assert.Equal(expected, (string?)response["total_cost_source"]);
        Assert.Equal(expected, (string?)response["usage_breakdown"]![0]!["cost_source"]);
        Assert.Equal(reported ? 0.5 : 0.002, (double?)response["total_cost_usd"]);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("json")]
    public void Pause_PendingTwinRetainsUsageTierWhenByokRepeatReprices(string mode)
    {
        var priced = new List<CreditsInput>();
        var recorder = Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.Credits = input =>
            {
                priced.Add(input);
                return input.InputTokens * (input.ServiceTier == "fast" ? 2 : 1);
            };
        });
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall { Provider = "openai", Model = "m", ResponseId = "twin", Integration = "tracing", ServiceTier = "priority", InputTokens = 10, StartedAt = now, EndedAt = now };
        var wrapper = span with { Integration = "openai", ServiceTier = "default", InputTokens = 100 };
        var resumed = ReviewPending(recorder, mode, interaction =>
        {
            interaction.RecordCall(span);
            interaction.RecordCall(wrapper);
        });

        resumed.RecordCall(wrapper with { Byok = true });
        resumed.End();

        var response = Last(recorder);
        Assert.Equal(1, (long?)response["llm_call_count"]);
        Assert.Equal(100, (double?)response["total_credits"]);
        Assert.Equal(100, priced[^1].InputTokens);
        Assert.Equal("standard", priced[^1].ServiceTier);
        Assert.True(priced[^1].Byok);
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(100, (double?)call["credits"]);
        Assert.Equal("standard", (string?)call["service_tier"]);
        Assert.Equal("standard", (string?)Assert.Single(response["usage_breakdown"]!.AsArray())!["service_tier"]);
    }

    private void ExplicitCredits(JsonObject fixture)
    {
        var hook = fixture["hook_credits"]!.GetValue<decimal>();
        var recorder = Configure(o => o.Credits = _ => hook);
        var i = Restore(fixture["snapshot"]!);
        var s = fixture["span"]!;
        i.RecordCall(new LlmCall
        {
            Integration = "tracing",
            Provider = (string)s["provider"]!,
            Model = (string)s["model"]!,
            ResponseId = (string)s["response_id"]!,
            CallCount = (int)s["call_count"]!,
            InputTokens = (long)s["input_tokens"]!,
            OutputTokens = (long)s["output_tokens"]!,
        });
        i.End();
        AssertMatches(fixture["expected"], Last(recorder));
    }

    private void LegacyFailedCredits(JsonObject fixture)
    {
        foreach (var error in fixture["error_types"]!.AsArray().Select(e => (string)e!))
        {
            foreach (var field in new[] { "agent", "purpose", "fallback", "byok" })
            {
                foreach (var explicitCredits in new bool?[] { null, true, false })
                {
                    RudderStackAI.ResetForTests();
                    var recorder = Configure(o =>
                    {
                        o.EmitLlmCalls = true;
                        o.Credits = _ => throw new InvalidOperationException("failed call priced");
                        o.OnError = (_, _) => { };
                    });
                    var snapshot = (JsonObject)fixture["snapshot"]!.DeepClone();
                    var pending = (JsonObject)snapshot["pending_calls"]![0]!;
                    pending["error_type"] = error;
                    if (explicitCredits is { } flag) pending["credits_explicit"] = flag;
                    var i = Restore(snapshot);
                    i.RecordCall(new LlmCall
                    {
                        Provider = "openai",
                        Model = "gpt-4o",
                        InputTokens = 10,
                        OutputTokens = 2,
                        Integration = "openai",
                        StartedAt = Ms(100),
                        EndedAt = Ms(110),
                        ResponseId = "legacy",
                        AgentName = field == "agent" ? "answer" : null,
                        CallPurpose = field == "purpose" ? "answer" : null,
                        FallbackUsed = field == "fallback" ? true : null,
                        Byok = field == "byok" ? true : null,
                    });
                    i.End();
                    var call = recorder.Named("ai_llm_response_received")[0];
                    if (explicitCredits == false)
                    {
                        Assert.False(Last(recorder).ContainsKey("total_credits"), $"{error} {field}");
                        Assert.False(call.ContainsKey("credits"), $"{error} {field}");
                    }
                    else
                    {
                        AssertMatches(fixture["expected"], Last(recorder));
                        Assert.Equal(7, (double)call["credits"]!);
                        Assert.Equal(error, (string)call["error_type"]!);
                    }
                }
            }
        }
    }

    private void CrossSdk(JsonObject cross, int index, bool reverse)
    {
        var recorder = Configure(o => o.EmitLlmCalls = true);
        var i = Restore(cross["snapshots"]![index]!["snapshot"]!);
        var reports = cross["reports"]!.AsArray().Select(r => r!.AsObject()).ToList();
        if (reverse) reports.Reverse();
        foreach (var r in reports)
        {
            i.RecordCall(new LlmCall
            {
                Provider = (string)r["provider"]!,
                Model = (string)r["model"]!,
                Integration = (string)r["source"]! == "span" ? "tracing" : "openai",
                InputTokens = (long)r["input_tokens"]!,
                OutputTokens = (long)r["output_tokens"]!,
                StartedAt = Ms((double)r["started_ms"]!),
                EndedAt = Ms((double)r["ended_ms"]!),
            });
        }
        i.End();
        var expected = cross["expected"]!;
        AssertMatches(expected["response"], Last(recorder));
        var calls = recorder.Named("ai_llm_response_received");
        var wanted = expected["call_events"]!.AsArray();
        Assert.Equal(wanted.Count, calls.Count);
        for (var n = 0; n < wanted.Count; n++) AssertMatches(wanted[n], calls[n]);
    }

    private void AggregateReportOrder(JsonObject fixture, int index)
    {
        var recorder = Configure(o => o.EmitLlmCalls = true);
        var i = Restore(fixture["snapshots"]![index]!["snapshot"]!);
        i.RecordCall(new LlmCall { Provider = "openai", Model = "gpt-4.1", Integration = "openai", ResponseId = "second", InputTokens = 10, StartedAt = Ms(200), EndedAt = Ms(210) });
        i.RecordCall(new LlmCall { Provider = "openai", Model = "gpt-4o-mini", Integration = "openai", ResponseId = "third", InputTokens = 20, StartedAt = Ms(300), EndedAt = Ms(310) });
        i.End();
        AssertMatches(fixture["expected"], Assert.Single(recorder.Named("ai_response_received")));
    }

    private void Validation(JsonObject fixture)
    {
        var recorder = Configure();
        var json = fixture["snapshot"]!.ToJsonString();
        var kept = (bool)fixture["expected"]!["kept_id"]!;
        Assert.Equal(kept, PausedInteraction.TryParse(json, out _, out _));
        var i = RudderStackAI.StartInteraction(new() { UserId = "u", Resume = PausedInteraction.ParseOrWarn(json) });
        Assert.Equal(kept, i.Id == (string)fixture["snapshot"]!["interaction_id"]!);
        if (!kept) Assert.Single(warnings, w => w.Contains("not a paused interaction snapshot", StringComparison.Ordinal));
        i.End();
        AssertMatches(fixture["expected"]!["response"], Last(recorder));
    }

    private void Roundtrip(JsonObject roundtrip, int index)
    {
        var recorder = Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.ToolBreakdown = true;
        });
        var snapshot = roundtrip["snapshots"]![index]!["snapshot"]!;
        var i = Restore(snapshot);
        Assert.Equal((string)snapshot["interaction_id"]!, i.Id);
        i.End();
        i.End();
        var response = Assert.Single(recorder.Named("ai_response_received"));
        AssertMatches(roundtrip["expected"]!["response"], response);
        foreach (var absent in roundtrip["expected"]!["absent_response_fields"]!.AsArray()) Assert.False(response.ContainsKey((string)absent!), (string)absent!);
    }

    private static void AggregateTwinMetadata(JsonObject fixture, string mode)
    {
        foreach (var spanFirst in new[] { false, true })
        {
            foreach (var field in new[] { "agent", "purpose", "fallback", "byok" })
            {
                RudderStackAI.ResetForTests();
                var perCall = fixture["credits_per_call"]!.GetValue<decimal>();
                var hooked = new HookedRecorder();
                RudderStackAI.Configure(o =>
                {
                    o.Analytics = hooked;
                    o.EmitLlmCalls = true;
                    o.Credits = c => c.CallCount * (Matches(c, field) ? perCall : 1);
                });
                var w = Wrapper with
                {
                    InputTokens = (long)fixture["input_tokens"]!,
                    CostUsd = (double)fixture["cost_usd"]!,
                    AgentName = field == "agent" ? "answer" : null,
                    CallPurpose = field == "purpose" ? "answer" : null,
                    FallbackUsed = field == "fallback" ? true : null,
                    Byok = field == "byok" ? true : null,
                };
                var s = Wrapper with { Integration = "tracing", UsageUnknown = true, InputTokens = 0, CallCount = (int)fixture["call_count"]!, ResponseId = null };
                var i = ReviewPending(hooked, mode, x => x.RecordCall(spanFirst ? s : w));
                i.RecordCall(spanFirst ? w : s);
                i.End();
                var segments = Props(hooked.Tracks, "ai_response_received");
                AssertMatches(fixture["expected"], segments[^1]);
                Assert.Equal(21, segments.Sum(p => p.ContainsKey("total_credits") ? (double)p["total_credits"]! : 0));
            }
        }
    }

    private static bool Matches(CreditsInput c, string field) => field switch
    {
        "agent" => c.AgentName == "answer",
        "purpose" => c.CallPurpose == "answer",
        "fallback" => c.FallbackUsed == true,
        _ => c.Byok == true,
    };

    private void FractionalTiming(JsonObject fixture, int index)
    {
        var recorder = Configure(o => o.EmitLlmCalls = true);
        Restore(fixture["snapshots"]![index]!["snapshot"]!).End();
        AssertMatches(fixture["expected"]!["response"], Last(recorder));
        var calls = recorder.Named("ai_llm_response_received");
        var wanted = fixture["expected"]!["call_events"]!.AsArray();
        Assert.Equal(wanted.Count, calls.Count);
        for (var n = 0; n < wanted.Count; n++) AssertMatches(wanted[n], calls[n]);
    }

    // Pausing from SDK callbacks

    [Fact]
    public void Pause_FromCallback_Refused()
    {
        var hooked = new HookedRecorder();
        Configure(hooked, o => o.EmitLlmCalls = true);
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var inside = (PausedInteraction?)new PausedInteraction([]);
        hooked.OnNext("ai_llm_response_received", () => inside = i.Pause());

        i.RecordCall(Wrapper);

        Assert.Null(inside);
        Assert.False(i.IsPaused);
        Assert.Equal(new ErrorInfo(ErrorKind.PauseRefused, "pause", "in_callback"), Assert.Single(errors));
        i.End();
        Assert.Equal("success", (string)Last(hooked.Tracks)["response_status"]!);
    }

    [Theory]
    [InlineData("credits")]
    [InlineData("track")]
    [InlineData("redact_hook")]
    [InlineData("rule_when")]
    [InlineData("rule_properties")]
    public void Pause_FromEachCallbackKind_RefusedWithInCallback(string kind)
    {
        // The app content-serializer callback kind has no .NET API before the serializer descriptors of Task 18.
        var hooked = new HookedRecorder();
        Interaction? i = null;
        var tried = 0;
        var result = (PausedInteraction?)new PausedInteraction([]);
        void Try()
        {
            tried++;
            result = i!.Pause();
        }
        Configure(hooked, o =>
        {
            o.EmitLlmCalls = kind != "credits";
            o.CaptureContent = CaptureContentPolicy.FromBoolean(true);
            if (kind == "credits") o.Credits = _ => { Try(); return 1; };
            if (kind == "redact_hook")
            {
                o.RedactHook = text =>
                {
                    if (tried == 0) Try();
                    return text;
                };
            }
            if (kind is "rule_when" or "rule_properties")
            {
                o.EventRules = new Dictionary<string, ToolEventRule>
                {
                    ["lookup"] = new("looked_up")
                    {
                        When = kind == "rule_when" ? (_, _) => { Try(); return true; }
                        : null,
                        Properties = kind == "rule_properties" ? (_, _) => { Try(); return null; }
                        : null,
                    },
                };
            }
        });
        i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        if (kind == "track") hooked.OnNext("ai_llm_response_received", Try);

        i.RecordCall(Wrapper with { OutputText = "hello" });
        if (kind is "rule_when" or "rule_properties")
        {
            i.RecordToolCall(new ToolCall { Id = "t", Name = "lookup", Error = false, Result = "x" });
        }
        i.End();

        Assert.True(tried > 0, kind);
        Assert.Null(result);
        Assert.False(i.IsPaused);
        Assert.Contains(errors, e => e == new ErrorInfo(ErrorKind.PauseRefused, "pause", "in_callback"));
    }

    [Fact]
    public void Pause_FromOnErrorHook_Allowed()
    {
        PausedInteraction? snapshot = null;
        Interaction? i = null;
        Configure(null, o =>
        {
            o.EventRules = new Dictionary<string, ToolEventRule>
            {
                ["lookup"] = new("looked_up") { When = (_, _) => throw new InvalidOperationException("rule failed") },
            };
            o.OnError = (_, info) =>
            {
                errors.Enqueue(info);
                snapshot ??= i!.Pause();
            };
        });
        i = RudderStackAI.StartInteraction(new() { UserId = "u" });

        i.RecordToolCall(new ToolCall { Id = "t", Name = "lookup", Error = false, Result = "x" });

        Assert.True(snapshot is not null, string.Join(";", errors));
        Assert.True(i.IsPaused);
        Assert.Equal(ErrorKind.UserCallback, errors.First().Kind);
    }

    [Fact]
    public void Pause_FromOtherInteractionsCallback_Allowed()
    {
        Interaction? other = null;
        PausedInteraction? snapshot = null;
        Configure(null, o => o.Credits = _ =>
        {
            snapshot ??= other!.Pause();
            return 1;
        });
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        other = RudderStackAI.StartInteraction(new() { UserId = "u" });

        i.RecordCall(Wrapper);

        Assert.NotNull(snapshot);
        Assert.True(other.IsPaused);
        Assert.False(i.IsPaused);
        Assert.Empty(errors);
    }

    // Pricing in flight

    [Fact]
    public async Task Pause_PricingInFlight_WaitsThenPauses()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var recorder = Configure(null, o =>
        {
            o.Credits = _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return 5;
            };
        });
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var worker = Task.Run(() => i.RecordCall(Wrapper));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        var pause = Task.Run(() => i.Pause());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(pause.IsCompleted, "the pause must wait for pricing");
        release.Set();

        Assert.NotNull(await pause.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await worker;
        Assert.Equal(5, (double)Assert.Single(recorder.Named("ai_response_received"))["total_credits"]!);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Pause_DuringTwinPricing_DoesNotSplitTheCall()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var hookCosts = new List<double>();
        var recorder = Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.Credits = input =>
            {
                var cost = input.CostUsd ?? 0;
                hookCosts.Add(cost);
                if (hookCosts.Count == 2)
                {
                    entered.SetResult();
                    release.Wait(timeout + timeout, cancellation);
                }
                return 100 * (decimal)cost;
            };
        });
        RudderStackAI.RegisterPrice("twin-model", new ModelPrice(1, 0));
        InteractionRegistry.PricingWait = TimeSpan.FromMilliseconds(100);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall
        {
            Provider = "openai",
            Model = "twin-model",
            ResponseId = "twin",
            InputTokens = 1_000_000,
            Integration = "tracing",
            CostUsd = 0.50,
            StartedAt = now,
            EndedAt = now,
        };
        Assert.True(interaction.RecordCall(span));
        var wrapper = Task.Run(() => interaction.RecordCall(span with { Integration = "openai", CostUsd = null }), cancellation);
        try
        {
            await entered.Task.WaitAsync(timeout, cancellation);
            Assert.Null(await Task.Run(() => interaction.Pause(), cancellation).WaitAsync(timeout, cancellation));
            Assert.False(interaction.IsPaused);
            Assert.Empty(recorder.Named("ai_response_received"));
            Assert.Equal(new ErrorInfo(ErrorKind.PauseRefused, "pause", "pricing_in_flight"), Assert.Single(errors));
        }
        finally
        {
            release.Set();
            await wrapper.WaitAsync(timeout, cancellation);
        }

        Assert.True(await wrapper);
        Assert.NotNull(await Task.Run(() => interaction.Pause(), cancellation).WaitAsync(timeout, cancellation));
        var response = Assert.Single(recorder.Named("ai_response_received"));
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(1, (long?)response["llm_call_count"]);
        Assert.Equal((double?)call["cost_usd"], (double?)response["total_cost_usd"]);
        Assert.Equal(100 * hookCosts[1], (double?)call["credits"]);
        Assert.Equal((double?)call["credits"], (double?)response["total_credits"]);
    }

    [Fact]
    public async Task Pause_PricingPastFiveSeconds_RefusedPricingInFlight()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), InteractionRegistry.PricingWait);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var recorder = Configure(null, o =>
        {
            o.EmitLlmCalls = true;
            o.Credits = _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return 5;
            };
        });
        InteractionRegistry.PricingWait = TimeSpan.FromMilliseconds(100);
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var worker = Task.Run(() => i.RecordCall(Wrapper));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        var snapshot = await Task.Run(() => i.Pause());

        Assert.Null(snapshot);
        Assert.False(i.IsPaused);
        Assert.Equal(new ErrorInfo(ErrorKind.PauseRefused, "pause", "pricing_in_flight"), Assert.Single(errors));
        release.Set();
        await worker;
        // Late credits land in the still open segment.
        i.End();
        Assert.Equal(5, (double)Last(recorder)["total_credits"]!);
    }

    [Fact]
    public async Task Pause_OnSynchronizationContextThread_RefusesImmediately()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Configure(null, o =>
        {
            o.Credits = _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return 1;
            };
        });
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var worker = Task.Run(() => i.RecordCall(Wrapper));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        var (snapshot, elapsed) = await Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            try
            {
                var watch = Stopwatch.StartNew();
                return (i.Pause(), watch.Elapsed);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        });

        Assert.Null(snapshot);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"refused after {elapsed}; the default bound is 5 s");
        Assert.Equal("pricing_in_flight", Assert.Single(errors).Reason);
        release.Set();
        await worker;
        i.End();
    }

    // Snapshot JSON

    [Fact]
    public void Resume_LiveContextFailingAtAnEntry_KeepsTheRunAndTheEntriesBefore()
    {
        var recorder = Configure();
        var paused = RudderStackAI.StartInteraction(new() { UserId = "u", Context = new Dictionary<string, object?> { ["stored"] = "s" } }).Pause()!;
        var live = new FailsAfter(new() { ["a"] = 1, ["b"] = 2 });
        var restored = RudderStackAI.StartInteraction(new() { Resume = paused, Context = live });
        restored.End();

        var end = Assert.Single(recorder.Tracks, t => (string?)t["event"] == "ai_response_received" && (string?)t["properties"]!["response_status"] == "success");
        var context = (JsonObject)end["context"]!;
        Assert.Equal(1, (long)context["a"]!);
        Assert.Equal(2, (long)context["b"]!);
    }

    [Fact]
    public void Snapshot_RoundTripJson()
    {
        var recorder = Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.ToolBreakdown = true;
            o.EventRules = new Dictionary<string, ToolEventRule> { ["lookup"] = "looked_up" };
        });
        var i = RudderStackAI.StartInteraction(new() { UserId = "u", ConversationId = "c", Feature = "f", Context = new Dictionary<string, object?> { ["app"] = "demo" } });
        i.RecordCall(Wrapper);
        i.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup" });
        var paused = i.Pause(new PauseOptions { Reason = "approval" })!;

        var json = paused.ToJson();
        Assert.True(PausedInteraction.TryParse(json, out var parsed, out var error), error);
        Assert.Null(error);
        Assert.Equal(json, parsed!.ToJson());
        Assert.Equal(i.Id, parsed.InteractionId);

        var restored = RudderStackAI.StartInteraction(new() { Resume = parsed });
        Assert.Equal(i.Id, restored.Id);
        Assert.False(restored.IsPaused);
        restored.RecordToolResult(new ToolResult { Id = "t1", Error = false });
        restored.End();

        var final = Last(recorder);
        Assert.Equal("success", (string)final["response_status"]!);
        Assert.Equal(1, (long)final["pause_count"]!);
        Assert.Equal(0, (long)final["llm_call_count"]!);
        Assert.Equal(1, (long)final["tool_call_count"]!);
        Assert.Single(recorder.Named("looked_up"));
        Assert.Equal("demo", (string)((JsonObject)Assert.Single(recorder.Tracks, t => (string?)t["event"] == "looked_up")["context"]!)["app"]!);

        Assert.False(PausedInteraction.TryParse("{not json", out var none, out var why));
        Assert.Null(none);
        Assert.False(string.IsNullOrEmpty(why));
        Assert.False(PausedInteraction.TryParse("[]", out _, out _));
    }

    [Fact]
    public void Resumed_Interaction_RunsUnderItsSavedScope()
    {
        Configure();
        var original = RudderStackAI.StartInteraction(new()
        {
            UserId = "saved-user",
            AnonymousId = "saved-anon",
            ConversationId = "saved-conversation",
            Feature = "saved-feature",
        });
        var snapshot = original.Pause();
        Assert.NotNull(snapshot);

        // The restoring request belongs to someone else: its ambient context must not leak into the run.
        var restored = RudderStackAI.StartInteraction(new() { Resume = snapshot, UserId = "other-user", ConversationId = "other-conversation" });
        using (RudderStackAI.UseContext(new AIContextValues { UserId = "caller", ConversationId = "caller-conversation", Feature = "caller-feature" }))
        {
            using (restored.Activate())
            {
                var scope = RudderStackAI.CurrentContext;
                Assert.Equal("saved-user", scope?.UserId);
                Assert.Equal("saved-anon", scope?.AnonymousId);
                Assert.Equal("saved-conversation", scope?.ConversationId);
                Assert.Equal("saved-feature", scope?.Feature);
            }
            Assert.Equal("caller", RudderStackAI.CurrentContext?.UserId);
        }

        // A fresh run keeps the caller's context.
        var fresh = RudderStackAI.StartInteraction(new() { UserId = "fresh-user" });
        using (RudderStackAI.UseContext(new AIContextValues { UserId = "caller", ConversationId = "caller-conversation" }))
        using (fresh.Activate())
        {
            Assert.Equal("caller", RudderStackAI.CurrentContext?.UserId);
            Assert.Equal("caller-conversation", RudderStackAI.CurrentContext?.ConversationId);
        }
        restored.End();
        fresh.End();
    }

    private sealed class Unserializable
    {
        public string Boom { get => throw new InvalidOperationException(field); } = "getter failed";
    }

    private static readonly Dictionary<string, string> SessionCookies = new() { ["rl_session"] = "{\"id\":1700000000000}" };

    [Fact]
    public void Snapshot_SessionId_WrittenUnlessContextHidesIt()
    {
        Configure();
        var visible = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u" });
        Assert.Equal(1700000000000, (long)Portable(visible.Pause())["session_id"]!);

        // A value that cannot be read is left out of events alone: the cookie session still goes out, so it stays in.
        var other = RudderStackAI.StartInteraction(new()
        {
            Cookies = SessionCookies,
            IdentityFromCookies = true,
            UserId = "u",
            Context = new Dictionary<string, object?> { ["tricky"] = new Unserializable() },
        });
        Assert.Equal(1700000000000, (long)Portable(other.Pause())["session_id"]!);

        // The app's own sessionId that no JSON form keeps hides the cookie session (Node sessionHidden): a restore must
        // not re-inject it.
        Action unrepresentable = () => { };
        var hidden = RudderStackAI.StartInteraction(new()
        {
            Cookies = SessionCookies,
            IdentityFromCookies = true,
            UserId = "u",
            Context = new Dictionary<string, object?> { ["sessionId"] = unrepresentable },
        });
        var snapshot = Portable(hidden.Pause());
        Assert.False(snapshot.ContainsKey("session_id"), snapshot.ToJsonString());
        Assert.False(snapshot.ContainsKey("context"), snapshot.ToJsonString());
    }

    [Fact]
    public void Snapshot_ContextFailingBeforeItsSessionId_KeepsTheCookieSessionHidden()
    {
        var recorder = Configure();
        var context = new ThrowsAt(new() { ["a"] = 1, ["boom"] = 2, ["sessionId"] = "app" }, "boom");
        var run = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u", Context = context });
        var snapshot = Portable(run.Pause());
        Assert.False(snapshot.ContainsKey("session_id"), snapshot.ToJsonString());
        Assert.Equal(1, (long)snapshot["context"]!["a"]!);
        Assert.False(snapshot["context"]!.AsObject().ContainsKey("sessionId"));

        Restore(snapshot).End();
        var resumed = recorder.Tracks.Last(t => (string?)t["event"] == "ai_response_received");
        Assert.False(((JsonObject)resumed["context"]!).ContainsKey("sessionId"), resumed.ToJsonString());
    }

    [Fact]
    public void Events_ContextFailingBeforeItsSessionId_DoNotSendTheCookieSession()
    {
        var recorder = Configure();
        var context = new ThrowsAt(new() { ["a"] = 1, ["boom"] = 2, ["sessionId"] = "app" }, "boom");
        RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u", Context = context }).End();

        var end = recorder.Tracks.Last(t => (string?)t["event"] == "ai_response_received");
        var sent = (JsonObject)end["context"]!;
        Assert.Equal(1, (long)sent["a"]!);
        Assert.False(sent.ContainsKey("sessionId"), sent.ToJsonString());
    }

    [Fact]
    public void HelperEvents_ResumedCookieSession_ReadTheLiveContextOnlyInTheirWalk()
    {
        var recorder = Configure();
        var paused = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u" }).Pause()!;
        // Reading every live entry when the run starts would fail after them and lose the run's cookie session.
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = new FailsAfter(new() { ["a"] = 1, ["b"] = 2 }) });
        using (run.Activate()) RudderStackAI.TrackAction(new() { ActionType = ActionTypes.Shared, InteractionId = run.Id, ConversationId = "c" });
        run.End();

        var action = recorder.Tracks.Single(t => (string?)t["event"] == "ai_user_action");
        var sent = (JsonObject)action["context"]!;
        Assert.Equal(1, (long)sent["a"]!);
        Assert.Equal(2, (long)sent["b"]!);
        Assert.Equal(1700000000000, (long)sent["sessionId"]!);
    }

    [Fact]
    public void HelperEvents_AppSessionRemovedAfterStart_SendTheCookieSession()
    {
        var recorder = Configure();
        var paused = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u" }).Pause()!;
        var live = new Dictionary<string, object?> { ["sessionId"] = "app" };
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = live });
        live.Remove("sessionId");
        using (run.Activate()) RudderStackAI.TrackAction(new() { ActionType = ActionTypes.Shared, InteractionId = run.Id, ConversationId = "c" });
        run.End();

        var action = recorder.Tracks.Single(t => (string?)t["event"] == "ai_user_action");
        Assert.Equal(1700000000000, (long)action["context"]!["sessionId"]!);
    }

    [Fact]
    public void Restore_InAResumedRunsScope_KeepsTheInheritedCookieSession()
    {
        var recorder = Configure();
        var outerSnapshot = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u" }).Pause()!;
        var inner = RudderStackAI.StartInteraction(new() { UserId = "u", Context = new Dictionary<string, object?> { ["c"] = 1 } }).Pause()!;
        // The outer run's live map fails after its entries, before the cookie session a merged view would yield last.
        var outer = RudderStackAI.StartInteraction(new() { Resume = outerSnapshot, Context = new FailsAfter(new() { ["a"] = 1 }) });
        Interaction restored;
        using (outer.Activate()) restored = RudderStackAI.StartInteraction(new() { Resume = inner });
        restored.End();

        var end = recorder.Tracks.Last(t => (string?)t["event"] == "ai_response_received" && (string?)t["properties"]!["interaction_id"] == restored.Id);
        var sent = (JsonObject)end["context"]!;
        Assert.Equal(1, (long)sent["a"]!);
        Assert.Equal(1700000000000, (long)sent["sessionId"]!);
    }

    [Fact]
    public void Restore_CaseInsensitiveLiveMap_LooksUpKeysAsEventsSendThem()
    {
        Configure();
        var paused = RudderStackAI.StartInteraction(new() { UserId = "u", Context = new Dictionary<string, object?> { ["region"] = "saved" } }).Pause()!;
        var live = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Region"] = "live" };
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = live });
        using (run.Activate())
        {
            var view = RudderStackAI.CurrentContext!.Context!;
            Assert.Equal(["Region", "region"], view.Keys);
            Assert.Equal("saved", view["region"]);
            Assert.Equal("live", view["Region"]);
        }
        run.End();
    }

    [Fact]
    public void ScopeKeys_AppChangesItsSession_ListTheSessionOnce()
    {
        Configure();
        var paused = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u" }).Pause()!;
        var live = new Dictionary<string, object?> { ["sessionId"] = "app" };
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = live });
        using (run.Activate())
        {
            var keys = RudderStackAI.CurrentContext!.Context!.Keys;
            live.Remove("sessionId");
            Assert.Equal(["sessionId"], keys);
            live["sessionId"] = "app";
            Assert.Equal(["sessionId"], keys);
        }
        run.End();
    }

    [Fact]
    public void Restore_KeysAndCount_ReadNoLiveValue()
    {
        Configure();
        var paused = RudderStackAI.StartInteraction(new() { Cookies = SessionCookies, IdentityFromCookies = true, UserId = "u", Context = new Dictionary<string, object?> { ["c"] = 3 } }).Pause()!;
        // Enumerating the live map fails after its entries, as reading a failing value would; its keys read fine.
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = new FailsAfter(new() { ["a"] = 1 }) });
        using (run.Activate())
        {
            var view = RudderStackAI.CurrentContext!.Context!;
            Assert.Equal(3, view.Count);
            Assert.Equal(["a", "c", "sessionId"], view.Keys);
        }
        run.End();
    }

    [Fact]
    public void Restore_RepeatedInThePreviousRunsScope_KeepsOneContextLayer()
    {
        var recorder = Configure();
        var live = new Dictionary<string, object?> { ["a"] = 1 };
        var run = RudderStackAI.StartInteraction(new() { UserId = "u", Context = live });
        for (var i = 0; i < 3; i++)
        {
            var paused = run.Pause()!;
            using (run.Activate()) run = RudderStackAI.StartInteraction(new() { Resume = paused });
        }

        using (run.Activate())
        {
            var view = Assert.IsType<SnapshotContext.Merged>(RudderStackAI.CurrentContext!.Context);
            Assert.Same(live, view.Live);
        }
        run.End();
        var end = recorder.Tracks.Last(t => (string?)t["event"] == "ai_response_received");
        Assert.Equal(1, (long)end["context"]!["a"]!);
    }

    [Fact]
    public void Restore_LongSpanSourceChain_DoesNotOverflowTheStack()
    {
        var snapshot = Fixture(PendingUsage)["snapshot"]!.AsObject();
        var template = (JsonObject)snapshot["pending_calls"]![0]!;
        var chain = new JsonArray();
        for (var n = 0; n < 1_500; n++)
        {
            var call = (JsonObject)template.DeepClone();
            call["from_span"] = true;
            call["matched"] = false;
            call["call_event_emitted"] = false;
            call.Remove("response_id");
            call["span_source"] = new JsonObject
            {
                ["traceId"] = "t",
                ["requestModel"] = "m",
                ["spanId"] = "s" + n,
                ["parentSpanId"] = "s" + (n - 1),
                ["start"] = 0,
                ["end"] = 1000,
                ["usage"] = true,
                ["output"] = true,
                ["error"] = false,
                ["llm"] = true,
                ["ancestors"] = new JsonArray("s" + (n - 1)),
            };
            chain.Add(call);
        }
        snapshot["pending_calls"] = chain;
        var json = snapshot.ToJsonString();
        var recorder = Configure(o => o.EmitLlmCalls = true);

        // A small-stack thread: an unbounded recursion over a chain this long would kill the process here.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert.True(PausedInteraction.TryParse(json, out var parsed, out var error), error);
                var i = RudderStackAI.StartInteraction(new() { Resume = parsed });
                Assert.NotNull(i.Pause());
                i.Resume();
                i.End();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.NotEmpty(recorder.Named("ai_response_received"));
    }

    [Fact]
    public void Restore_OversizedCounts_ClampInsteadOfWrapping()
    {
        var snapshot = Fixture(PendingUsage)["snapshot"]!.AsObject();
        snapshot["report_count"] = 4294967297d;
        var call = (JsonObject)snapshot["pending_calls"]![0]!;
        call["call_count"] = 2147483648d;
        call["report_sequence"] = 4294967297d;
        var recorder = Configure(o => o.EmitLlmCalls = true);

        var i = Restore(snapshot);
        i.End();

        var response = Last(recorder);
        Assert.True((long)response["llm_call_count"]! > 0, response.ToJsonString());
        foreach (var e in recorder.Named("ai_llm_response_received")) Assert.True((long)e["call_count"]! > 0, e.ToJsonString());
    }

    [Fact]
    public void Snapshot_PersistentPrimaryModel_RoundTrips()
    {
        var recorder = Configure();
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var snapshot = Portable(i.Pause());
        // A snapshot a Node run wrote keeps its marked selection across calls.
        snapshot["primary"] = new JsonObject { ["model"] = "kept-model", ["provider"] = "kept", ["calls"] = 0, ["persistent"] = true };

        var restored = Restore(snapshot);
        restored.RecordCall(Wrapper);
        restored.SetPrimaryModel("ignored", "ignored");
        restored.End();

        Assert.Equal("kept-model", (string)Last(recorder)["primary_model"]!);
    }

    [Fact]
    public void Restore_OutOfRangeTimestamp_StartsFresh()
    {
        var snapshot = Fixture(PendingUsage)["snapshot"]!.AsObject();
        ((JsonObject)snapshot["pending_calls"]![0]!)["started_at"] = 1e18;
        Assert.False(PausedInteraction.TryParse(snapshot.ToJsonString(), out _, out _));
    }

    [Fact]
    public void Snapshot_NullOptionalPendingField_Malformed()
    {
        var snapshot = Fixture(PendingUsage)["snapshot"]!.AsObject();
        Assert.True(PausedInteraction.TryParse(snapshot.ToJsonString(), out _, out _));
        ((JsonObject)snapshot["pending_calls"]![0]!)["credits"] = null;

        Assert.False(PausedInteraction.TryParse(snapshot.ToJsonString(), out var parsed, out var error));
        Assert.Null(parsed);
        Assert.Contains("pending_calls", error, StringComparison.Ordinal);
        var recorder = Configure();
        var fresh = RudderStackAI.StartInteraction(new() { UserId = "u", Resume = PausedInteraction.ParseOrWarn(snapshot.ToJsonString()) });
        Assert.NotEqual("pending-run", fresh.Id);
        Assert.Single(warnings, w => w.Contains("starting a new interaction", StringComparison.Ordinal));
        fresh.End();
        Assert.Equal(0, (long)Last(recorder)["llm_call_count"]!);
    }

    [Fact]
    public void PauseSnapshot_PendingTimestamps_WrittenAsEpochMs()
    {
        var recorder = Configure(o => o.EmitLlmCalls = true);
        var i = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var hooked = (HookedRecorder)RudderStackAI.Options.Analytics!;
        hooked.OnNext("ai_response_received", () =>
        {
            i.RecordCall(Wrapper with { Integration = "tracing", ResponseId = null, Model = "example-model", InputTokens = 3, OutputTokens = 0 });
            i.RecordCall(Wrapper with { Integration = "openai", ResponseId = null, Model = "example-model", UsageUnknown = true, InputTokens = 0, OutputTokens = 0, StartedAt = Ms(200), EndedAt = Ms(210) });
        });

        var pending = Portable(i.Pause())["pending_calls"]!.AsArray();

        Assert.Equal(2, pending.Count);
        Assert.Equal([100d, 110d, 200d, 210d], new[] { pending[0]!["started_at"], pending[0]!["ended_at"], pending[1]!["started_at"], pending[1]!["ended_at"] }.Select(n => n!.GetValueKind() == JsonValueKind.Number ? n.GetValue<double>() : -1));
        var node = Fixture(PendingUsage)["cross_sdk"]!["snapshots"]!.AsArray().Single(s => (string)s!["written_by"]! == "node")!["snapshot"]!["pending_calls"]!.AsArray();
        for (var n = 0; n < 2; n++) AssertMatches(node[n], pending[n]);
        Assert.NotNull(recorder);
    }

    [Fact]
    public void PauseSnapshot_ReadsEpochMsAndRfc3339()
    {
        var snapshots = Fixture(PendingUsage)["cross_sdk"]!["snapshots"]!.AsArray();
        var epoch = snapshots.Single(s => (string)s!["written_by"]! == "timestamp-epoch-ms")!["snapshot"]!;
        var rfc = snapshots.Single(s => (string)s!["written_by"]! == "timestamp-rfc3339")!["snapshot"]!;
        Assert.Equal(JsonValueKind.Number, epoch["pending_calls"]![0]!["started_at"]!.GetValueKind());
        Assert.Equal(JsonValueKind.String, rfc["pending_calls"]![0]!["started_at"]!.GetValueKind());

        var viaEpoch = EventsOf(epoch);
        var viaRfc = EventsOf(rfc);

        Assert.Equal(viaEpoch.Count, viaRfc.Count);
        Assert.NotEmpty(viaEpoch);
        for (var n = 0; n < viaEpoch.Count; n++)
        {
            Assert.Equal((long)viaEpoch[n]["latency_ms"]!, (long)viaRfc[n]["latency_ms"]!);
        }

        // Legacy encodings: Python's nanosecond times, and the aliases Go and Python wrote before the portable keys.
        var legacy = (JsonObject)epoch.DeepClone();
        var call = (JsonObject)legacy["pending_calls"]![0]!;
        call.Remove("started_at");
        call.Remove("ended_at");
        call["started_ns"] = 100_000_000d;
        call["ended_ns"] = 110_000_000d;
        call["twin_matched"] = false;
        call["usage_unknown"] = true;
        call.Remove("matched");
        call.Remove("usage_known");
        var viaLegacy = EventsOf(legacy);
        Assert.Equal((long)viaEpoch[0]["latency_ms"]!, (long)viaLegacy[0]["latency_ms"]!);

        // An unreadable timestamp is not a snapshot.
        ((JsonObject)rfc.DeepClone()["pending_calls"]![0]!)["started_at"] = "yesterday";
        var broken = (JsonObject)rfc.DeepClone();
        broken["pending_calls"]![0]!["started_at"] = "yesterday";
        Assert.False(PausedInteraction.TryParse(broken.ToJsonString(), out _, out _));
    }

    [Fact]
    public void PauseSnapshot_UnknownKeys_Ignored()
    {
        var snapshot = Fixture(PendingUsage)["snapshot"]!.AsObject();
        snapshot["future_key"] = new JsonObject { ["a"] = 1 };
        ((JsonObject)snapshot["pending_calls"]![0]!)["future_call_key"] = "x";
        ((JsonObject)snapshot["pending_tools"]![0]!)["future_tool_key"] = true;
        Assert.True(PausedInteraction.TryParse(snapshot.ToJsonString(), out var parsed, out var error), error);
        var recorder = Configure(o => o.ToolBreakdown = true);

        var i = RudderStackAI.StartInteraction(new() { Resume = parsed });
        var again = i.Pause()!.ToJson();
        i.End();

        Assert.DoesNotContain("future_", again, StringComparison.Ordinal);
        var clean = Fixture(PendingUsage)["snapshot"]!.AsObject();
        RudderStackAI.ResetForTests();
        var baseline = Configure(o => o.ToolBreakdown = true);
        var j = RudderStackAI.StartInteraction(new() { Resume = Parse(clean) });
        j.Pause();
        j.End();
        var want = Last(baseline);
        var got = Last(recorder);
        want.Remove("total_paused_ms");
        got.Remove("total_paused_ms");
        Assert.Equal(want.ToJsonString(), got.ToJsonString());
    }

    // Registry slots

    [Fact]
    public void Registry_PausedInteractionCollected_FreesSlot()
    {
        Configure(null, o => o.Limits = new Limits(MaxOpenInteractions: 1));
        PauseAndDrop();
        Assert.Equal(1, InteractionRegistry.Count);
        var blocked = RudderStackAI.StartInteraction(new() { UserId = "u" });
        Assert.Equal(ErrorKind.LimitReached, Assert.Single(errors).Kind);
        Assert.Equal(1, InteractionRegistry.Count);
        blocked.End();

        for (var n = 0; n < 10 && InteractionRegistry.Count > 0; n++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Equal(0, InteractionRegistry.Count);
        var admitted = RudderStackAI.StartInteraction(new() { UserId = "u" });
        Assert.Equal(1, InteractionRegistry.Count);
        Assert.Single(errors);
        admitted.End();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PauseAndDrop() => RudderStackAI.StartInteraction(new() { UserId = "u" }).Pause();

    [Fact]
    public void Registry_RestoreWithPauseToken_TakesOverSlot()
    {
        Configure(null, o => o.Limits = new Limits(MaxOpenInteractions: 1));
        var live = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var snapshot = live.Pause();
        Assert.NotNull(Portable(snapshot)["pause_token"]);
        Assert.Equal(1, InteractionRegistry.Count);

        var restored = RudderStackAI.StartInteraction(new() { Resume = snapshot });

        Assert.Equal(live.Id, restored.Id);
        Assert.Empty(errors);
        Assert.Equal(1, InteractionRegistry.Count);
        restored.RecordCall(Wrapper);
        // The token is spent: a second restore goes through normal admission, and the cap refuses it.
        var second = RudderStackAI.StartInteraction(new() { Resume = snapshot });
        Assert.Equal(ErrorKind.LimitReached, Assert.Single(errors).Kind);
        Assert.Equal(1, InteractionRegistry.Count);
        second.End();
        restored.End();
        Assert.Equal(0, InteractionRegistry.Count);

        // Without a token, or after the paused object is gone, a restore is admitted like any new interaction.
        var tokenless = Portable(snapshot);
        tokenless.Remove("pause_token");
        var admitted = RudderStackAI.StartInteraction(new() { Resume = Parse(tokenless) });
        Assert.Equal(1, InteractionRegistry.Count);
        admitted.End();
        GC.KeepAlive(live);
    }

    // Helpers

    private static DateTimeOffset Ms(double ms) => DateTimeOffset.UnixEpoch.AddMilliseconds(ms);

    private static LlmCall Wrapper => new()
    {
        Provider = "openai",
        Model = "gpt-4o",
        Integration = "openai",
        ResponseId = "resp_1",
        InputTokens = 10,
        OutputTokens = 2,
        StartedAt = Ms(100),
        EndedAt = Ms(110),
    };

    private static JsonNode Fixture(string name) =>
        JsonNode.Parse(FixtureLoader.Load(name).Document.RootElement.GetRawText(), documentOptions: Deep)!;

    private static JsonObject Portable(PausedInteraction? snapshot)
    {
        Assert.NotNull(snapshot);
        return (JsonObject)JsonNode.Parse(snapshot.ToJson(), documentOptions: Deep)!;
    }

    private static PausedInteraction Parse(JsonNode node)
    {
        Assert.True(PausedInteraction.TryParse(node.ToJsonString(), out var snapshot, out var error), error);
        return snapshot!;
    }

    private static Interaction Restore(JsonNode snapshot) => RudderStackAI.StartInteraction(new() { Resume = Parse(snapshot) });

    // An app map whose enumeration fails after its entries, as a lazy one reading a failing value would.
    private sealed class FailsAfter(Dictionary<string, object?> entries) : IReadOnlyDictionary<string, object?>
    {
        public object? this[string key] => entries[key];
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<object?> Values => entries.Values;
        public int Count => entries.Count + 1;
        public bool ContainsKey(string key) => entries.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => entries.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            foreach (var entry in entries) yield return entry;
            throw new InvalidOperationException("read past the entries");
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // An app map whose enumeration fails at one entry, as a lazy one reading a failing value would; lookups by key work.
    private sealed class ThrowsAt(Dictionary<string, object?> entries, string failing) : IReadOnlyDictionary<string, object?>
    {
        public object? this[string key] => entries[key];
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<object?> Values => entries.Values;
        public int Count => entries.Count;
        public bool ContainsKey(string key) => entries.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => entries.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            foreach (var entry in entries)
            {
                if (entry.Key == failing) throw new InvalidOperationException("getter failed");
                yield return entry;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private HookedRecorder Configure(Action<AIOptions>? configure = null) => Configure(null, configure);

    private HookedRecorder Configure(HookedRecorder? recorder, Action<AIOptions>? configure)
    {
        recorder ??= new HookedRecorder();
        RudderStackAI.Configure(o =>
        {
            o.Analytics = recorder;
            o.OnError = (_, info) => errors.Enqueue(info);
            configure?.Invoke(o);
        });
        return recorder;
    }

    private static List<JsonObject> Props(IReadOnlyList<JsonObject> tracks, string name) =>
        [.. tracks.Where(t => (string?)t["event"] == name).Select(t => t["properties"]!.AsObject())];

    private static JsonObject Last(IReadOnlyList<JsonObject> tracks) => Props(tracks, "ai_response_received")[^1];

    private static JsonObject Last(HookedRecorder recorder) => Last(recorder.Tracks);

    private List<JsonObject> EventsOf(JsonNode snapshot)
    {
        RudderStackAI.ResetForTests();
        var recorder = Configure(o => o.EmitLlmCalls = true);
        Restore(snapshot).End();
        return recorder.Named("ai_llm_response_received");
    }

    // Pending calls recorded while the pause delivers its response, then continued in the named way.
    private static Interaction ReviewPending(HookedRecorder hooked, string mode, Action<Interaction> record)
    {
        var original = RudderStackAI.StartInteraction(new() { UserId = "u" });
        if (mode == "segment")
        {
            record(original);
            return original;
        }
        hooked.OnNext("ai_response_received", () => record(original));
        var snapshot = original.Pause();
        if (mode == "json") return Restore(Portable(snapshot));
        original.Resume();
        return original;
    }

    private static void AssertMatches(JsonNode? want, JsonNode? got) =>
        Assert.True(Subset(want, got), $"expected a match of {want?.ToJsonString()}{Environment.NewLine}got {got?.ToJsonString()}");

    private static bool Subset(JsonNode? want, JsonNode? got) => want switch
    {
        null => got is null,
        JsonObject w => got is JsonObject g && w.All(p => g.ContainsKey(p.Key) && Subset(p.Value, g[p.Key])),
        JsonArray w => got is JsonArray g && w.Count == g.Count && w.Zip(g).All(p => Subset(p.First, p.Second)),
        _ => got is JsonValue g && SameValue((JsonValue)want, g),
    };

    private static bool SameValue(JsonValue want, JsonValue got) =>
        want.GetValueKind() == JsonValueKind.Number && got.GetValueKind() == JsonValueKind.Number
            ? Math.Abs(want.GetValue<double>() - got.GetValue<double>()) <= 1e-9 * Math.Max(1, Math.Abs(want.GetValue<double>()))
            : want.ToJsonString() == got.ToJsonString();
}

internal static class RecorderTracks
{
    internal static List<JsonObject> Named(this HookedRecorder recorder, string name) =>
        [.. recorder.Tracks.Where(t => (string?)t["event"] == name).Select(t => t["properties"]!.AsObject())];
}
