using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RudderStack.AI;

public sealed partial class Interaction
{
    private static readonly TimeSpan ReportWait = TimeSpan.FromSeconds(5);
    private int bindings;
    private int openStreams;
    private int reports;
    private bool endAfterStreams;

    // Whether the interaction stays open until a bound stream finishes.
    internal bool IsBound
    {
        get
        {
            lock (gate) return field || bindings > 0;
        }

        private set;
    }

    /// <summary>
    /// Keeps the interaction open while the answer streams and ends it when <paramref name="stream"/> finishes
    /// (<c>cancelled</c> when the consumer stops early), not when your handler returns. Each read runs with this
    /// interaction current. The source's exception is rethrown unchanged.
    /// </summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="stream">The answer stream.</param>
    /// <returns>The same items.</returns>
    public IAsyncEnumerable<T> Bind<T>(IAsyncEnumerable<T> stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (gate) bindings++;
        return BindCore(stream);
    }

    // A tracked provider stream opened; call the returned action once its report is recorded.
    internal Action StreamOpened()
    {
        lock (gate) openStreams++;
        var done = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            bool end;
            lock (gate)
            {
                openStreams--;
                end = endAfterStreams && openStreams == 0;
                // A pause kept the run open: a resumed segment finalizes normally.
                if (end && pausedAt is not null)
                {
                    end = endAfterStreams = IsBound = false;
                }
            }
            if (end) EndCore(new EndOptions(), wait: false);
        };
    }

    // When tracked streams are still open, the interaction ends after the last one closes; true when deferred.
    internal bool EndAfterStreams()
    {
        lock (gate)
        {
            if (ended || openStreams == 0) return false;
            IsBound = endAfterStreams = true;
            return true;
        }
    }

    // After RunInteractionAsync's handler returned: a bound or tracked stream ends it later; a paused run stays open.
    internal void EndAfterRun()
    {
        if (!IsBound) EndAfterStreams();
        if (!IsBound && !Paused) EndCore(new EndOptions(), wait: false);
    }

    // A stream report in flight until disposed: End on another flow waits for it, at most 5 s.
    internal IDisposable BeginReport()
    {
        lock (gate) reports++;
        var previous = Ambient.Report.Value;
        Ambient.Report.Value = this;
        return new ReportScope(this, previous);
    }

    private void WaitForReports()
    {
        // Never on the report's own flow: it would wait for itself.
        if (Ambient.Report.Value == this) return;
        var waited = Stopwatch.StartNew();
        lock (gate)
        {
            while (reports > 0 && !ended)
            {
                var left = ReportWait - waited.Elapsed;
                if (left <= TimeSpan.Zero) return;
                Monitor.Wait(gate, left);
            }
        }
    }

    private async IAsyncEnumerable<T> BindCore<T>(IAsyncEnumerable<T> source, [EnumeratorCancellation] CancellationToken token = default)
    {
        var retired = 0;
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) == 0)
            {
                lock (gate) bindings--;
            }
        }
        var completed = false;
        IAsyncEnumerator<T> iterator;
        using (Activate()) iterator = source.GetAsyncEnumerator(token);
        try
        {
            while (true)
            {
                bool more;
                try
                {
                    // Activated per read: a value set inside an iterator does not survive its yield.
                    using (Activate()) more = await iterator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Retire();
                    EndWithError(ex);
                    throw;
                }
                if (!more) break;
                yield return iterator.Current;
            }
            completed = true;
        }
        finally
        {
            Retire();
            if (completed)
            {
                if (!Paused) EndCore(new EndOptions(), wait: false);
            }
            else
            {
                // The consumer stopped reading early: the client went away. Never waits for a report in flight.
                ClientGone();
                EndCore(new EndOptions { Status = "cancelled" }, wait: false);
            }
            try
            {
                await iterator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DebugLog.Write("error closing the bound stream: " + ex.GetType().Name);
            }
        }
    }

    private sealed class ReportScope(Interaction owner, Interaction? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Ambient.Report.Value = previous;
            lock (owner.gate)
            {
                owner.reports--;
                Monitor.PulseAll(owner.gate);
            }
        }
    }
}
