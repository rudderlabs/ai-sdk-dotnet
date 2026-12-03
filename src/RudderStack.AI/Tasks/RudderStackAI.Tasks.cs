namespace RudderStack.AI;

public static partial class RudderStackAI
{
    private static readonly TimeSpan TaskFlushTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan JoinWarnEvery = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Runs a background job (a schedule, webhook, queue or another agent: no UI) as one system interaction named
    /// <paramref name="name"/>, then flushes the RudderStack clients. Returns what <paramref name="fn"/> returns; its exception
    /// fails the answer and is rethrown unchanged.
    /// </summary>
    /// <remarks>
    /// The task's actor is the system: the user ID, anonymous ID, conversation and cookies are never taken from the enclosing
    /// interaction or <see cref="UseContext"/>; put the human the work is for in <see cref="TaskOptions.OnBehalfOf"/>. Inside
    /// an interaction the task chains to it (<c>parent_interaction_id</c>, its conversation, <c>trigger_source: agent</c>).
    /// Classification and flush share one 2 s budget (<see cref="TaskOptions.FlushTimeout"/>); a chained task does not flush.
    /// </remarks>
    /// <example>
    /// <code>
    /// await RudderStackAI.RunTaskAsync("alert-triage", new() { AccountId = workspaceId, TriggerSource = "schedule" },
    ///     task => TriageAsync());
    /// </code>
    /// </example>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="name">The job's name (<c>task_name</c>).</param>
    /// <param name="options">The task's fields; unset ones come from <see cref="UseContext"/>, except the actor.</param>
    /// <param name="fn">The work.</param>
    /// <returns>What <paramref name="fn"/> returns.</returns>
    public static async Task<T> RunTaskAsync<T>(string name, TaskOptions? options, Func<Interaction, Task<T>> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        options ??= new TaskOptions();
        var current = CurrentInteraction;
        var flush = options.Flush ?? (options.Detached || options.ParentInteractionId is not null || current is null || current.Ended);
        // An explicit parent or a detached task does not chain: it takes neither the conversation nor the agent default.
        var chained = options.Detached || options.ParentInteractionId is not null ? null : current;
        var parent = options.Detached ? null : Nonempty(options.ParentInteractionId) ?? chained?.Id;

        // The actor is the system: identity, conversation and cookies come only from the task's own options.
        var outer = Ambient.Context.Value;
        Ambient.Context.Value = (outer ?? new AIContextValues()) with { UserId = null, AnonymousId = null, ConversationId = null, Cookies = null };
        Interaction? task = null;
        try
        {
            return await RunInteractionAsync(
                new InteractionOptions
                {
                    UserId = options.UserId,
                    AnonymousId = options.AnonymousId,
                    ConversationId = Nonempty(options.ConversationId) ?? chained?.ConversationId,
                    OneShot = options.OneShot,
                    InteractionId = options.InteractionId,
                    Feature = options.Feature,
                    Surface = options.Surface,
                    Intent = options.Intent,
                    TraceId = options.TraceId,
                    Trigger = "system",
                    AccountId = options.AccountId,
                    OnBehalfOf = options.OnBehalfOf,
                    TriggerSource = Nonempty(options.TriggerSource) ?? (parent is not null ? "agent" : null),
                    TriggerEventId = options.TriggerEventId,
                    TaskName = name,
                    ParentInteractionId = parent,
                    AgentVersion = options.AgentVersion,
                    Variant = options.Variant,
                    Analytics = options.Analytics,
                    CaptureContent = options.CaptureContent,
                    ToolBreakdown = options.ToolBreakdown,
                    Classify = options.Classify,
                    Context = options.Context,
                    Resume = options.Resume,
                    EmitPrompt = false,
                },
                interaction =>
                {
                    task = interaction;
                    interaction.TaskStarted();
                    return fn(interaction);
                }).ConfigureAwait(false);
        }
        finally
        {
            Ambient.Context.Value = outer;
            // Never replaces the task's result or error: the flush reports its own failures.
            // Scoped like Node: this task's own background work and the client it used, not every client.
            if (flush)
            {
                await FlushCoordinator.FlushScopedAsync(
                    options.FlushTimeout ?? TaskFlushTimeout,
                    "RunTaskAsync",
                    task?.BackgroundWork ?? Task.CompletedTask,
                    task?.ResolveClient() ?? Options.Analytics).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Runs a background job as one system interaction. See <see cref="RunTaskAsync{T}"/>.</summary>
    /// <param name="name">The job's name (<c>task_name</c>).</param>
    /// <param name="options">The task's fields; unset ones come from <see cref="UseContext"/>, except the actor.</param>
    /// <param name="fn">The work; its exception is rethrown unchanged.</param>
    /// <returns>A task that completes when <paramref name="fn"/> does.</returns>
    public static Task RunTaskAsync(string name, TaskOptions? options, Func<Interaction, Task> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        return RunTaskAsync(name, options, async interaction =>
        {
            await fn(interaction).ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>
    /// For code that lost the SDK's async context (callback libraries, worker pools, <c>ExecutionContext.SuppressFlow</c>):
    /// makes the interaction open in this process with this ID current on the calling flow until the returned scope is
    /// disposed. Model calls, <see cref="StartSpan"/> and <see cref="TrackAction"/> inside report into it as with ambient
    /// context; it wins over the current interaction and carries that interaction's identity, conversation, account, client,
    /// message context and cookie session (cookies are not read again), also after it ended.
    /// </summary>
    /// <remarks>
    /// An unknown, paused or ended ID, or a malformed <paramref name="parentSpanId"/>, warns (once a minute) and changes nothing.
    /// With a reused ID the most recently started open interaction is joined. Never throws.
    /// </remarks>
    /// <param name="interactionId">The <see cref="Interaction.Id"/> of an interaction open in this process.</param>
    /// <param name="parentSpanId">With <see cref="AIOptions.EmitSpans"/>: the <c>SpanId</c> of an SDK span of that interaction (16 lowercase hex characters); new spans started in the scope nest under it.</param>
    /// <returns>The scope; disposing it restores the previous context.</returns>
    public static IDisposable JoinInteraction(string interactionId, string? parentSpanId = null)
    {
        try
        {
            var found = interactionId is null ? null : InteractionRegistry.FindOpen(interactionId);
            if (found is null || found.Paused || found.Ended)
            {
                Warnings.Once(
                    "join:unknown",
                    "JoinInteraction: no open, unpaused interaction has this ID in this process; the code runs in the current context",
                    JoinWarnEvery);
                return NoJoin.Instance;
            }
            SdkSpan? parent = null;
            // The parent matters only with spans on; with them off a span handle's empty ID is not an error.
            if (parentSpanId is not null && Options.EmitSpans)
            {
                parent = SpanEmitter.JoinedParent(found, parentSpanId);
                if (parent is null)
                {
                    Warnings.Once(
                        "join:parent",
                        "JoinInteraction: parentSpanId must be 16 lowercase hex characters, not all zero; ignored",
                        JoinWarnEvery);
                }
            }
            // The parent resolution can take a while: the target may have ended or paused meanwhile (Node re-checks).
            if (found.Paused || found.Ended)
            {
                Warnings.Once(
                    "join:unknown",
                    "JoinInteraction: no open, unpaused interaction has this ID in this process; the code runs in the current context",
                    JoinWarnEvery);
                return NoJoin.Instance;
            }
            return new JoinScope(found, parent);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "JoinInteraction", ex);
            return NoJoin.Instance;
        }
    }

    /// <summary>
    /// For a process that is about to stop: stops queueing classifications and evaluations, ends every open interaction as
    /// <c>response_status: incomplete</c> with <c>end_reason: shutdown</c> (paused ones are left alone), then flushes like
    /// <see cref="FlushAsync"/>. Never closes or disposes your RudderStack client, never throws, and is safe to call more than once.
    /// </summary>
    /// <remarks>
    /// This is the supported way to stop: call it from <c>IHostApplicationLifetime.ApplicationStopping</c> (or your own
    /// shutdown handler). The <see cref="AppDomain.ProcessExit"/> flush the SDK arms is best-effort only, and ends nothing.
    /// </remarks>
    /// <example>
    /// <code>
    /// lifetime.ApplicationStopping.Register(() => RudderStackAI.ShutdownAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
    /// </code>
    /// </example>
    /// <param name="timeout">Longest wait for the pending work and every client together; 10 s when null or negative.</param>
    /// <param name="ct">Stops waiting early; the result is then <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when everything finished in time, no client's <c>Flush</c> threw and <paramref name="ct"/> was not cancelled.</returns>
    public static async Task<bool> ShutdownAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        BackgroundRunner.ShuttingDown = true;
        foreach (var interaction in InteractionRegistry.OpenInteractions())
        {
            try
            {
                if (!interaction.Paused) interaction.End(new EndOptions { Status = "incomplete", EndReason = "shutdown" });
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.Internal, "shutdown", ex);
            }
        }
        var flushed = await FlushCoordinator.FlushAsync(timeout, ct, "shutdown").ConfigureAwait(false);
        return flushed && !ct.IsCancellationRequested;
    }

    private static string? Nonempty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private sealed class NoJoin : IDisposable
    {
        internal static readonly NoJoin Instance = new();

        public void Dispose()
        {
        }
    }

    // A join installs the interaction's own scope and itself as current, but is not an activation (Node runJoined).
    private sealed class JoinScope : IDisposable
    {
        private readonly (Interaction? Interaction, AIContextValues? Context, SdkSpan? Span) previous;
        private int disposed;

        internal JoinScope(Interaction interaction, SdkSpan? parent)
        {
            previous = (Ambient.Interaction.Value, Ambient.Context.Value, Ambient.Span.Value);
            Ambient.Interaction.Value = interaction;
            Ambient.Context.Value = interaction.GetOwnScope();
            if (parent is not null) Ambient.Span.Value = parent;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Ambient.Interaction.Value = previous.Interaction;
            Ambient.Context.Value = previous.Context;
            Ambient.Span.Value = previous.Span;
        }
    }
}
