using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI;

/// <summary>One model call being tracked: what was asked, what has streamed back, and how it reports.</summary>
internal sealed class CallState(Interaction interaction, bool ephemeral, DateTimeOffset startedAt, ChatOptions? chatOptions, RudderStackChatClientOptions settings)
{
    private readonly object gate = new();
    private readonly List<ChatResponseUpdate> updates = [];
    private int finished;
    private readonly TaskCompletionSource recorded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly AsyncLocal<CallState?> RecordingNow = new();
    private string? seenResponseId;
    private string? seenModelId;

    // Set while the provider call runs: a RudderStack wrapper further in is then a pass-through, not a second recorder.
    private static readonly AsyncLocal<bool> InFlight = new();

    internal Interaction Interaction { get; } = interaction;

    /// <summary>The interaction was made for this call (none was current): the call ends it.</summary>
    internal bool Ephemeral { get; } = ephemeral;

    internal SdkSpan? Span { get; init; }

    /// <summary>Releases the interaction's open-stream count of a streamed call (see <c>Interaction.StreamOpened</c>).</summary>
    internal Action? CloseStream { get; set; }

    internal string? Provider { get; init; }

    internal string? DefaultModel { get; init; }

    /// <summary>The request's messages as GenAI <c>{ role, parts }</c>, kept only when content is captured or classified.</summary>
    internal object? InputMessages { get; init; }

    /// <summary>An update carried the finish reason: the stream's answer is complete, whatever happens next.</summary>
    internal bool FinalSeen { get; private set; }

    /// <summary>Runs the provider call with this call's span current, so spans it starts are the span's children.</summary>
    internal IDisposable Enter() => new Flight(SpanEmitter.Enter(Span));

    /// <summary>A RudderStack wrapper is already recording the call in flight on this flow.</summary>
    internal static bool Tracked => InFlight.Value;

    /// <summary>What the raw OpenAI chunks and response said that <c>IChatClient</c> maps away.</summary>
    internal RawFacts Raw { get; } = new();

    private sealed class Flight : IDisposable
    {
        private readonly IDisposable span;
        private readonly bool previous;

        internal Flight(IDisposable span)
        {
            this.span = span;
            previous = InFlight.Value;
            InFlight.Value = true;
        }

        public void Dispose()
        {
            InFlight.Value = previous;
            span.Dispose();
        }
    }

    /// <summary>Frees the buffered updates once the call is recorded.</summary>
    internal void Release()
    {
        lock (gate) updates.Clear();
    }

    internal bool TryFinish()
    {
        if (Interlocked.Exchange(ref finished, 1) != 0) return false;
        return true;
    }

    /// <summary>The winner's report is recorded (or failed): set once, so the interaction does not close under it.</summary>
    internal void Recorded() => recorded.TrySetResult();

    /// <summary>Marks the winner's recording on this flow: callbacks it runs (an interaction end) must not wait for it.</summary>
    internal IDisposable Recording()
    {
        var previous = RecordingNow.Value;
        RecordingNow.Value = this;
        return new Scope(previous);
    }

    private sealed class Scope(CallState? previous) : IDisposable
    {
        public void Dispose() => RecordingNow.Value = previous;
    }

    /// <summary>A competing finalizer waits for the winner to record, except from inside the winner's own callbacks.</summary>
    internal void AwaitRecorded()
    {
        if (!ReferenceEquals(RecordingNow.Value, this)) recorded.Task.Wait(TimeSpan.FromSeconds(5));
    }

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
                // A refusal delta is a first token too.
                content |= Raw.Add(update.RawRepresentation);
                Buffer(update);
                StreamedUpdates = true;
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

    // Text is kept only when content is captured or classified; usage, ids, finish reason and tool calls are always kept.
    private void Buffer(ChatResponseUpdate update)
    {
        if (InputMessages is not null)
        {
            updates.Add(update);
            return;
        }
        var contents = update.Contents.Where(c => c is not (TextContent or TextReasoningContent)).ToList();
        var newIds = (update.ResponseId is not null && update.ResponseId != seenResponseId) || (update.ModelId is not null && update.ModelId != seenModelId);
        seenResponseId = update.ResponseId ?? seenResponseId;
        seenModelId = update.ModelId ?? seenModelId;
        if (contents.Count == 0 && update.FinishReason is null && !newIds && updates.Count > 0) return;
        updates.Add(new ChatResponseUpdate
        {
            Role = update.Role,
            AuthorName = update.AuthorName,
            ResponseId = update.ResponseId,
            MessageId = update.MessageId,
            ModelId = update.ModelId,
            CreatedAt = update.CreatedAt,
            FinishReason = update.FinishReason,
            Contents = contents,
        });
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
        var streamed = StreamedUpdates;
        lock (gate)
        {
            // A response that was not streamed: its raw completion is read here (streamed updates were read as they came).
            if (!streamed) Raw.Add(response?.RawRepresentation);
            calls.AddRange(ExtraCalls(calls));
        }
        var text = response?.Text;
        return new LlmCall
        {
            Integration = RudderStackChatClient.Integration,
            Provider = Provider,
            Model = response?.ModelId ?? chatOptions?.ModelId ?? DefaultModel,
            RequestedModel = chatOptions?.ModelId ?? DefaultModel,
            InputTokens = usage?.InputTokenCount ?? 0,
            OutputTokens = usage?.OutputTokenCount ?? 0,
            CachedInputTokens = usage?.CachedInputTokenCount ?? 0,
            ReasoningTokens = usage?.ReasoningTokenCount,
            // Unreported usage, a failed call and a cancelled stream stay unpriced; tokens seen so far are kept.
            UsageUnknown = usage is null || errorType is not null,
            ResponseId = response?.ResponseId,
            // A cut-off stream is unpriced, even when a gateway already named a cost.
            CostUsd = errorType == "cancelled" ? null : Raw.Cost,
            ServiceTier = Raw.ServiceTier,
            // A refused answer that was not streamed ends with finish_reason refusal (the wire says stop).
            FinishReason = Raw.Error is not null ? null : Raw.Refusal && !streamed ? "refusal" : response?.FinishReason?.Value,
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
        var calls = FunctionCalls(response);
        lock (gate) calls.AddRange(ExtraCalls(calls));
        foreach (var call in calls)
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
            Interaction.RecordToolResult(ChatMapping.ResultOf(result));
        }
    }

    private bool StreamedUpdates { get; set; }

    // The tool calls of choices after the first that the response does not carry (n > 1).
    private List<FunctionCallContent> ExtraCalls(List<FunctionCallContent> known) =>
        [.. Raw.ExtraToolCalls().Where(c => !known.Exists(k => k.CallId == c.CallId && k.Name == c.Name))];

    private static List<FunctionCallContent> FunctionCalls(ChatResponse? response) =>
        response is null ? [] : [.. response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()];
}
