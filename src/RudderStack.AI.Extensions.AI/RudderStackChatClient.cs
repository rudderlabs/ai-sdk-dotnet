using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI;

/// <summary>
/// An <see cref="IChatClient"/> middleware that reports every model call to RudderStack (usage, model, finish reason,
/// tool calls, errors, time to first token) into the current interaction. Add it with
/// <see cref="RudderStackChatClientBuilderExtensions.UseRudderStack"/>, after <c>UseFunctionInvocation()</c> so it sits next
/// to the provider and sees every model call of the tool loop. Tracking never changes what the inner client returns or throws.
/// </summary>
public sealed class RudderStackChatClient : DelegatingChatClient
{
    internal const string Integration = "microsoft-extensions-ai";

    private readonly RudderStackChatClientOptions settings;

    /// <summary>Wraps <paramref name="innerClient"/>.</summary>
    /// <param name="innerClient">The client that makes the model calls.</param>
    /// <param name="options">The options; copied.</param>
    public RudderStackChatClient(IChatClient innerClient, RudderStackChatClientOptions? options = null)
        : base(innerClient) => settings = new RudderStackChatClientOptions
        {
            Provider = options?.Provider,
            Analytics = options?.Analytics,
            CallPurpose = options?.CallPurpose,
            FallbackUsed = options?.FallbackUsed,
            Byok = options?.Byok,
        };

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var list = messages as IList<ChatMessage> ?? [.. messages];
        var call = Begin(list, options);
        if (call is null) return await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
        ChatResponse response;
        try
        {
            using (call.Enter()) response = await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Complete(call, null, error: ex, cancellationToken: cancellationToken);
            throw;
        }
        Complete(call, response, cancellationToken: cancellationToken);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var list = messages as IList<ChatMessage> ?? [.. messages];
        // An async iterator starts at the first read, so the call binds to the interaction current there, not at creation.
        var call = Begin(list, options);
        if (call is null)
        {
            await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }
            yield break;
        }

        // The interaction stays open until the call is recorded, even when its handler returns before the stream is drained.
        call.CloseStream = call.Interaction.StreamOpened();
        // An interaction that ends while the stream is open counts the call as cancelled unless it had finished.
        var removeHook = call.Interaction.OnBeforeEnd(() => CompleteStream(call, error: null, completed: call.FinalSeen, cancellationToken));
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        Exception? failure = null;
        var completed = false;
        try
        {
            try
            {
                using (call.Enter()) enumerator = base.GetStreamingResponseAsync(list, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            while (true)
            {
                bool more;
                try
                {
                    using (call.Enter()) more = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    throw;
                }
                if (!more) break;
                call.Observe(enumerator.Current);
                yield return enumerator.Current;
            }
            completed = true;
        }
        finally
        {
            try
            {
                if (enumerator is not null)
                {
                    try
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (failure is not null)
                    {
                        // A cleanup failure must not replace the error from reading the stream.
                        DebugLog.Write("error closing the chat stream", ex);
                    }
                    catch (Exception ex)
                    {
                        // Nothing failed before: the disposal failure is the call's error, and still reaches the caller.
                        failure = ex;
#pragma warning disable CA2219 // The disposal failure must reach the caller; the call is still recorded by the outer finally.
                        throw;
#pragma warning restore CA2219
                    }
                }
            }
            finally
            {
                // The hook stays until the call is recorded: an interaction ending meanwhile waits for it.
                try
                {
                    CompleteStream(call, failure, completed || call.FinalSeen, cancellationToken);
                }
                finally
                {
                    try
                    {
                        removeHook();
                    }
                    finally
                    {
                        // Released after recording: the last open stream lets the interaction end.
                        call.CloseStream?.Invoke();
                    }
                }
            }
        }
    }

    private static void CompleteStream(CallState call, Exception? error, bool completed, CancellationToken token)
    {
        ChatResponse? response = null;
        try
        {
            response = call.Aggregate();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "chat stream", ex);
        }
        // The OpenAI client hands an SSE error event on as an update instead of throwing: the stream broke, whatever the app saw.
        var streamError = error is null && call.Raw.Error is { } raw
            ? ErrorClassifier.Classify(null, code: raw.Type, message: raw.Message).ErrorType is var type && type == "app_error" ? "api_error" : type
            : null;
        Complete(call, response, error, cancelled: error is null && !completed, streamError: streamError, cancellationToken: token);
        call.Release();
    }

    // Starts tracking a call; null leaves it untracked (the SDK's own calls, or a setup that failed).
    private CallState? Begin(IList<ChatMessage> messages, ChatOptions? chatOptions)
    {
        // A wrapper further out is already recording this call (wrapped twice): this one passes it through.
        if (Ambient.Untracked.Value || CallState.Tracked) return null;
        Interaction? interaction = null;
        var ephemeral = false;
        try
        {
            var startedAt = RudderStackAI.Clock.GetUtcNow();
            (interaction, ephemeral) = RudderStackAI.InteractionForCall(settings.Analytics, Integration);
            foreach (var result in messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            {
                interaction.RecordToolResult(ChatMapping.ResultOf(result));
            }
            var content = (RudderStackAI.Options.EmitLlmCalls && interaction.Capture.LlmCalls) || interaction.KeepsText;
            var metadata = InnerClient.GetService<ChatClientMetadata>();
            return new CallState(interaction, ephemeral, startedAt, chatOptions, settings)
            {
                Provider = settings.Provider ?? ProviderNormalization.Normalize(metadata?.ProviderName),
                DefaultModel = metadata?.DefaultModelId,
                Span = SpanEmitter.BeginWrapper(interaction, startedAt),
                InputMessages = content ? ChatMapping.Messages(messages) : null,
            };
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "chat client", ex);
            if (ephemeral) interaction?.End();
            return null;
        }
    }

    // Records the call once (the stream's end and the interaction's end can race), ends an interaction made for it.
    private static void Complete(
        CallState call, ChatResponse? response, Exception? error = null, bool cancelled = false, string? streamError = null,
        CancellationToken cancellationToken = default)
    {
        if (!call.TryFinish())
        {
            call.AwaitRecorded();
            return;
        }
        if (call.Ephemeral) call.Interaction.TrackDeferredOwnEnd();
        var errorType = streamError;
        using var scope = call.Recording();
        try
        {
            if (error is not null)
            {
                // A cancellation the caller did not ask for is a deadline (an HttpClient or client timeout).
                errorType = error is OperationCanceledException
                    ? cancellationToken.IsCancellationRequested ? "cancelled" : "timeout"
                    : ErrorClassifier.Classify(error).ErrorType;
            }
            else if (cancelled && errorType is null)
            {
                errorType = "cancelled";
            }
            var llmCall = call.Build(response, errorType);
            var spanId = SpanEmitter.FinishWrapper(call.Span, call.Interaction, llmCall, error);
            if (call.Interaction.RecordCall(llmCall with { SpanId = spanId })) call.RecordTools(response);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "chat client", ex);
        }
        finally
        {
            call.Recorded();
        }
        if (!call.Ephemeral) return;
        if (errorType is null) call.Interaction.EndOwnInteraction();
        else call.Interaction.EndOwnInteraction(new EndOptions { Status = ErrorClassifier.StatusFor(errorType), ErrorType = errorType });
    }
}
