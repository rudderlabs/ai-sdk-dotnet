namespace RudderStack.AI;

public sealed partial class Interaction
{
    // The interaction's own resolved values: what a join carries (identity, conversation, account, client, message context, session).
    internal AIContextValues GetOwnScope() => scope;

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
