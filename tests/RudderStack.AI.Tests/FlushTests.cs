extern alias Rudder;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using RudderStack.AI.Testing;
using Rudder::RudderStack;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class FlushTests : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);
    private readonly List<string> warnings = [];
    private readonly List<(Exception Error, ErrorInfo Info)> errors = [];
    private readonly List<EventHandler> exitHandlers = [];
    private readonly ManualResetEventSlim gate = new();

    public FlushTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
        DebugLog.Sink = _ => { };
        ExitFlush.Subscribe = exitHandlers.Add;
        RudderStackAI.Configure(o => o.OnError = (e, i) =>
        {
            lock (errors) errors.Add((e, i));
        });
    }

    public void Dispose()
    {
        gate.Set();
        gate.Dispose();
        RudderStackAI.ResetForTests();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Flush_NoClients_ReturnsTrue()
    {
        Assert.True(await RudderStackAI.FlushAsync(ct: Ct));
        Assert.True(RudderStackAI.Flush());
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Flush_RealRudderClient_DrainsWholeQueue()
    {
        using var plane = new LocalDataPlane();
        using var client = new RudderClient("write-key", new RudderConfig(dataPlaneUrl: plane.Url, flushAt: 2, flushInterval: 3600));
        RudderStackAI.Configure(o => o.Analytics = client);
        for (var i = 0; i < 7; i++) Emitter.Emit(Envelope($"i{i}"), default);
        Assert.Equal(0, plane.Requests);

        Assert.True(await RudderStackAI.FlushAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(4, plane.Requests); // batches of FlushAt = 2: the whole queue, not one batch
        Assert.Equal(
            Enumerable.Range(0, 7).Select(i => $"i{i}"),
            plane.Events.Select(e => e["properties"]!["interaction_id"]!.GetValue<string>()));
        Assert.Equal("ai-sdk-dotnet", plane.Events[0]["context"]!["wrapperLibrary"]!["name"]!.GetValue<string>());
        Assert.False(FlushCoordinator.Unflushed);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Flush_BlockingClientPastDeadline_ReturnsFalseAndReportsTimeout()
    {
        var client = new TestClient { OnFlush = () => gate.Wait() };
        RudderStackAI.Configure(o => o.Analytics = client);
        var watch = Stopwatch.StartNew();

        Assert.False(await RudderStackAI.FlushAsync(Short, Ct));

        Assert.InRange(watch.Elapsed, Short - TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5));
        var (error, info) = Assert.Single(errors);
        Assert.Equal(new ErrorInfo(ErrorKind.FlushTimeout, "flush", null), info);
        Assert.Equal(ErrorKind.FlushTimeout, Assert.IsType<RudderStackAIException>(error).Kind);
    }

    [Fact]
    public async Task Flush_ClientThrows_OnErrorGetsOriginalException_ReturnsFalse()
    {
        var boom = new InvalidOperationException("data plane said no");
        var failing = new TestClient { OnFlush = () => throw boom };
        var healthy = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = failing);
        Emitter.Emit(Envelope("i1"), new EmitSource(healthy));

        Assert.False(await RudderStackAI.FlushAsync(ct: Ct));

        var (error, info) = Assert.Single(errors);
        Assert.Same(boom, error);
        Assert.Equal(new ErrorInfo(ErrorKind.FlushFailed, "flush", null), info);
        Assert.Equal(1, healthy.Flushes);
    }

    [Fact]
    public async Task Flush_FailureAfterDeadline_StillReported()
    {
        var boom = new InvalidOperationException("late");
        var client = new TestClient
        {
            OnFlush = () =>
            {
                gate.Wait();
                throw boom;
            },
        };
        RudderStackAI.Configure(o => o.Analytics = client);

        Assert.False(await RudderStackAI.FlushAsync(Short, Ct));
        Assert.Equal([ErrorKind.FlushTimeout], Kinds());

        gate.Set();
        await WaitUntil(() => Kinds().Count == 2);
        Assert.Equal([ErrorKind.FlushTimeout, ErrorKind.FlushFailed], Kinds());
        lock (errors) Assert.Same(boom, errors[1].Error);
    }

    [Fact]
    public async Task Flush_AwaitsPendingWorkBeforeClients()
    {
        var client = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = client);
        var work = new TaskCompletionSource();
        FlushCoordinator.TrackPending(work.Task);

        var flush = RudderStackAI.FlushAsync(TimeSpan.FromSeconds(10), Ct);
        await Task.Delay(100, Ct);
        Assert.False(flush.IsCompleted);
        Assert.Equal(0, client.Flushes);

        work.SetResult();
        Assert.True(await flush);
        Assert.Equal(1, client.Flushes);
    }

    [Fact]
    public async Task Flush_PendingWorkPastDeadline_ReturnsFalseAndReportsTimeout()
    {
        RudderStackAI.Configure(o => o.Analytics = new TestClient());
        FlushCoordinator.TrackPending(new TaskCompletionSource().Task);

        Assert.False(await RudderStackAI.FlushAsync(Short, Ct));

        Assert.Equal([ErrorKind.FlushTimeout], Kinds());
    }

    [Fact]
    public async Task RememberedClients_PastMaxMapEntries_OldestDropped_ReportsLimitReached()
    {
        RudderStackAI.Configure(o => o.Limits = new Limits(MaxMapEntries: 2));
        TestClient[] clients = [new(), new(), new()];

        foreach (var client in clients) Emitter.Emit(Envelope("i1"), new EmitSource(client));
        Assert.True(await RudderStackAI.FlushAsync(ct: Ct));

        var (error, info) = Assert.Single(errors);
        Assert.Equal(new ErrorInfo(ErrorKind.LimitReached, "clients", null), info);
        Assert.Contains("MaxMapEntries (2)", error.Message, StringComparison.Ordinal);
        Assert.Equal([0, 1, 1], clients.Select(c => c.Flushes));
    }

    [Fact]
    public async Task RememberedClients_AppDropsClient_NotRootedBySdk()
    {
        var dropped = SendThroughClientThenDropIt();

        for (var i = 0; i < 10 && dropped.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(dropped.IsAlive);
        Assert.True(await RudderStackAI.FlushAsync(ct: Ct));
    }

    [Fact]
    public void ExitFlush_SubscribedOnceAfterFirstSend()
    {
        var client = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = client);
        Assert.Empty(exitHandlers);

        Emitter.Emit(Envelope("i1"), default);
        Emitter.Emit(Envelope("i2"), default);

        var onExit = Assert.Single(exitHandlers);
        onExit(null, EventArgs.Empty);
        Assert.Equal(1, client.Flushes);
        onExit(null, EventArgs.Empty); // nothing sent since
        Assert.Equal(1, client.Flushes);
    }

    [Fact]
    public void ExitFlush_Off_NotSubscribed()
    {
        RudderStackAI.Configure(o =>
        {
            o.Analytics = new TestClient();
            o.FlushOnExit = false;
        });

        Emitter.Emit(Envelope("i1"), default);

        Assert.Empty(exitHandlers);
    }

    [Fact]
    public void ExitFlush_ClientDisposed_Swallowed()
    {
        var client = new RudderClient("write-key", new RudderConfig(dataPlaneUrl: "http://127.0.0.1:9", send: false));
        RudderStackAI.Configure(o => o.Analytics = client);
        Emitter.Emit(Envelope("i1"), default);
        client.Dispose();

        Assert.Throws<ObjectDisposedException>(client.Flush);
        Assert.Single(exitHandlers)(null, EventArgs.Empty);

        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ExitFlush_BlockingClient_BoundedByTwoSeconds()
    {
        var client = new TestClient { OnFlush = () => gate.Wait() };
        RudderStackAI.Configure(o => o.Analytics = client);
        Emitter.Emit(Envelope("i1"), default);
        var watch = Stopwatch.StartNew();

        Assert.Single(exitHandlers)(null, EventArgs.Empty);

        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(3));
        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    // --- helpers

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SendThroughClientThenDropIt()
    {
        var client = new Recorder();
        Emitter.Emit(Envelope("i1"), new EmitSource(client));
        Assert.Single(client.Tracks);
        return new WeakReference(client);
    }

    private List<ErrorKind> Kinds()
    {
        lock (errors) return [.. errors.Select(e => e.Info.Kind)];
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10, Ct);
        Assert.True(condition());
    }

    private static TrackEnvelope Envelope(string interactionId) =>
        new("ai_user_action", new JsonObject { ["interaction_id"] = interactionId }, null, "u1", null, DateTimeOffset.UnixEpoch, "manual", null);
}
