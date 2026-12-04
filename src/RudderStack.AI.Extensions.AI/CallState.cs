using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI;

/// <summary>One model call being tracked: what was asked, what has streamed back, and how it reports.</summary>
internal sealed class CallState(Interaction interaction, bool ephemeral, DateTimeOffset startedAt, ChatOptions? chatOptions, RudderStackChatClientOptions settings)
{
    private readonly object gate = new();
    private readonly List<ChatResponseUpdate> updates = [];
    private int finished;

    internal Interaction Interaction { get; } = interaction;

    /// <summary>The interaction was made for this call (none was current): the call ends it.</summary>
    internal bool Ephemeral { get; } = ephemeral;

    internal SdkSpan? Span { get; init; }

    internal string? Provider { get; init; }

    internal string? DefaultModel { get; init; }

    /// <summary>The request's messages as GenAI <c>{ role, parts }</c>, kept only when content is captured or classified.</summary>
    internal object? InputMessages { get; init; }

    /// <summary>An update carried the finish reason: the stream's answer is complete, whatever happens next.</summary>
    internal bool FinalSeen { get; private set; }

    /// <summary>Runs the provider call with this call's span current, so spans it starts are the span's children.</summary>
    internal IDisposable Enter() => SpanEmitter.Enter(Span);

    internal bool TryFinish() => Interlocked.Exchange(ref finished, 1) == 0;

    private DateTimeOffset? FirstTokenAt { get; set; }

    /// <summary>Notes one streamed update: the first one with content is the first token.</summary>
    internal void Observe(ChatResponseUpdate update)
    {
        try
        {
            var now = RudderStackAI.Clock.GetUtcNow();
            var content = update.Contents.Any(c => c is TextContent { Text.Length: > 0 } or TextReasoningContent or FunctionCallContent);
            lock (gate)
            {
                updates.Add(update);
                if (update.FinishReason is not null) FinalSeen = true;
                if (!content || FirstTokenAt is not null) return;
                FirstTokenAt = now;
            }
            Interaction.MarkFirstToken(now);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "chat stream", ex);
        }
    }

    /// <summary>What the stream delivered so far, as one response.</summary>
    internal ChatResponse Aggregate()
    {
        lock (gate) return updates.ToChatResponse();
    }

    internal LlmCall Build(ChatResponse? response, string? errorType)
    {
        var usage = response?.Usage;
        var calls = FunctionCalls(response);
        _ = ChatMapping.ForcedToolName(chatOptions);
        var text = response?.Text;
        return new LlmCall
        {
            Integration = RudderStackChatClient.Integration,
            Provider = Provider,
            Model = response?.ModelId ?? chatOptions?.ModelId ?? DefaultModel,
            RequestedModel = chatOptions?.ModelId,
            InputTokens = usage?.InputTokenCount ?? 0,
            OutputTokens = usage?.OutputTokenCount ?? 0,
            CachedInputTokens = usage?.CachedInputTokenCount ?? 0,
            ReasoningTokens = usage?.ReasoningTokenCount,
            // Unreported usage, a failed call and a cancelled stream stay unpriced; tokens seen so far are kept.
            UsageUnknown = usage is null || errorType is not null,
            ResponseId = response?.ResponseId,
            FinishReason = response?.FinishReason?.Value,
            ErrorType = errorType,
            CallPurpose = settings.CallPurpose,
            FallbackUsed = settings.FallbackUsed,
            Byok = settings.Byok,
            StartedAt = startedAt,
            EndedAt = RudderStackAI.Clock.GetUtcNow(),
            FirstTokenAt = FirstTokenAt,
            InputMessages = InputMessages,
            OutputText = string.IsNullOrEmpty(text) ? null : text,
            OutputToolCalls = ChatMapping.ToolCalls(calls),
        };
    }

    /// <summary>Counts the tool calls the model asked for, and the results a provider ran itself.</summary>
    internal void RecordTools(ChatResponse? response)
    {
        var forced = ChatMapping.ForcedToolName(chatOptions);
        foreach (var call in FunctionCalls(response))
        {
            Interaction.RecordToolCall(new ToolCall
            {
                Id = call.CallId,
                Name = call.Name,
                Arguments = ChatMapping.ArgumentsOf(call),
                StructuredCandidate = forced is not null && call.Name == forced,
            });
        }
        foreach (var result in response?.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>() ?? [])
        {
            Interaction.RecordToolResult(new ToolResult { Id = result.CallId, Result = result.Result, Error = result.Exception is null ? null : true });
        }
    }

    private static List<FunctionCallContent> FunctionCalls(ChatResponse? response) =>
        response is null ? [] : [.. response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()];
}
