using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ReviewRegressionTests : IDisposable
{
    public ReviewRegressionTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public void LateDuplicateCall_DoesNotReplaceTheRetainedTurn()
    {
        Captured.Configure(o => o.Classifier = new ClassifierOptions { Classify = (_, _) => Task.FromResult<ClassifyResult?>(new ClassifyResult { Intent = "x", Outcome = Outcomes.Resolved }), Intents = ["x"] });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        Assert.True(interaction.RecordCall(new() { Model = "m", ResponseId = "a", OutputText = "answer A", InputMessages = "history A" }));
        Assert.True(interaction.RecordCall(new() { Model = "m", ResponseId = "b", OutputText = "answer B", InputMessages = "history B" }));
        Assert.False(interaction.RecordCall(new() { Model = "m", ResponseId = "a", OutputText = "answer A", InputMessages = "history A" }));

        var (_, answer, messages) = interaction.KeptText;
        Assert.Equal("answer B", answer);
        Assert.Equal("history B", messages);
    }

    [Fact]
    public void InteractionOptions_ToString_OmitsCookies()
    {
        var options = new InteractionOptions
        {
            UserId = "u-1",
            Cookies = new Dictionary<string, string> { ["rl_session"] = "cookie-secret" },
            CookieHeader = "rl_session=header-secret",
        };
        var text = options.ToString();
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("rl_session", text, StringComparison.Ordinal);
        Assert.Contains("u-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", $"{options}", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ManualSpan_DeclaredOperationControlsCapture(bool later, bool dispose)
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitSpans = true;
            o.CaptureContent = new() { Spans = new() { Messages = false, ToolCalls = true } };
        });
        foreach (var discriminator in new[] { "gen_ai.operation.name", "openinference.span.kind", "traceloop.span.kind", "ai.operationId", "langsmith.span.kind" })
        {
            foreach (var representation in new[] { 0, 1, 2 })
            {
                var text = discriminator switch
                {
                    "gen_ai.operation.name" => "execute_tool",
                    "openinference.span.kind" => "TOOL",
                    "ai.operationId" => "ai.toolCall",
                    _ => "tool",
                };
                object value = representation switch
                {
                    1 => JsonValue.Create(text)!,
                    2 => JsonSerializer.SerializeToElement(text),
                    _ => text,
                };
                var attributes = new Dictionary<string, object?> { [discriminator] = value, ["gen_ai.input.messages"] = "private agent input" };
                var span = RudderStackAI.StartSpan(new() { Name = "agent", Operation = SpanOperation.InvokeAgent, Attributes = later ? null : attributes });
                if (later) span.SetAttributes(attributes);
                if (dispose) span.Dispose();
                else span.End();
            }
        }
        Assert.All(recorder.Named("ai_otel_span"), properties =>
        {
            Assert.DoesNotContain("private agent input", properties.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal("invoke_agent", (string?)properties["gen_ai"]!["operation_name"]);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ManualSpan_DisabledPayloadIsNotRead(bool later, bool dispose)
    {
        Captured.Configure(o => o.EmitSpans = true);
        var payload = new Payload(() => { });
        var attributes = SpanContentKeys.AttributeKeys.Concat(SpanContentKeys.AlwaysStrippedKeys)
            .ToDictionary(key => key, _ => (object?)payload);
        var span = RudderStackAI.StartSpan(new() { Name = "agent", Operation = SpanOperation.InvokeAgent, Attributes = later ? null : attributes });
        if (later) span.SetAttributes(attributes);
        if (dispose) span.Dispose();
        else span.End();
        Assert.Equal(0, payload.Reads);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("resume")]
    [InlineData("restore")]
    [InlineData("json")]
    public async Task ManualSpan_CapturePolicyAppliesInAsyncAndRestoredScopes(string mode)
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitSpans = true;
            o.CaptureContent = new() { Spans = new() { Messages = false, ToolCalls = true } };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        if (mode != "active")
        {
            var snapshot = interaction.Pause();
            if (mode == "resume")
            {
                interaction.Resume();
            }
            else
            {
                if (mode == "json") { Assert.True(PausedInteraction.TryParse(snapshot!.ToJson(), out var parsed, out _)); snapshot = parsed; }
                interaction = RudderStackAI.StartInteraction(new() { Resume = snapshot });
            }
        }
        var payload = new Payload(() => { });
        await interaction.RunAsync(async () =>
        {
            await Task.Yield();
            using var span = RudderStackAI.StartSpan(new()
            {
                Name = "agent",
                Operation = SpanOperation.InvokeAgent,
                Attributes = new Dictionary<string, object?> { ["gen_ai.operation.name"] = "execute_tool", ["gen_ai.input.messages"] = payload },
            });
            span.SetAttributes(new Dictionary<string, object?> { ["openinference.span.kind"] = "TOOL" });
        });
        Assert.Equal(0, payload.Reads);
        Assert.DoesNotContain("private payload", Assert.Single(recorder.Named("ai_otel_span")).ToJsonString(), StringComparison.Ordinal);
        interaction.End();
    }

    [Fact]
    public void ManualSpan_DisabledErrorMessageIsNotRead()
    {
        Captured.Configure(o => o.EmitSpans = true);
        var error = new CountingError();
        RudderStackAI.StartSpan(new() { Name = "agent", Operation = SpanOperation.InvokeAgent }).End(error);
        Assert.Equal(0, error.Reads);
    }

    private sealed class CountingError : InvalidOperationException
    {
        public int Reads;
        public override string Message { get { Reads++; return "private error"; } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualSpan_EndTimePrecedesPayloadCapture(bool dispose)
    {
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var payload = new Payload(() => clock.Advance(TimeSpan.FromSeconds(1)));
        var span = RudderStackAI.StartSpan(new() { Name = "agent", Operation = SpanOperation.InvokeAgent, Attributes = new Dictionary<string, object?> { ["custom"] = payload } });
        clock.Advance(TimeSpan.FromMilliseconds(5));
        if (dispose) span.Dispose();
        else span.End();
        Assert.Equal(1, payload.Reads);
        Assert.Equal(5, (double?)Assert.Single(recorder.Named("ai_otel_span"))["duration_ms"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Restore_ExistingScopeAndQueuedWorkFollowTakeover(bool json, bool join)
    {
        var recorder = Captured.Configure();
        var original = RudderStackAI.StartInteraction(new() { UserId = "u" });
        using var scope = join ? RudderStackAI.JoinInteraction(original.Id) : original.Activate();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = Task.Run(async () =>
        {
            await release.Task;
            RudderStackAI.CurrentInteraction!.RecordCall(new() { Model = "m", InputTokens = 20 });
            return RudderStackAI.CurrentInteraction;
        });
        var snapshot = original.Pause();
        if (json)
        {
            Assert.True(PausedInteraction.TryParse(snapshot!.ToJson(), out var parsed, out _));
            snapshot = parsed!;
        }
        var restored = RudderStackAI.StartInteraction(new() { Resume = snapshot });
        release.SetResult();
        Assert.Same(restored, await queued);
        Assert.Same(restored, RudderStackAI.CurrentInteraction);
        RudderStackAI.CurrentInteraction!.RecordCall(new() { Model = "m", InputTokens = 10 });
        restored.End();
        Assert.Equal(30, (long?)recorder.Named("ai_response_received").Last()["total_input_tokens"]);
    }

    [Theory]
    [InlineData("bind")]
    [InlineData("interaction")]
    [InlineData("task")]
    [InlineData("stream")]
    public async Task Stream_AcquisitionFailureEndsAndReleasesSlot(string entry)
    {
        var recorder = Captured.Configure(o => o.Limits = new(MaxOpenInteractions: 1));
        var failure = new InvalidOperationException("acquire failed");
        var source = new TestStream(acquisition: failure);
        var stream = await Bind(entry, source);
        var caught = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in stream) { }
        });
        Assert.Same(failure, caught);
        Assert.Equal(0, InteractionRegistry.Count);
        Assert.Equal("error", (string?)recorder.Response()["response_status"]);
        RudderStackAI.StartInteraction(new() { UserId = "u" }).End();
        Assert.Equal(2, recorder.Named("ai_response_received").Count);
    }

    [Theory]
    [InlineData("bind", false)]
    [InlineData("bind", true)]
    [InlineData("interaction", false)]
    [InlineData("interaction", true)]
    [InlineData("task", false)]
    [InlineData("task", true)]
    [InlineData("stream", false)]
    [InlineData("stream", true)]
    public async Task Stream_DisposalRecordsUsageBeforeEndAndPreservesFailure(string entry, bool early)
    {
        var recorder = Captured.Configure();
        var failure = new InvalidOperationException("dispose failed");
        var source = new TestStream(disposal: failure, recordOnDispose: true);
        var stream = await Bind(entry, source);
        var caught = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in stream) { if (early) break; }
        });
        Assert.Same(failure, caught);
        Assert.NotNull(source.DisposalOwner);
        Assert.Equal(12, (long?)recorder.Response()["total_input_tokens"]);
        Assert.Equal(early ? "cancelled" : "error", (string?)recorder.Response()["response_status"]);
        Assert.Equal(0, InteractionRegistry.Count);
    }

    [Fact]
    public async Task Stream_MoveFailureWinsOverDisposalFailure()
    {
        var recorder = Captured.Configure();
        var failure = new InvalidOperationException("move failed");
        var stream = RudderStackAI.StartInteraction(new() { UserId = "u" }).Bind(new TestStream(move: failure, disposal: new InvalidOperationException("dispose failed"), recordOnDispose: true));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => { await foreach (var _ in stream) { } }));
        Assert.Equal(12, (long?)recorder.Response()["total_input_tokens"]);
    }

    [Fact]
    public async Task Background_DeadlineCoversSynchronousDelegate()
    {
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = Task.Run(() => BackgroundRunner.WithTimeout(_ =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
            return Task.FromResult(1);
        }, TimeSpan.FromSeconds(1)));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAsync<TimeoutException>(() => result.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
            Assert.True(result.IsCompleted); // WaitAsync timing out is not the SDK deadline.
        }
        finally { release.Set(); await Observe(result); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Background_SuccessDoesNotCancelWork(bool throwing)
    {
        var cancelled = false;
        var result = await BackgroundRunner.WithTimeout(token =>
        {
            token.Register(() => { cancelled = true; if (throwing) throw new InvalidOperationException("callback"); });
            return Task.FromResult(7);
        }, TimeSpan.FromSeconds(1));
        Assert.Equal(7, result);
        Assert.False(cancelled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Background_TimeoutDoesNotAwaitOrThrowCancellationCallbacks(bool throwing)
    {
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = BackgroundRunner.WithTimeout(token =>
        {
            token.Register(() => { if (throwing) throw new InvalidOperationException("callback"); release.Wait(TimeSpan.FromSeconds(5), CancellationToken.None); });
            entered.SetResult();
            return work.Task;
        }, TimeSpan.FromSeconds(1));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAsync<TimeoutException>(() => result.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
            Assert.True(result.IsCompleted);
        }
        finally { release.Set(); work.SetException(new InvalidOperationException("late failure")); await Observe(result); }
    }

    [Fact]
    public void Pricing_RoundsTotalAfterAddingUnroundedToolFees()
    {
        RudderStackAI.RegisterPrice("tiny", new(0.004m, 0, ServerToolFees: new Dictionary<string, decimal> { ["search"] = 0.000000004m }));
        var cost = CostCalculator.Price(null, "tiny", 1, 0, 0, 0, 0, null, new Dictionary<string, int> { ["search"] = 1 });
        Assert.NotNull(cost);
        Assert.Equal(0.00000001m, cost.Value.CostUsd);
        Assert.Equal(0m, cost.Value.ServerToolCostUsd);
    }

    [Theory]
    [InlineData("set")]
    [InlineData("segment")]
    public void ToolResult_MaterializedGenericCollectionHasSize(string kind)
    {
        var recorder = Captured.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["lookup"] = "looked_up" });
        object result = kind == "set" ? new HashSet<string> { "a" } : new ArraySegment<string>(["a"]);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordToolCall(new ToolCall { Id = "tool", Name = "lookup" });
        interaction.RecordToolResult(new() { Id = "tool", Result = result });
        interaction.End();
        Assert.Equal(5, (long?)Assert.Single(recorder.Named("looked_up"))["result_size_bytes"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stream_IteratorFinallyRecordsUsageEvenOnBreak(bool early)
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        static async IAsyncEnumerable<int> Items()
        {
            try { await Task.Yield(); yield return 1; }
            finally { RudderStackAI.CurrentInteraction!.RecordCall(new() { Model = "m", InputTokens = 9 }); }
        }
        await foreach (var _ in interaction.Bind(Items())) { if (early) break; }
        Assert.Equal(9, (long?)recorder.Response()["total_input_tokens"]);
        Assert.Equal(early ? "cancelled" : "success", (string?)recorder.Response()["response_status"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Stream_BindingBeforeRestoreFollowsTakeover(bool json, bool run)
    {
        var recorder = Captured.Configure();
        var original = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var source = new TestStream(recordOnDispose: true);
        var bound = original.Bind(source);
        var snapshot = original.Pause();
        if (json) { Assert.True(PausedInteraction.TryParse(snapshot!.ToJson(), out var parsed, out _)); snapshot = parsed; }
        Interaction? restored = null;
        if (run)
        {
            bound = await RudderStackAI.RunInteractionAsync(new() { Resume = snapshot }, interaction =>
            {
                restored = interaction;
                return Task.FromResult(bound);
            });
        }
        else
        {
            restored = RudderStackAI.StartInteraction(new() { Resume = snapshot });
        }

        await foreach (var _ in bound) { }
        Assert.Same(restored, source.DisposalOwner);
        Assert.True(restored!.Ended);
        Assert.Equal(12, (long?)recorder.Named("ai_response_received").Last()["total_input_tokens"]);
        Assert.Equal(0, InteractionRegistry.Count);
    }

    [Fact]
    public void ToolResult_GenericCollectionsNestedAndReadonlyHaveSizeWithoutReadingLazySequences()
    {
        Assert.Equal(7, ValueSize.Of(new List<object> { new HashSet<string> { "a" } }));
        Assert.Equal(11, ValueSize.Of(new Dictionary<string, object> { ["x"] = new HashSet<string> { "a" } }));
        Assert.Equal(5, ValueSize.Of(new ReadOnlyItems()));
        var reads = 0;
        IEnumerable<string> Lazy() { reads++; yield return "a"; }
        ValueSize.Of(Lazy());
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Background_QueuedJob_RunsWithContextCapturedWhenQueuedNotTheDispatchers()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Ambient.Context.Value = new AIContextValues { UserId = "tenant-a" };
        for (var i = 0; i < BackgroundRunner.MaxInFlight; i++)
        {
            _ = BackgroundRunner.Enqueue(async () =>
            {
                Interlocked.Increment(ref started);
                await release.Task.WaitAsync(TestContext.Current.CancellationToken);
            });
        }
        while (Volatile.Read(ref started) < BackgroundRunner.MaxInFlight) await Task.Delay(5, TestContext.Current.CancellationToken);
        var seen = (string?)"unset";
        Ambient.Context.Value = new AIContextValues { UserId = "tenant-b" };
        var probe = BackgroundRunner.Enqueue(() =>
        {
            seen = RudderStackAI.CurrentContext?.UserId;
            return Task.CompletedTask;
        });
        Ambient.Context.Value = null;
        release.SetResult();
        await probe!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("tenant-b", seen);
    }

    [Fact]
    public async Task Background_QueuedJob_NeverSeesContextWhenNoneWasCaptured()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Ambient.Context.Value = new AIContextValues { UserId = "tenant-a" };
        for (var i = 0; i < BackgroundRunner.MaxInFlight; i++)
        {
            _ = BackgroundRunner.Enqueue(async () =>
            {
                Interlocked.Increment(ref started);
                await release.Task.WaitAsync(TestContext.Current.CancellationToken);
            });
        }
        while (Volatile.Read(ref started) < BackgroundRunner.MaxInFlight) await Task.Delay(5, TestContext.Current.CancellationToken);
        Ambient.Context.Value = null;
        AIContextValues? seen = new();
        var probe = BackgroundRunner.Enqueue(() =>
        {
            seen = RudderStackAI.CurrentContext;
            return Task.CompletedTask;
        });
        release.SetResult();
        await probe!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Null(seen);
    }

    [Fact]
    public async Task Background_ShutdownRacingEnqueue_EveryAdmittedJobIsWaitedFor()
    {
        for (var round = 0; round < 100; round++)
        {
            RudderStackAI.ResetForTests();
            var done = 0;
            var admitted = 0;
            using var go = new ManualResetEventSlim();
            var enqueuer = Task.Run(() =>
            {
                go.Wait();
                for (var i = 0; i < 20; i++)
                {
                    var t = BackgroundRunner.Enqueue(async () =>
                    {
                        await Task.Delay(10, TestContext.Current.CancellationToken);
                        Interlocked.Increment(ref done);
                    });
                    if (t is not null) Interlocked.Increment(ref admitted);
                }
            }, TestContext.Current.CancellationToken);
            go.Set();
            await RudderStackAI.ShutdownAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            // Whatever shutdown did not wait for must have been refused: nothing admitted may still be running.
            var finishedAtShutdown = Volatile.Read(ref done);
            await enqueuer.WaitAsync(TestContext.Current.CancellationToken);
            var admittedAtEnd = Volatile.Read(ref admitted);
            await Task.Delay(40, TestContext.Current.CancellationToken);
            Assert.True(
                Volatile.Read(ref done) == finishedAtShutdown,
                $"round {round}: {Volatile.Read(ref done) - finishedAtShutdown} job(s) finished after shutdown returned ({admittedAtEnd} admitted)");
        }
    }

    [Fact]
    public void FitMessage_ClientEscapesLineSeparators_TrimsInsteadOfDropping()
    {
        foreach (var separator in new[] { '\u2028', '\u2029', '\u0085' })
        {
            var properties = new Dictionary<string, object?>
            {
                ["interaction_id"] = "i",
                ["output_text"] = new string(separator, 6000),
            };
            var draft = new MessageDraft("u", null, "ai_response_received", properties, WrapperLibrary.MessageContext(null, "manual", null), DateTime.UtcNow);

            Assert.True(EventFitter.FitMessage(draft, "manual"));
            Assert.InRange(ClientEnvelopeSize.Measure(draft), 1, EventFitter.MaxMessageBytes - 1);
            Assert.Equal("i", draft.Properties["interaction_id"]);
        }
    }

    private sealed class ReadOnlyItems : IReadOnlyCollection<string>
    {
        private static readonly string[] Items = ["a"];
        public int Count => Items.Length;
        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)Items).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static async Task<IAsyncEnumerable<int>> Bind(string entry, TestStream source) => entry switch
    {
        "interaction" => await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, interaction => Task.FromResult(interaction.Bind(source))),
        "task" => await RudderStackAI.RunTaskAsync("work", new() { Flush = false }, interaction => Task.FromResult(interaction.Bind(source))),
        "stream" => RudderStackAI.RunInteractionStream(new() { UserId = "u" }, _ => source),
        _ => RudderStackAI.StartInteraction(new() { UserId = "u" }).Bind(source),
    };

    private static async Task Observe(Task task) { try { await task; } catch (Exception) { } }

    private sealed class Payload(Action read)
    {
        public int Reads;
        public string Secret { get { Reads++; read(); return "private payload"; } }
    }

    private sealed class TestStream(Exception? acquisition = null, Exception? move = null, Exception? disposal = null, bool recordOnDispose = false) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private int moves;
        public Interaction? DisposalOwner { get; private set; }
        public int Current => 1;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => acquisition is null ? this : throw acquisition;
        public ValueTask<bool> MoveNextAsync() => move is null ? ValueTask.FromResult(moves++ == 0) : ValueTask.FromException<bool>(move);
        public ValueTask DisposeAsync()
        {
            DisposalOwner = RudderStackAI.CurrentInteraction;
            if (recordOnDispose) DisposalOwner?.RecordCall(new() { Model = "m", InputTokens = 12 });
            return disposal is null ? ValueTask.CompletedTask : ValueTask.FromException(disposal);
        }
    }

    [Fact]
    public async Task RunInteractionStream_IteratorRunsInStreamContext_AndCallerKeepsItsOwn()
    {
        var outer = new TestClient();
        var inner = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = outer);
        var ct = TestContext.Current.CancellationToken;

        static async IAsyncEnumerable<int> Source([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
        {
            for (var i = 0; i < 2; i++)
            {
                await Task.Yield();
                RudderStackAI.TrackLimitReached(new() { LimitType = "credits" });
                yield return i;
            }
        }

        using (RudderStackAI.UseContext(new() { UserId = "outer-user" }))
        {
            var stream = RudderStackAI.RunInteractionStream(new() { UserId = "stream-user", Analytics = inner }, _ => Source(ct));
            await foreach (var _ in stream.WithCancellation(ct))
            {
                Assert.Equal("outer-user", RudderStackAI.CurrentContext?.UserId);
                Assert.Null(RudderStackAI.CurrentInteraction);
            }
            Assert.Equal("outer-user", RudderStackAI.CurrentContext?.UserId);
        }

        var limits = inner.Tracks.Where(t => t.Event == "ai_limit_reached").ToList();
        Assert.Equal(2, limits.Count);
        Assert.All(limits, t => Assert.Equal("stream-user", t.UserId));
        Assert.DoesNotContain(outer.Tracks, t => t.Event == "ai_limit_reached");
    }

    [Fact]
    public async Task InteractionBind_StreamReadAfterScopeEnds_UsesTheBindSiteContext()
    {
        var outer = new TestClient();
        var inner = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = outer);
        var ct = TestContext.Current.CancellationToken;

        static async IAsyncEnumerable<int> Source()
        {
            await Task.Yield();
            RudderStackAI.TrackLimitReached(new() { LimitType = "credits" });
            yield return 1;
        }

        IAsyncEnumerable<int>? bound = null;
        await RudderStackAI.RunInteractionAsync(new() { UserId = "stream-user", Analytics = inner }, interaction =>
        {
            bound = interaction.Bind(Source());
            return Task.CompletedTask;
        });
        await foreach (var _ in bound!.WithCancellation(ct)) { }

        var (userId, _, _, _) = Assert.Single(inner.Tracks, t => t.Event == "ai_limit_reached");
        Assert.Equal("stream-user", userId);
        Assert.DoesNotContain(outer.Tracks, t => t.Event == "ai_limit_reached");
    }

    [Fact]
    public async Task ExitFlush_AfterFlushWithZeroTimeout_StillFlushesTheClient()
    {
        var handlers = new List<EventHandler>();
        ExitFlush.Subscribe = handlers.Add;
        var client = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = client);
        Emitter.Emit(new TrackEnvelope("ai_user_action", new JsonObject { ["interaction_id"] = "i1" }, null, "u1", null, DateTimeOffset.UnixEpoch, "manual", null), default);

        await RudderStackAI.FlushAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
        Assert.Equal(0, client.Flushes);

        Assert.Single(handlers)(null, EventArgs.Empty);
        Assert.Equal(1, client.Flushes);
    }

    [Fact]
    public async Task ExitFlush_AfterZeroTimeoutFlushWithNothingUnflushed_DoesNotFlushTheClient()
    {
        var handlers = new List<EventHandler>();
        ExitFlush.Subscribe = handlers.Add;
        var client = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = client);
        Emitter.Emit(new TrackEnvelope("ai_user_action", new JsonObject { ["interaction_id"] = "i1" }, null, "u1", null, DateTimeOffset.UnixEpoch, "manual", null), default);
        await RudderStackAI.FlushAsync(null, TestContext.Current.CancellationToken);
        var flushes = client.Flushes;

        await RudderStackAI.FlushAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
        Assert.False(FlushCoordinator.Unflushed);

        Assert.Single(handlers)(null, EventArgs.Empty);
        Assert.Equal(flushes, client.Flushes);
    }

    [Fact]
    public async Task UnfinishedFlush_WithASendDuringIt_LeavesExitFlushArmed()
    {
        RudderStackAI.Configure(o => o.Analytics = new TestClient());
        var never = new TaskCompletionSource();
        FlushCoordinator.TrackPending(never.Task);

        var flush = RudderStackAI.FlushAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
        Emitter.Emit(new TrackEnvelope("ai_user_action", new JsonObject { ["interaction_id"] = "i1" }, null, "u1", null, DateTimeOffset.UnixEpoch, "manual", null), default);
        await flush;

        Assert.True(FlushCoordinator.Unflushed);
        never.SetResult();
    }
}
