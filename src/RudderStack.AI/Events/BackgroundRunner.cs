namespace RudderStack.AI;

/// <summary>
/// Runs the classifier's and evaluator's work after an answer: at most 16 jobs at once and 1000 waiting (Node
/// <c>enqueue</c>), each outside every interaction and untracked. Never blocks or throws; every job is registered with
/// <see cref="FlushCoordinator.TrackPending"/> and its failures are reported, so no task faults unobserved.
/// </summary>
internal static class BackgroundRunner
{
    internal const int MaxInFlight = 16;
    internal const int MaxQueued = 1000;
    internal static readonly TimeSpan DropWarningEvery = TimeSpan.FromSeconds(60);

    private static readonly object Gate = new();
    private static readonly Queue<Func<Task>> Queue = new();
    private static int inFlight;
    private static int generation; // bumped by ResetForTests: jobs of an earlier generation never touch the counter
    private static int shuttingDown;

    /// <summary>
    /// Set once <c>ShutdownAsync</c> starts: no new work is queued afterwards. Work already queued or running finishes.
    /// Flipped under the admission lock, so every job admitted before it is registered for the flush that follows.
    /// </summary>
    internal static bool ShuttingDown
    {
        get => Volatile.Read(ref shuttingDown) != 0;
        set
        {
            lock (Gate) Volatile.Write(ref shuttingDown, value ? 1 : 0);
        }
    }

    /// <summary>Admits immediately running adapter work under the same shutdown lock as queued jobs.</summary>
    internal static bool TrackPending(Func<Task> job)
    {
        lock (Gate)
        {
            if (ShuttingDown) return false;
            FlushCoordinator.TrackPending(job());
            return true;
        }
    }

    /// <summary>Queues <paramref name="job"/>; null when it was dropped (shutting down, or the queue is full).</summary>
    internal static Task? Enqueue(Func<Task> job)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The job runs with the context of the request that queued it, never that of whichever job dispatches it.
        var context = Ambient.Context.Value;
        bool full = false, rejected;
        lock (Gate)
        {
            rejected = ShuttingDown;
            if (!rejected)
            {
                full = Queue.Count >= MaxQueued;
                if (!full)
                {
                    Queue.Enqueue(async () =>
                    {
                        try
                        {
                            Ambient.Context.Value = context;
                            await job().ConfigureAwait(false);
                        }
                        finally
                        {
                            done.TrySetResult();
                        }
                    });
                    // Registered before the lock is released: a shutdown that follows waits for this job.
                    FlushCoordinator.TrackPending(done.Task);
                }
            }
        }
        if (rejected)
        {
            DebugLog.Write("shutting down; background work dropped");
            return null;
        }
        if (full)
        {
            Warnings.Once(
                "classify-dropped",
                $"classification and evaluation queue full ({MaxQueued} waiting); interactions are left unlabelled",
                DropWarningEvery);
            return null;
        }
        Pump();
        return done.Task;
    }

    /// <summary>Clears the interaction and span slots of this flow and marks it untracked: no wrapper or event sees the SDK's own work.</summary>
    internal static void Isolate()
    {
        Ambient.Interaction.Value = null;
        Ambient.Report.Value = null;
        Ambient.Span.Value = null;
        Ambient.Untracked.Value = true;
    }

    /// <summary>Waits for <paramref name="work"/> at most <paramref name="timeout"/> on the SDK clock; the work's token is cancelled then.</summary>
    /// <exception cref="TimeoutException">Time ran out. The abandoned work's later failure is observed.</exception>
    internal static async Task<T> WithTimeout<T>(Func<CancellationToken, Task<T>> work, TimeSpan timeout)
    {
        using var timerStop = new CancellationTokenSource();
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        var expired = Task.Delay(timeout, RudderStackAI.Clock, timerStop.Token);
        var task = Task.Run(() => work(token), CancellationToken.None);
        var winner = await Task.WhenAny(task, expired).ConfigureAwait(false);
        if (winner == task && !expired.IsCompleted)
        {
            stop.Dispose();
            await timerStop.CancelAsync().ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }
        // Observe before cancellation: app callbacks may throw or never return.
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        _ = CancelAndDispose(stop, task);
        throw new TimeoutException($"timed out after {(long)timeout.TotalMilliseconds} ms");
    }

    private static async Task CancelAndDispose(CancellationTokenSource stop, Task work)
    {
        try
        {
            try
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DebugLog.Write("background cancellation callback failed", ex);
            }
            try
            {
                await work.ConfigureAwait(false);
            }
            catch (Exception) { } // Already observed by WithTimeout.
        }
        finally
        {
            stop.Dispose();
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Queue.Clear();
            inFlight = 0;
            generation++;
        }
        ShuttingDown = false;
    }

    private static void Pump()
    {
        while (true)
        {
            Func<Task> job;
            int started;
            lock (Gate)
            {
                if (inFlight >= MaxInFlight || !Queue.TryDequeue(out job!)) return;
                inFlight++;
                started = generation;
            }
            _ = Task.Run(() => Run(job, started));
        }
    }

    // Never faults: the job reports its own failures, and this swallows the rest.
    private static async Task Run(Func<Task> job, int started)
    {
        try
        {
            Isolate();
            await job().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "background work", ex);
        }
        finally
        {
            lock (Gate)
            {
                if (started == generation) inFlight--;
            }
            Pump();
        }
    }
}
