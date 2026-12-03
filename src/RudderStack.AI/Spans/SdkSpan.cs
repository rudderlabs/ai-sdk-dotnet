extern alias Rudder;

using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>An SDK span in flight (Node <c>SdkSpanContext</c> + <c>WrapperSpan</c>): its IDs, parent and where its event goes.</summary>
internal sealed class SdkSpan
{
    private int ended;

    internal required string TraceId { get; init; }

    internal required string SpanId { get; init; }

    internal string? ParentSpanId { get; init; }

    internal SdkSpan? Parent { get; init; }

    internal Interaction? Interaction { get; init; }

    internal required DateTimeOffset StartedAt { get; init; }

    /// <summary>Start order, compared with OpenTelemetry model-call spans to tell which one is nested.</summary>
    internal long Seq { get; init; }

    /// <summary>A provider wrapper's model call.</summary>
    internal bool Call { get; init; }

    internal Rudder::RudderStack.IRudderAnalyticsClient? Client { get; init; }

    internal string? UserId { get; init; }

    internal string? AnonymousId { get; init; }

    internal string? InteractionId { get; init; }

    internal string? ConversationId { get; init; }

    /// <summary>The app's message context, copied when the span started.</summary>
    internal JsonObject? Context { get; init; }

    /// <summary>Span content kinds kept (masked) when the span is sent.</summary>
    internal required SpanCapture Kinds { get; init; }

    internal bool Ended => Volatile.Read(ref ended) != 0;

    /// <summary>Claims the end: true for the first caller only.</summary>
    internal bool TryEnd() => Interlocked.Exchange(ref ended, 1) == 0;
}

/// <summary>
/// An OpenTelemetry model-call span a span processor saw start: its interaction and start order. The dedup state the
/// OpenTelemetry package fills (Node <c>state.otelCallSpans</c>); nothing in core sets it.
/// </summary>
internal sealed class OtelCallOwner(string interactionId, long seq)
{
    internal string InteractionId { get; } = interactionId;

    internal long Seq { get; } = seq;

    internal bool Replaced { get; set; }
}
