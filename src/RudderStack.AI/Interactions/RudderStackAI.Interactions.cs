extern alias Rudder;

using System.Runtime.CompilerServices;
using Rudder::RudderStack;

namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>The interaction current on this flow, or <see langword="null"/> outside one.</summary>
    public static Interaction? CurrentInteraction => Ambient.Interaction.Value?.Resolve();

    /// <summary>
    /// Creates an interaction and, for <c>user</c> ones, sends <c>ai_user_prompt_created</c> (held until the first model
    /// call). It is not made current: pair it with <see cref="Interaction.RunAsync{T}(Func{Task{T}})"/> and
    /// <see cref="Interaction.End"/>, or use <see cref="RunInteractionAsync{T}"/>, which does both.
    /// </summary>
    /// <param name="options">The interaction's identity and fields; unset ones come from <see cref="UseContext"/>.</param>
    /// <returns>The interaction.</returns>
    public static Interaction StartInteraction(InteractionOptions? options = null)
    {
        options ??= new InteractionOptions();
        Interaction interaction;
        try
        {
            interaction = new Interaction(options);
        }
        catch (Exception ex)
        {
            // The app's work still runs; this interaction sends nothing.
            ErrorReporter.Report(ErrorKind.Internal, "StartInteraction", ex);
            return Interaction.Fallback();
        }
        // A restored run already sent its prompt.
        if (options.EmitPrompt && interaction.Trigger == "user" && !interaction.Resumed)
        {
            interaction.EmitPrompt(options.PromptText, options.InputMethod, options.AttachmentCount, options.AttachmentTypes);
        }
        return interaction;
    }

    /// <summary>
    /// One prompt, one answer: runs <paramref name="fn"/> with the interaction (and its identity) current, then ends it.
    /// When <paramref name="fn"/> calls <see cref="Interaction.Bind{T}"/>, the interaction ends when that stream finishes
    /// instead; a paused one stays open. An exception ends it with the classified error and is rethrown unchanged.
    /// </summary>
    /// <example>
    /// <code>
    /// var answer = await RudderStackAI.RunInteractionAsync(new() { UserId = user.Id, Feature = "support_bot" },
    ///     interaction => chat.GetResponseAsync(messages));
    /// </code>
    /// </example>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="options">The interaction's identity and fields.</param>
    /// <param name="fn">The work.</param>
    /// <returns>What <paramref name="fn"/> returns.</returns>
    public static async Task<T> RunInteractionAsync<T>(InteractionOptions? options, Func<Interaction, Task<T>> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        using (UseContext(ContextOf(options)))
        {
            var interaction = StartInteraction(options);
            T result;
            try
            {
                result = await interaction.RunAsync(() => fn(interaction)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                interaction.EndWithError(ex);
                throw;
            }
            interaction.EndAfterRun();
            return result;
        }
    }

    /// <summary>
    /// One prompt, one answer: runs <paramref name="fn"/> with the interaction (and its identity) current, then ends it.
    /// See <see cref="RunInteractionAsync{T}"/>.
    /// </summary>
    /// <param name="options">The interaction's identity and fields.</param>
    /// <param name="fn">The work; its exception is rethrown unchanged.</param>
    /// <returns>A task that completes when <paramref name="fn"/> does.</returns>
    public static Task RunInteractionAsync(InteractionOptions? options, Func<Interaction, Task> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        return RunInteractionAsync(options, async interaction =>
        {
            await fn(interaction).ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>
    /// One prompt, one streamed answer: the interaction ends when the stream <paramref name="fn"/> returns finishes,
    /// <c>cancelled</c> when the consumer stops early. Each read runs with the interaction current.
    /// </summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="options">The interaction's identity and fields.</param>
    /// <param name="fn">Returns the answer stream.</param>
    /// <returns>The same items.</returns>
    public static IAsyncEnumerable<T> RunInteractionStream<T>(InteractionOptions? options, Func<Interaction, IAsyncEnumerable<T>> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        return Stream(options, fn);
    }

    private static async IAsyncEnumerable<T> Stream<T>(
        InteractionOptions? options, Func<Interaction, IAsyncEnumerable<T>> fn, [EnumeratorCancellation] CancellationToken token = default)
    {
        Interaction interaction;
        IAsyncEnumerable<T> source;
        // No yield inside the scopes: a value set in an iterator does not survive its yield.
        using (UseContext(ContextOf(options)))
        {
            interaction = StartInteraction(options);
            try
            {
                using (interaction.Activate()) source = fn(interaction);
            }
            catch (Exception ex)
            {
                interaction.EndWithError(ex);
                throw;
            }
        }
        await foreach (var item in interaction.Bind(source).WithCancellation(token).ConfigureAwait(false)) yield return item;
    }

    // The interaction a model call starting now reports into: the current one, or a new one the caller must end
    // (Node interactionForCall). One that follows an ended interaction links to it.
    internal static (Interaction Interaction, bool Ephemeral) InteractionForCall(IRudderAnalyticsClient? analytics, string? integration)
    {
        var active = CurrentInteraction;
        if (active is not null && !active.Ended)
        {
            active.CallStarted(integration);
            return (active, false);
        }
        if (active is not null)
        {
            Warnings.Once(
                "call-after-end",
                "a model call ran after its interaction ended, so it is reported as a separate answer: use RunInteractionStream or interaction.Bind(stream)");
        }
        var identity = IdentityResolver.Resolve(new IdentityInputs(), CurrentContext);
        var trigger = identity.UserId is not null || identity.AnonymousId is not null ? "user" : "system";
        var ephemeral = new Interaction(
            new InteractionOptions { Trigger = trigger, Classify = false, ParentInteractionId = active?.Id },
            analytics);
        ephemeral.CallStarted(integration);
        return (ephemeral, true);
    }

    // Never throws: the app's work runs even when the options cannot be read.
    private static AIContextValues ContextOf(InteractionOptions? o)
    {
        try
        {
            return ContextOfCore(o);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "interaction context", ex);
            return new AIContextValues();
        }
    }

    private static AIContextValues ContextOfCore(InteractionOptions? o) => o is null
        ? new AIContextValues()
        : o.Resume?.Root is { } snap
            // The snapshot's identity and fields are the run's; the restoring call keeps its client and context keys.
            ? new AIContextValues
            {
                UserId = SnapshotText.Of(snap, "user_id"),
                AnonymousId = SnapshotText.Of(snap, "anonymous_id"),
                ConversationId = SnapshotText.Of(snap, "conversation_id"),
                Feature = SnapshotText.Of(snap, "feature"),
                Surface = SnapshotText.Of(snap, "surface"),
                AccountId = SnapshotText.Of(snap, "account_id"),
                OnBehalfOf = SnapshotText.Of(snap, "on_behalf_of"),
                AgentVersion = SnapshotText.Of(snap, "agent_version"),
                Variant = SnapshotText.Of(snap, "variant"),
                Analytics = o.Analytics,
                Context = SnapshotContext.Merge(snap, o.Context),
                IdentityFromCookies = false,
            }
            : new AIContextValues
            {
                UserId = o.UserId,
                AnonymousId = o.AnonymousId,
                ConversationId = o.ConversationId,
                Feature = o.Feature,
                Surface = o.Surface,
                AccountId = o.AccountId,
                OnBehalfOf = o.OnBehalfOf,
                AgentVersion = o.AgentVersion,
                Variant = o.Variant,
                Analytics = o.Analytics,
                Context = o.Context,
                Cookies = o.Cookies,
                CookieHeader = o.CookieHeader,
                IdentityFromCookies = o.IdentityFromCookies,
            };
}
