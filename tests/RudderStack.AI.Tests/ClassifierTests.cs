using Microsoft.Extensions.Time.Testing;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ClassifierTests : IDisposable
{
    private static readonly Task<ClassifyResult?> Resolved =
        Task.FromResult<ClassifyResult?>(new ClassifyResult { Intent = "order_status", Outcome = Outcomes.Resolved });

    private readonly List<string> warnings = [];
    private readonly List<(Exception Error, ErrorInfo Info)> errors = [];
    private readonly FakeTimeProvider clock = new();
    private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ClassifierTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose()
    {
        gate.TrySetResult();
        RudderStackAI.ResetForTests();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Recorder Configure(Action<AIOptions> configure) => Captured.Configure(o =>
    {
        o.OnError = (e, i) =>
        {
            lock (errors) errors.Add((e, i));
        };
        configure(o);
    });

    private static ClassifierOptions Classifier(Func<ClassifyTurn, CancellationToken, Task<ClassifyResult?>>? classify = null) =>
        new() { Classify = classify ?? ((_, _) => Resolved), Intents = ["order_status"] };

    private static void Answer(string? prompt = "Where is my order?", string? answer = "It shipped.", InteractionOptions? options = null)
    {
        var interaction = RudderStackAI.StartInteraction((options ?? new InteractionOptions()) with { UserId = "u", PromptText = prompt });
        interaction.End(new EndOptions { ResponseText = answer });
    }

    // Advances the fake clock until the work that waits on it finishes.
    private async Task TimeOutAsync(Task<bool> flush)
    {
        while (!flush.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(6));
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task Classifier_QueueFull_DropsWithWarning()
    {
        RudderStackAI.Clock = clock; // the blocked classifications must not time out meanwhile
        var started = 0;
        var recorder = Configure(o => o.Classifier = Classifier(async (_, _) =>
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return new ClassifyResult { Intent = "order_status", Outcome = Outcomes.Resolved };
        }));

        for (var i = 0; i < BackgroundRunner.MaxInFlight + BackgroundRunner.MaxQueued + 5; i++) Answer();

        Assert.Single(warnings, w => w.Contains("queue full", StringComparison.Ordinal));
        SpinWait.SpinUntil(() => Volatile.Read(ref started) == BackgroundRunner.MaxInFlight, TimeSpan.FromSeconds(10));
        Assert.Equal(BackgroundRunner.MaxInFlight, Volatile.Read(ref started));

        gate.SetResult();
        Assert.True(await RudderStackAI.FlushAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(BackgroundRunner.MaxInFlight + BackgroundRunner.MaxQueued, recorder.Named("ai_interaction_classified").Count);
        Assert.Equal(BackgroundRunner.MaxInFlight + BackgroundRunner.MaxQueued, started);
    }

    [Fact]
    public async Task Classifier_QueueFull_WarnsAgainAfterAMinute()
    {
        RudderStackAI.Clock = clock;
        Configure(o => o.Classifier = Classifier(async (_, _) =>
        {
            await gate.Task;
            return null;
        }) with
        { Timeout = TimeSpan.FromMinutes(2) });
        for (var i = 0; i < BackgroundRunner.MaxInFlight + BackgroundRunner.MaxQueued + 2; i++) Answer();
        Assert.Single(warnings, w => w.Contains("queue full", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(61));
        Answer();

        Assert.Equal(2, warnings.Count(w => w.Contains("queue full", StringComparison.Ordinal)));
        gate.SetResult();
        await RudderStackAI.FlushAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [Fact]
    public async Task Evaluator_Timeout_NoEvent()
    {
        RudderStackAI.Clock = clock;
        var started = new TaskCompletionSource();
        var recorder = Configure(o => o.Evaluator = new EvaluatorOptions
        {
            Evaluate = (_, _) =>
            {
                started.TrySetResult();
                return gate.Task.ContinueWith<IReadOnlyList<Score>?>(_ => [new Score { EvaluationName = "late", ScoreValue = 1, Evaluator = "code" }], Ct);
            },
        });
        Answer();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await TimeOutAsync(RudderStackAI.FlushAsync(TimeSpan.FromMinutes(10), Ct));

        Assert.Empty(recorder.Named("ai_interaction_scored"));
        var (error, info) = Assert.Single(errors);
        Assert.IsType<TimeoutException>(error);
        Assert.Equal(ErrorKind.UserCallback, info.Kind);
        Assert.Equal("evaluation", info.Where);
        gate.SetResult();
    }

    [Fact]
    public async Task Classifier_Timeout_NoEvent_TokenCancelled()
    {
        RudderStackAI.Clock = clock;
        var cancelled = new TaskCompletionSource();
        var recorder = Configure(o => o.Classifier = Classifier(async (_, ct) =>
        {
            ct.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        }));
        Answer();

        await TimeOutAsync(RudderStackAI.FlushAsync(TimeSpan.FromMinutes(10), Ct));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Empty(recorder.Named("ai_interaction_classified"));
        Assert.IsType<TimeoutException>(Assert.Single(errors).Error);
    }

    [Fact]
    public async Task ShutdownAsync_StopsQueueingClassifications()
    {
        // ShutdownAsync (Task 11) sets this flag; the runner honours it.
        var calls = 0;
        var recorder = Configure(o =>
        {
            o.Classifier = Classifier((_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Resolved;
            });
            o.Evaluator = new EvaluatorOptions { Evaluate = (_, _) => Task.FromResult<IReadOnlyList<Score>?>(null) };
        });
        Answer();
        await RudderStackAI.FlushAsync(ct: Ct);
        Assert.Equal(1, calls);

        BackgroundRunner.ShuttingDown = true;
        Answer();
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.Equal(1, calls);
        Assert.Single(recorder.Named("ai_interaction_classified"));
        Assert.Equal(2, recorder.Named("ai_response_received").Count);
    }

    [Fact]
    public async Task Background_FaultedTasks_NeverUnobserved()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved) unobserved.AddRange(e.Exception.Flatten().InnerExceptions.OfType<FaultMarker>());
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            RudderStackAI.Clock = clock;
            var client = new TestClient { OnFlush = () => throw new FaultMarker(), OnTrack = null };
            Configure(o =>
            {
                o.Analytics = client;
                o.Classifier = Classifier((turn, _) => turn.Prompt == "async" ? Fault(gate.Task) : turn.Prompt == "sync" ? throw new FaultMarker() : Resolved);
                o.Evaluator = new EvaluatorOptions { Evaluate = (_, _) => throw new FaultMarker() };
            });
            Answer("sync");
            Answer("async");
            Answer("plain");
            // The async one times out and is abandoned; it faults afterwards, unseen by anyone but the runner.
            await TimeOutAsync(RudderStackAI.FlushAsync(TimeSpan.FromMinutes(10), Ct));
            gate.SetResult();
            client.OnTrack = () => throw new FaultMarker();
            Answer("plain");
            Assert.False(await RudderStackAI.FlushAsync(TimeSpan.FromMinutes(10), Ct)); // the client's own Flush throws

            await Task.Delay(100, Ct);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task Interaction_NoClassifierConfigured_DoesNotRetainPromptOrAnswer()
    {
        Configure(_ => { });
        var plain = RudderStackAI.StartInteraction(new() { UserId = "u", PromptText = "secret prompt" });
        plain.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputText = "secret answer", InputMessages = new object[] { new { role = "user", content = "x" } } });
        Assert.Equal((null, null, null), plain.KeptText);
        plain.End(new EndOptions { ResponseText = "secret answer" });
        await RudderStackAI.FlushAsync(ct: Ct);

        // A classifier is configured, but this interaction is not classified: the SDK's own (system) interaction.
        RudderStackAI.Configure(o => o.Classifier = Classifier());
        var system = RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system", PromptText = "secret prompt" });
        system.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputText = "secret answer" });
        Assert.Equal((null, null, null), system.KeptText);
        var explicitOff = RudderStackAI.StartInteraction(new() { UserId = "u", Classify = false, PromptText = "secret prompt" });
        Assert.Equal((null, null, null), explicitOff.KeptText);

        // Kept while a classifier will run, and gone once the answer ends.
        var classified = RudderStackAI.StartInteraction(new() { UserId = "u", PromptText = "where is it?" });
        classified.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputText = "on its way" });
        Assert.Equal(("where is it?", "on its way"), (classified.KeptText.Prompt, classified.KeptText.Answer));
        classified.End();
        Assert.Equal((null, null, null), classified.KeptText);
        await RudderStackAI.FlushAsync(ct: Ct);
    }

    [Fact]
    public async Task Classifier_SkipsErroredAndEphemeralInteractions()
    {
        var calls = 0;
        var recorder = Configure(o => o.Classifier = Classifier((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Resolved;
        }));

        var failed = RudderStackAI.StartInteraction(new() { UserId = "u", PromptText = "p" });
        failed.End(new EndOptions { Status = ResponseStatuses.Error, ErrorType = "api_error", ResponseText = "partial" });
        var ephemeral = RudderStackAI.InteractionForCall(null, "openai").Interaction;
        ephemeral.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputText = "an answer" });
        ephemeral.End();
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.Equal(0, calls);
        Assert.Empty(recorder.Named("ai_interaction_classified"));
    }

    [Fact]
    public async Task Classifier_TurnHasPromptAnswerToolsAndHistoryWithinTheCap()
    {
        ClassifyTurn? seen = null;
        var evaluated = new TaskCompletionSource<EvaluationTurn>();
        Configure(o =>
        {
            o.Classifier = Classifier((turn, _) =>
            {
                seen = turn;
                return Resolved;
            });
            o.Evaluator = new EvaluatorOptions
            {
                Evaluate = (turn, _) =>
                {
                    evaluated.TrySetResult(turn);
                    return Task.FromResult<IReadOnlyList<Score>?>(null);
                },
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", ConversationId = "conv", InteractionId = "int" });
        interaction.RecordToolCall(new ToolCall { Id = "1", Name = "lookup" });
        interaction.RecordToolCall(new ToolCall { Id = "2", Name = "lookup" });
        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            OutputText = new string('a', 20_000),
            InputMessages = new object[]
            {
                new { role = "system", content = "be nice" },
                new { role = "user", content = new string('h', 9000) },
                new { role = "assistant", content = new object[] { new { type = "text", text = "hi" }, new { type = "tool_use", text = "hidden" } } },
                new { role = "tool", content = "tool output" },
                new { role = "user", content = "Where is my order?" },
            },
        });
        interaction.End();
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.NotNull(seen);
        Assert.Equal(("int", "conv"), (seen.InteractionId, seen.ConversationId));
        Assert.Equal("Where is my order?", seen.Prompt);
        Assert.Equal(ClassifierRunner.TurnCharCap / 3, seen.Answer!.Length);
        Assert.Contains('…', seen.Answer);
        Assert.Equal(["lookup"], seen.ToolNames);
        Assert.Equal(["user", "assistant"], seen.History.Select(m => m.Role));
        Assert.Equal("hi", seen.History[1].Content);
        Assert.True(seen.History.Sum(m => m.Content.Length) + seen.Prompt!.Length + seen.Answer.Length <= ClassifierRunner.TurnCharCap);
        Assert.Equal(["order_status"], seen.Intents);
        Assert.Equal(Outcomes.Defaults, seen.Outcomes);
        Assert.Equal("Where is my order?", (await evaluated.Task).Prompt);
    }

    public static TheoryData<string, string?> Summaries() => new()
    {
        { "User jane@example.com asked where the refund is. They were polite.", "User [email] asked where the refund is." },
        { new string('x', 400), new string('x', ClassifierRunner.SummaryChars) },
        { string.Concat(Enumerable.Repeat("😀", 300)), string.Concat(Enumerable.Repeat("😀", ClassifierRunner.SummaryChars)) },
        { string.Join(' ', Enumerable.Range(0, 40).Select(i => "w" + i)), string.Join(' ', Enumerable.Range(0, 25).Select(i => "w" + i)) },
        // Masked first, then cut: a token longer than its mask cannot push the summary over the limit.
        { new string('x', 270) + " " + string.Concat(Enumerable.Repeat("a@b.co ", 3)), new string('x', 270) + " [email] [" },
    };

    [Theory]
    [MemberData(nameof(Summaries))]
    public void SummaryOf_OneSentenceWordsAndCodePointsCapped(string raw, string? expected)
    {
        Configure(_ => { });
        Assert.Equal(expected, ClassifierRunner.SummaryOf(raw));
    }

    [Fact]
    public async Task Classifier_IntentSummaryOff_IsWithheld()
    {
        var recorder = Configure(o =>
        {
            o.CaptureContent = new CaptureContentPolicy { IntentSummary = false };
            o.Classifier = Classifier((_, _) => Task.FromResult<ClassifyResult?>(new ClassifyResult { Intent = "order_status", Outcome = "resolved", IntentSummary = "Asked where it is." }));
        });
        Answer();
        await RudderStackAI.FlushAsync(ct: Ct);

        var p = Assert.Single(recorder.Named("ai_interaction_classified"));
        Assert.False(p.ContainsKey("intent_summary"));
        Assert.Equal("custom", (string?)p["classifier"]);
    }

    [Fact]
    public async Task Classifier_RunsOutsideTheInteraction()
    {
        Interaction? inside = null;
        var untracked = false;
        Configure(o => o.Classifier = Classifier((_, _) =>
        {
            inside = RudderStackAI.CurrentInteraction;
            untracked = Ambient.Untracked.Value;
            return Resolved;
        }));

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u", PromptText = "p" }, i =>
        {
            i.End(new EndOptions { ResponseText = "a" });
            return Task.CompletedTask;
        });
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.Null(inside);
        Assert.True(untracked);
    }

    [Fact]
    public void Configure_InvalidClassifier_ThrowsAndLeavesTheOldOne()
    {
        var list = new List<string> { "a" };
        RudderStackAI.Configure(o => o.Classifier = new ClassifierOptions { Classify = (_, _) => Resolved, Intents = list });
        var before = RudderStackAI.Options.Classifier;

        Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o => o.Classifier = Classifier() with { Intents = [] }));
        Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o => o.Classifier = Classifier() with { Outcomes = ["ok", ""] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RudderStackAI.Configure(o => o.Classifier = Classifier() with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => RudderStackAI.Configure(o => o.Evaluator = new EvaluatorOptions { Evaluate = null! }));

        Assert.Same(before, RudderStackAI.Options.Classifier);
        list.Add("changed later");
        Assert.Equal(["a"], RudderStackAI.Options.Classifier!.Intents);
    }

    [Fact]
    public async Task Evaluator_InvalidScoresDropped_ExplanationGatedAndMasked()
    {
        var recorder = Configure(o =>
        {
            o.CaptureContent = new CaptureContentPolicy { ScoreExplanation = true };
            o.Evaluator = new EvaluatorOptions
            {
                Evaluate = (_, _) => Task.FromResult<IReadOnlyList<Score>?>(
                [
                    new Score { EvaluationName = "ok", ScoreValue = 0.5, Evaluator = "model", Explanation = "mail jane@example.com" },
                    new Score { EvaluationName = "no_value", Evaluator = "model" },
                    new Score { EvaluationName = "bad_kind", ScoreValue = 1, Evaluator = "robot" },
                    new Score { EvaluationName = "nan", ScoreValue = double.NaN, ScoreLabel = "x", Evaluator = "code" },
                ]),
            };
        });
        Answer();
        await RudderStackAI.FlushAsync(ct: Ct);

        var scores = recorder.Named("ai_interaction_scored");
        Assert.Equal(["ok", "nan"], scores.Select(s => (string?)s["evaluation_name"]));
        Assert.Equal("mail [email]", (string?)scores[0]["explanation"]);
        Assert.False(scores[1].ContainsKey("score_value"));
        Assert.Equal(2, warnings.Count(w => w.Contains("ai_interaction_scored dropped", StringComparison.Ordinal)));
    }

    private static Task<ClassifyResult?> Fault(Task wait) => wait.ContinueWith<ClassifyResult?>(_ => throw new FaultMarker(), TaskScheduler.Default);

    private sealed class FaultMarker : Exception;
}
