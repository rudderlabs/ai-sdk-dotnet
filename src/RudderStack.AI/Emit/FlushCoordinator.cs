extern alias Rudder;

using System.Runtime.CompilerServices;
using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// The RudderStack clients the SDK sent through (weakly held, at most <see cref="Limits.MaxMapEntries"/>), the SDK's
/// own pending work, and <see cref="RudderStackAI.FlushAsync"/> over both.
/// </summary>
internal static class FlushCoordinator
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    // Task.Delay's longest timer.
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private static readonly object Gate = new();
    private static readonly object Seen = new();
    private static readonly LinkedList<WeakReference<IRudderAnalyticsClient>> Clients = new();
    private static readonly ConditionalWeakTable<IRudderAnalyticsClient, object> Remembered = [];
    private static readonly HashSet<Task> Pending = [];
    private static int unflushed;

    /// <summary>An event was sent since the last flush began; the exit flush runs only then.</summary>
    internal static bool Unflushed
    {
        get => Volatile.Read(ref unflushed) != 0;
        set => Volatile.Write(ref unflushed, value ? 1 : 0);
    }

    /// <summary>Remembers <paramref name="client"/> for flushes; past the limit the oldest is forgotten.</summary>
    internal static void Remember(IRudderAnalyticsClient client)
    {
        // The table is thread-safe: every send after the first skips the lock.
        if (Remembered.TryGetValue(client, out _)) return;
        int max;
        var evicted = false;
        lock (Gate)
        {
            if (Remembered.TryGetValue(client, out _)) return;
            max = RudderStackAI.Options.Limits.MaxMapEntries;
            if (Clients.Count >= max) Prune();
            while (Clients.Count >= max)
            {
                // One is remembered again when the SDK next sends through it.
                if (Clients.First!.Value.TryGetTarget(out var oldest)) Remembered.Remove(oldest);
                Clients.RemoveFirst();
                evicted = true;
            }
            Remembered.Add(client, Seen);
            Clients.AddLast(new WeakReference<IRudderAnalyticsClient>(client));
        }
        if (evicted)
        {
            ErrorReporter.Report(ErrorKind.LimitReached, "clients", new RudderStackAIException(
                ErrorKind.LimitReached, $"more than Limits.MaxMapEntries ({max}) RudderStack clients; Flush forgets the oldest"));
        }
    }

    /// <summary>SDK work (a classification, an evaluation) that a flush waits for before flushing the clients.</summary>
    internal static void TrackPending(Task work)
    {
        lock (Gate) Pending.Add(work);
        work.ContinueWith(
            static done =>
            {
                _ = done.Exception; // observed: the work reports its own failures
                lock (Gate) Pending.Remove(done);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Waits for pending work, then flushes every remembered client and the configured one on the thread pool, all
    /// within one deadline. Never throws. <paramref name="report"/> false (the exit flush) reports nothing.
    /// </summary>
    internal static Task<bool> FlushAsync(TimeSpan? timeout, CancellationToken ct, string where = "flush", bool report = true) =>
        FlushCore(timeout, where, report, PendingFinished, Live, ct);

    /// <summary>
    /// A task's flush (Node <c>aiTask</c>): waits only for <paramref name="own"/> (its interaction's background work), then
    /// flushes only <paramref name="client"/>, all within one deadline. Never throws.
    /// </summary>
    internal static Task<bool> FlushScopedAsync(TimeSpan? timeout, string where, Task own, IRudderAnalyticsClient? client) =>
        FlushCore(
            timeout,
            where,
            true,
            async expired => await Task.WhenAny(own, expired).ConfigureAwait(false) == own,
            () => client is null ? [] : [client],
            CancellationToken.None);

    private static async Task<bool> FlushCore(
        TimeSpan? timeout,
        string where,
        bool report,
        Func<Task, Task<bool>> wait,
        Func<List<IRudderAnalyticsClient>> clients,
        CancellationToken ct)
    {
        var limit = timeout is { } t && t >= TimeSpan.Zero ? t : DefaultTimeout;
        var failures = new Failures(where, report);
        var rearm = false; // whether the flush cleared a set Unflushed, to restore it if unfinished
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (clients == Live) rearm = Interlocked.Exchange(ref unflushed, 0) != 0;
            var expired = Task.Delay(limit < MaxDelay ? limit : MaxDelay, RudderStackAI.Clock, stop.Token);
            var finished = await wait(expired).ConfigureAwait(false);
            if (clients == Live && RudderStackAI.Options.Analytics is { } configured) Remember(configured);
            var flushed = await Task.WhenAll(clients().Select(c => FlushClient(c, expired, failures))).ConfigureAwait(false);
            var done = finished && flushed.All(f => f);
            // Cleared at the start so a send during the flush re-arms it; restored only if it was set before, when a
            // timeout or cancellation stopped a client flush.
            if (!done && rearm) Unflushed = true;
            if (!done && report && !ct.IsCancellationRequested)
            {
                ErrorReporter.Report(ErrorKind.FlushTimeout, where, new RudderStackAIException(
                    ErrorKind.FlushTimeout, $"flush did not finish within {(long)limit.TotalMilliseconds} ms; events still queued are sent later"));
            }
            // A timeout never hides a client's own Flush error: both are reported.
            return failures.Close() && done;
        }
        catch (Exception ex)
        {
            if (rearm) Unflushed = true;
            if (report) ErrorReporter.Report(ErrorKind.Internal, where, ex);
            return false;
        }
        finally
        {
            failures.Close();
            await stop.CancelAsync().ConfigureAwait(false); // stops the deadline's timer
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Clients.Clear();
            Remembered.Clear();
            Pending.Clear();
        }
        Unflushed = false;
    }

    // Pending work as it stands, and any added while waiting, until none is left (true) or the deadline passes.
    private static async Task<bool> PendingFinished(Task expired)
    {
        while (true)
        {
            Task[] pending;
            lock (Gate) pending = [.. Pending.Where(p => !p.IsCompleted)];
            if (pending.Length == 0) return true;
            if (expired.IsCompleted) return false;
            await Task.WhenAny([.. pending, expired]).ConfigureAwait(false);
        }
    }

    private static List<IRudderAnalyticsClient> Live()
    {
        lock (Gate)
        {
            Prune();
            var live = new List<IRudderAnalyticsClient>(Clients.Count);
            foreach (var reference in Clients)
            {
                if (reference.TryGetTarget(out var client)) live.Add(client);
            }
            return live;
        }
    }

    // Called under Gate.
    private static void Prune()
    {
        for (var node = Clients.First; node is not null;)
        {
            var next = node.Next;
            if (!node.Value.TryGetTarget(out _)) Clients.Remove(node);
            node = next;
        }
    }

    // RudderClient.Flush blocks until its whole queue is sent; past the deadline it keeps running, and a later failure
    // is still reported.
    private static async Task<bool> FlushClient(IRudderAnalyticsClient client, Task expired, Failures failures)
    {
        if (expired.IsCompleted) return false;
        var work = Task.Run(() =>
        {
            try
            {
                client.Flush();
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        });
        return await Task.WhenAny(work, expired).ConfigureAwait(false) == work;
    }

    /// <summary>Client Flush errors: the first is reported unchanged when the flush ends, later ones as they come.</summary>
    private sealed class Failures(string where, bool report)
    {
        private readonly List<Exception> items = [];
        private bool closed;

        internal void Add(Exception error)
        {
            lock (items)
            {
                if (!closed)
                {
                    items.Add(error);
                    return;
                }
            }
            if (report) ErrorReporter.Report(ErrorKind.FlushFailed, where, error);
        }

        /// <summary>True when no client failed; else reports the first (the app's own later Flush finds an empty queue).</summary>
        internal bool Close()
        {
            Exception? first;
            lock (items)
            {
                closed = true;
                first = items.FirstOrDefault();
                items.Clear();
            }
            if (first is null) return true;
            if (report) ErrorReporter.Report(ErrorKind.FlushFailed, where, first);
            return false;
        }
    }
}
