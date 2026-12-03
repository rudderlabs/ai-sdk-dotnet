using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using RudderStack.AI.TestKit;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class JoinTests : IDisposable
{
    private const string ExplicitFixture = "explicit-context-v0.1.json";
    private readonly List<string> warnings = [];

    public JoinTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int JoinWarnings => warnings.Count(w => w.Contains("JoinInteraction", StringComparison.Ordinal));

    // One call the way a provider wrapper reports it: into the current interaction, else a separate one that ends with it.
    internal static void WrapperCall(string model)
    {
        var (interaction, ephemeral) = RudderStackAI.InteractionForCall(null, "openai");
        var startedAt = RudderStackAI.Clock.GetUtcNow();
        var span = SpanEmitter.BeginWrapper(interaction, startedAt);
        using (SpanEmitter.Enter(span))
        {
        }
        var call = new LlmCall
        {
            Provider = "openai",
            Model = model,
            ResponseId = "r-" + model,
            InputTokens = 1,
            OutputTokens = 1,
            StartedAt = startedAt,
            EndedAt = RudderStackAI.Clock.GetUtcNow(),
            SpanId = span?.SpanId,
        };
        interaction.RecordCall(call);
        SpanEmitter.FinishWrapper(span, interaction, call);
        if (ephemeral) interaction.End();
    }

    // Runs on a pool thread with the SDK's async context cut off, as a callback library or worker pool would.
    private static async Task Lost(Action work)
    {
        var done = new TaskCompletionSource();
        using (ExecutionContext.SuppressFlow())
        {
            ThreadPool.UnsafeQueueUserWorkItem(
                _ =>
                {
                    try
                    {
                        work();
                        done.SetResult();
                    }
                    catch (Exception ex)
                    {
                        done.SetException(ex);
                    }
                },
                null);
        }
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    private static long Calls(Recorder recorder, string interactionId) => recorder.Named("ai_response_received")
        .Where(p => (string?)p["interaction_id"] == interactionId).Sum(p => (long)p["llm_call_count"]!);

    [Fact]
    public async Task Join_SuppressedFlow_ReportsIntoJoinedInteraction()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        string? seen = null;

        using (interaction.Activate())
        {
            await Lost(() =>
            {
                seen = RudderStackAI.CurrentInteraction?.Id;
                WrapperCall("lost");
            });
        }
        // Without the join the call is its own answer.
        Assert.Null(seen);
        Assert.Single(recorder.Named("ai_response_received"));

        using (interaction.Activate())
        {
            await Lost(() =>
            {
                using (RudderStackAI.JoinInteraction(interaction.Id)) WrapperCall("joined");
            });
        }
        interaction.End();

        Assert.Equal(1, Calls(recorder, interaction.Id));
        Assert.Equal(2, recorder.Named("ai_response_received").Count);
        Assert.Equal(0, JoinWarnings);
    }

    [Fact]
    public void Join_ReusedInteractionId_JoinsMostRecent()
    {
        Captured.Configure();
        var first = RudderStackAI.StartInteraction(new() { UserId = "u", InteractionId = "dup" });
        var second = RudderStackAI.StartInteraction(new() { UserId = "u", InteractionId = "dup" });

        using (RudderStackAI.JoinInteraction("dup")) Assert.Same(second, RudderStackAI.CurrentInteraction);
        second.End();
        using (RudderStackAI.JoinInteraction("dup")) Assert.Same(first, RudderStackAI.CurrentInteraction);
        first.End();
        Assert.Equal(0, JoinWarnings);
    }

    [Fact]
    public void Join_ResumedInteraction_KeepsItsOriginalAdmissionOrder()
    {
        Captured.Configure();
        var first = RudderStackAI.StartInteraction(new() { UserId = "u", InteractionId = "dup" });
        var second = RudderStackAI.StartInteraction(new() { UserId = "u", InteractionId = "dup" });
        Assert.NotNull(first.Pause());
        first.Resume();

        // Resuming does not make the older interaction the most recent.
        using (RudderStackAI.JoinInteraction("dup")) Assert.Same(second, RudderStackAI.CurrentInteraction);
        second.End();
        using (RudderStackAI.JoinInteraction("dup")) Assert.Same(first, RudderStackAI.CurrentInteraction);
        first.End();
    }

    [Fact]
    public async Task Join_Scope_CarriesIdentityAndClientAfterEnd()
    {
        var own = new Recorder();
        var other = new Recorder();
        Captured.Configure(o =>
        {
            o.Analytics = other;
            o.ServerFeedback = true;
        });
        var interaction = RudderStackAI.StartInteraction(new()
        {
            UserId = "owner",
            ConversationId = "conv_own",
            AccountId = "acct_own",
            Analytics = own,
            Context = new Dictionary<string, object?> { ["campaign"] = "spring" },
            CookieHeader = "rl_session=" + Uri.EscapeDataString("{\"id\":1700000000000}"),
        });

        using (RudderStackAI.UseContext(new AIContextValues { UserId = "someone_else", ConversationId = "conv_other", CookieHeader = "rl_user_id=ignored" }))
        {
            await Lost(() =>
            {
                using var join = RudderStackAI.JoinInteraction(interaction.Id);
                interaction.End();
                var ctx = RudderStackAI.CurrentContext!;
                Assert.Equal("owner", ctx.UserId);
                Assert.Equal("conv_own", ctx.ConversationId);
                Assert.Equal("acct_own", ctx.AccountId);
                Assert.Same(own, ctx.Analytics);
                RudderStackAI.TrackAction(new TrackActionOptions { InteractionId = interaction.Id, ActionType = "copied_response" });
            });
        }

        // The context outside the join is the caller's again.
        Assert.Empty(other.Tracks);
        var action = Assert.Single(own.Tracks, t => (string?)t["event"] == "ai_user_action");
        Assert.Equal("owner", (string?)action["userId"]);
        Assert.Equal("conv_own", (string?)action["properties"]!["conversation_id"]);
        Assert.Equal("acct_own", (string?)action["properties"]!["account_id"]);
        Assert.Equal("spring", (string?)action["context"]!["campaign"]);
        Assert.Equal(1700000000000, (long)action["context"]!["sessionId"]!);
    }

    [Fact]
    public void Join_UnknownPausedOrEndedId_WarnsOncePerMinuteAndChangesNothing()
    {
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        Captured.Configure();
        var paused = RudderStackAI.StartInteraction(new() { UserId = "u" });
        Assert.NotNull(paused.Pause());
        var ended = RudderStackAI.StartInteraction(new() { UserId = "u" });
        ended.End();
        var current = RudderStackAI.StartInteraction(new() { UserId = "u" });

        using (current.Activate())
        {
            foreach (var id in new[] { "unknown", paused.Id, ended.Id, "", null! })
            {
                using (RudderStackAI.JoinInteraction(id)) Assert.Same(current, RudderStackAI.CurrentInteraction);
            }
            Assert.Equal(1, JoinWarnings);
            clock.Advance(TimeSpan.FromSeconds(61));
            using (RudderStackAI.JoinInteraction("unknown")) Assert.Same(current, RudderStackAI.CurrentInteraction);
            Assert.Equal(2, JoinWarnings);
        }
        current.End();
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("0000000000000000")]
    [InlineData("ABCDEF0123456789")]
    [InlineData("abcdef012345678")]
    public void Join_MalformedParentSpanId_WarnsAndStillJoins(string parent)
    {
        Captured.Configure(o => o.EmitSpans = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        using (RudderStackAI.JoinInteraction(interaction.Id, parent)) Assert.Same(interaction, RudderStackAI.CurrentInteraction);

        Assert.Equal(1, JoinWarnings);
        interaction.End();
    }

    [Fact]
    public void Join_ValidParentSpanId_NestsNewSpansUnderIt()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        using (RudderStackAI.JoinInteraction(interaction.Id, "00f067aa0ba902b7"))
        {
            RudderStackAI.StartSpan(new SpanOptions { Name = "t", Operation = SpanOperation.ExecuteTool }).End();
        }
        interaction.End();

        var span = Assert.Single(recorder.Tracks, t => (string?)t["event"] == "ai_otel_span")["properties"]!;
        Assert.Equal("00f067aa0ba902b7", (string?)span["parent_span_id"]);
        Assert.Equal(0, JoinWarnings);
    }

    [Fact]
    public void Join_Dispose_RestoresTheCallersScope()
    {
        Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", Feature = "f" });

        using (RudderStackAI.UseContext(new AIContextValues { UserId = "caller" }))
        {
            var join = RudderStackAI.JoinInteraction(interaction.Id);
            Assert.Equal("u", RudderStackAI.CurrentContext!.UserId);
            join.Dispose();
            join.Dispose();
            Assert.Null(RudderStackAI.CurrentInteraction);
            Assert.Equal("caller", RudderStackAI.CurrentContext!.UserId);
        }
        interaction.End();
    }

    public static TheoryData<string> ExplicitCases() => [.. FixtureLoader.Load(ExplicitFixture).Cases.Select(c => c.Name)];

    // The fixture names steps by kind and nests them; each child runs inside its parent's scope.
    [Theory]
    [MemberData(nameof(ExplicitCases))]
    public async Task ExplicitContext_Fixture(string name)
    {
        var c = FixtureLoader.Load(ExplicitFixture).Cases.Single(x => x.Name == name);
        if (Applicability.Listed.FirstOrDefault(e => e.Fixture == ExplicitFixture && (e.Case == name || e.Case == "*")) is { } skip) Assert.Skip(skip.Reason);
        var scenario = c.Json;
        var recorder = Captured.Configure(o => o.EmitSpans = scenario.GetProperty("emit_spans").GetBoolean());
        var interactions = new Dictionary<string, Interaction>();
        var spans = new Dictionary<string, ISpan>();

        await Run(scenario.GetProperty("steps"));

        var labels = interactions.ToDictionary(i => i.Value.Id, i => i.Key);
        var expected = scenario.GetProperty("expected");
        var answers = new Dictionary<string, long>();
        var other = 0;
        foreach (var p in recorder.Named("ai_response_received"))
        {
            if (labels.TryGetValue((string)p["interaction_id"]!, out var label)) answers[label] = answers.GetValueOrDefault(label) + (long)p["llm_call_count"]!;
            else other++;
        }
        foreach (var a in expected.GetProperty("answers").EnumerateObject()) Assert.Equal(a.Value.GetInt64(), answers.GetValueOrDefault(a.Name));
        Assert.Equal(expected.GetProperty("other_answers").GetInt32(), other);
        Assert.Equal(expected.GetProperty("warnings").GetInt32(), JoinWarnings);

        var exported = recorder.Named("ai_otel_span");
        var want = expected.GetProperty("spans").EnumerateArray().ToList();
        Assert.Equal(want.Count, exported.Count);
        var byId = new Dictionary<string, string>();
        foreach (var (label, span) in spans) byId[span.SpanId] = label;
        foreach (var w in want)
        {
            var label = w.GetProperty("label").GetString()!;
            var actual = exported.SingleOrDefault(e => Label(e, byId) == label);
            Assert.NotNull(actual);
            var parent = actual["parent_span_id"] is { } id ? Label(actual, byId, parent: true) : null;
            Assert.Equal(w.GetProperty("parent").GetString(), parent);
        }

        string? Label(System.Text.Json.Nodes.JsonObject span, Dictionary<string, string> ids, bool parent = false)
        {
            var key = (string?)span[parent ? "parent_span_id" : "span_id"];
            if (key is not null && ids.TryGetValue(key, out var found)) return found;
            // A wrapper span is named `chat <model>`: its label is the model.
            return parent ? null : ((string?)span["span_name"])?.Replace("chat ", "", StringComparison.Ordinal);
        }

        async Task Run(JsonElement steps)
        {
            foreach (var step in steps.EnumerateArray())
            {
                var children = step.TryGetProperty("children", out var kids) ? kids : default;
                var label = step.TryGetProperty("label", out var l) ? l.GetString()! : "";
                switch (step.GetProperty("kind").GetString())
                {
                    case "interaction":
                        var interaction = RudderStackAI.StartInteraction(new() { UserId = label });
                        interactions[label] = interaction;
                        using (interaction.Activate()) await Nested(children);
                        interaction.End();
                        break;
                    case "lost":
                        var inner = new TaskCompletionSource();
                        using (ExecutionContext.SuppressFlow())
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await Nested(children);
                                    inner.SetResult();
                                }
                                catch (Exception ex)
                                {
                                    inner.SetException(ex);
                                }
                            }, Ct);
                        }
                        await inner.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
                        break;
                    case "join":
                        var target = step.GetProperty("interaction").GetString()!;
                        var parentLabel = step.TryGetProperty("parent", out var pl) ? pl.GetString()! : null;
                        var id = interactions.TryGetValue(target, out var known) ? known.Id : target;
                        var parentId = parentLabel is null ? null : parentLabel == "invalid" ? "xyz" : spans[parentLabel].SpanId;
                        using (RudderStackAI.JoinInteraction(id, parentId)) await Nested(children);
                        break;
                    case "manual":
                        var span = RudderStackAI.StartSpan(new SpanOptions { Name = label, Operation = SpanOperation.ExecuteTool });
                        spans[label] = span;
                        await Nested(children);
                        span.End();
                        break;
                    case "wrapper":
                        WrapperCall(label);
                        break;
                    default:
                        throw new InvalidOperationException($"step kind {step.GetProperty("kind").GetString()} has no .NET driver");
                }
            }
        }

        Task Nested(JsonElement children) => children.ValueKind == JsonValueKind.Array ? Run(children) : Task.CompletedTask;
    }
}
