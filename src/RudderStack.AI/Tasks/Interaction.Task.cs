extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

public sealed partial class Interaction
{
    private Task finalizationWork = Task.CompletedTask;
    private Task background = Task.CompletedTask;

    // The interaction's own resolved values: what a join carries (identity, conversation, account, client, message context, session).
    internal AIContextValues GetOwnScope() => scope;

    internal async Task WaitForFlushWorkAsync()
    {
        await Volatile.Read(ref finalizationWork).ConfigureAwait(false);
        await Volatile.Read(ref background).ConfigureAwait(false);
    }

    // The client this interaction's events go through (what a task's flush drains).
    internal IRudderAnalyticsClient? ResolveClient() => ClientResolver.Resolve(new EmitSource(Interaction: analytics, Integration: adapterAnalytics));

    // Sends ai_task_started when it is switched on and the run did not resume (Node taskStarted).
    internal void TaskStarted()
    {
        if (!RudderStackAI.Options.EmitTaskStarted) return;
        try
        {
            lock (gate)
            {
                if (Resumed || ended || Untracked) return;
                Enqueue(new Draft("ai_task_started", RudderStackAI.Clock.GetUtcNow(), _ => EventBuilder.Base(info)));
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "ai_task_started", ex);
        }
        Drain();
    }
}
