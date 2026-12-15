using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RudderStack.AI;

public sealed partial class Interaction
{
    private static readonly TimeSpan ReportWait = TimeSpan.FromSeconds(5);
    private int bindings;
    private int openStreams;
    private int reports;
    private int pricingReports;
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
        ChangeBindings(1);
        return BindCore(stream, Ambient.Context.Value);
    }

    // Takeover moves existing bindings atomically; later retirement follows the same owner.
    private void ChangeBindings(int delta)
    {
        var owner = this;
        while (true)
        {
            lock (owner.gate)
            {
                if (owner.successor is not { } next)
                {
                    owner.bindings += delta;
                    return;
                }
                owner = next;
            }
        }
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
        var scope = new ReportScope(this, Ambient.Report.Value);
        Ambient.Report.Value = scope;
        return scope;
    }

    private void WaitForReports()
    {
        // Never on the report's own flow: it would wait for itself.
        if (Ambient.Report.Value?.Owner == this) return;
        var waited = Stopwatch.StartNew();
        lock (gate)
        {
            while (reports > pricingReports && !ended)
            {
                var left = ReportWait - waited.Elapsed;
                if (left <= TimeSpan.Zero) return;
                Monitor.Wait(gate, left);
            }
        }
    }

    // The context in force where Bind was called (a UseContext scope that has ended by the time the stream is read) is
    // restored around each step of the source; the caller's own context returns after it.
    private static ContextSwap Swap(AIContextValues? bound)
    {
        var previous = Ambient.Context.Value;
        Ambient.Context.Value = bound;
        return new ContextSwap(previous);
    }

    private readonly struct ContextSwap(AIContextValues? previous) : IDisposable
    {
        public void Dispose() => Ambient.Context.Value = previous;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2219:Do not raise an exception from within a finally clause", Justification = "Async iterator cleanup must rethrow source disposal failures, including on consumer break; an earlier read failure is preserved.")]
    private async IAsyncEnumerable<T> BindCore<T>(IAsyncEnumerable<T> source, AIContextValues? bound, [EnumeratorCancellation] CancellationToken token = default)
    {
        var completed = false;
        Exception? streamError = null;
        IAsyncEnumerator<T> iterator;
        try
        {
            using (Swap(bound)) using (Resolve().Activate()) iterator = source.GetAsyncEnumerator(token);
        }
        catch (Exception ex)
        {
            ChangeBindings(-1);
            Resolve().EndWithError(ex);
            throw;
        }
        try
        {
            while (true)
            {
                bool more;
                T item = default!;
                try
                {
                    // Activated per read: a value set inside an iterator does not survive its yield.
                    using (Swap(bound))
                    using (Resolve().Activate())
                    {
                        more = await iterator.MoveNextAsync().ConfigureAwait(false);
                        if (more) item = iterator.Current;
                    }
                }
                catch (Exception ex)
                {
                    streamError = ex;
                    throw;
                }
                if (!more) break;
                yield return item;
            }
            completed = true;
        }
        finally
        {
            var consumerStopped = !completed && streamError is null;
            try
            {
                using (Swap(bound)) using (Resolve().Activate()) await iterator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A cleanup failure must not replace the exception from reading the stream.
                if (streamError is null)
                {
                    streamError = ex;
                    throw;
                }
                DebugLog.Write("error closing the bound stream", ex);
            }
            finally
            {
                ChangeBindings(-1);
                var owner = Resolve();
                if (consumerStopped)
                {
                    owner.ClientGone();
                    owner.EndCore(new EndOptions { Status = "cancelled" }, wait: false);
                }
                else if (streamError is not null)
                {
                    owner.EndWithError(streamError);
                }
                else if (!owner.Paused)
                {
                    owner.EndCore(new EndOptions(), wait: false);
                }
            }
        }
    }

    internal sealed class ReportScope(Interaction owner, ReportScope? previous) : IDisposable
    {
        private int disposed;
        private int pricing;

        internal Interaction Owner => owner;

        internal void ChangePricing(Interaction interaction, int delta)
        {
            if (owner != interaction || disposed != 0) return;
            var wasPricing = pricing > 0;
            pricing += delta;
            if (wasPricing == (pricing > 0)) return;
            owner.pricingReports += wasPricing ? -1 : 1;
            Monitor.PulseAll(owner.gate);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Ambient.Report.Value = previous;
            lock (owner.gate)
            {
                owner.reports--;
                if (pricing > 0) owner.pricingReports--;
                Monitor.PulseAll(owner.gate);
            }
        }
    }
}
