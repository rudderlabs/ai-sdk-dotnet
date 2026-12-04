using System.Text.Json;

namespace RudderStack.AI.OpenAI;

// One tracked HTTP exchange: the interaction it reports into, its span, and what it records (Go kit.Call).
internal sealed class TrackedCall
{
    internal const string Integration = "openai";

    internal required Interaction Interaction { get; init; }

    // The integration opened the interaction for this call and ends it.
    internal required bool Ephemeral { get; init; }

    internal SdkSpan? Span { get; init; }

    internal required string Provider { get; init; }

    internal required RudderStackOpenAIOptions Options { get; init; }

    internal required bool IsChat { get; init; }

    internal required bool Streamed { get; init; }

    // The request: its model, forced tool and messages.
    internal required JsonElement Request { get; init; }

    internal string? Model { get; init; }

    internal string? ForcedTool { get; init; }

    internal DateTimeOffset StartedAt { get; init; }

    internal object? InputMessages { get; init; }

    internal object? KeptMessages { get; init; }

    // The call's streamed output is read (answer text, tool-call content): something consumes it.
    internal bool WantsText { get; init; }

    internal bool WantsContent { get; init; }

    // Closes the open-stream count of a streamed request.
    internal Action? CloseStream { get; init; }

    internal DateTimeOffset? FirstTokenAt { get; set; }

    internal DateTimeOffset? EndedAt { get; set; }

    // Adds the call's observed boundaries and the app's labels, reports it and finishes its span.
    internal bool Record(LlmCall call, Exception? error = null)
    {
        var report = call with
        {
            Integration = Integration,
            Provider = call.Provider ?? Provider,
            StartedAt = StartedAt,
            EndedAt = EndedAt ?? RudderStackAI.Clock.GetUtcNow(),
            FirstTokenAt = FirstTokenAt,
            CallPurpose = Options.CallPurpose,
            FallbackUsed = Options.FallbackUsed,
            Byok = Options.Byok,
            InputMessages = InputMessages,
            KeptMessages = KeptMessages,
            SpanId = Span?.SpanId,
        };
        // The span goes out first, then the call event that joins it by span_id.
        SpanEmitter.FinishWrapper(Span, Interaction, report, error);
        return Interaction.RecordCall(report);
    }

    // A repeated response (same ID) adds no tool calls; a call that forces one named tool marks its calls as structured-output candidates.
    internal void RecordTools(IEnumerable<ToolCall> tools)
    {
        foreach (var tool in tools)
        {
            Interaction.RecordToolCall(ForcedTool is not null && tool.Name == ForcedTool ? tool with { StructuredCandidate = true } : tool);
        }
    }

    internal void EndEphemeral(string? errorType = null)
    {
        if (!Ephemeral) return;
        if (errorType is null) Interaction.End();
        else Interaction.End(new EndOptions { Status = ErrorClassifier.StatusFor(errorType), ErrorType = errorType });
    }

    // A call that failed before or instead of an answer: its model and error type only.
    internal void RecordFailure(string errorType, Exception? error = null)
    {
        Record(new LlmCall { Model = Model, RequestedModel = Model, ErrorType = errorType, UsageUnknown = true }, error);
        EndEphemeral(errorType);
    }
}
