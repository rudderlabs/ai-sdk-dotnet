extern alias Rudder;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Rudder::RudderStack.Model;

namespace RudderStack.AI;

/// <summary>
/// SDK spans (Node <c>core/span.ts</c>): manual spans, provider-wrapper call spans and joined parents. Each ends in one
/// <c>ai_otel_span</c> event. Nothing here throws into the app.
/// </summary>
internal static class SpanEmitter
{
    private static long sequence;

    /// <summary>Makes a lowercase hex ID of the given byte length; never all zeros. Tests replace it with fixed IDs.</summary>
    internal static Func<int, string> IdSource { get; set; } = RandomId;

    /// <summary>OpenTelemetry model-call spans a span processor saw start (the OpenTelemetry package fills it).</summary>
    internal static ConditionalWeakTable<object, OtelCallOwner> OtelCallSpans { get; } = [];

    internal static string NewTraceId() => IdSource(16);

    internal static void ResetForTests()
    {
        IdSource = RandomId;
        Interlocked.Exchange(ref sequence, 0);
    }

    /// <summary>Starts a manual span current on the calling flow; a no-op handle when spans are off.</summary>
    internal static ISpan StartManual(SpanOptions options)
    {
        if (!RudderStackAI.Options.EmitSpans || Ambient.Untracked.Value) return NoopSpan.Instance;
        try
        {
            var ambient = RudderStackAI.CurrentInteraction ?? Ambient.Span.Value?.Interaction?.Resolve();
            var interaction = ambient is { Ended: false } ? ambient : null;
            if (interaction is { Untracked: true }) return NoopSpan.Instance;
            return new ManualSpan(Begin(interaction, SdkParent(interaction), RudderStackAI.Clock.GetUtcNow(), call: false), options);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "span.begin", ex);
            return NoopSpan.Instance;
        }
    }

    /// <summary>
    /// Starts the span of a provider wrapper's model call inside <paramref name="interaction"/>: null when spans are off.
    /// The wrapper runs the provider request under <see cref="Enter"/>, then calls <see cref="FinishWrapper"/>.
    /// </summary>
    internal static SdkSpan? BeginWrapper(Interaction interaction, DateTimeOffset startedAt)
    {
        if (!RudderStackAI.Options.EmitSpans || Ambient.Untracked.Value || interaction.Ended || interaction.Untracked) return null;
        try
        {
            return Begin(interaction, SdkParent(interaction), startedAt, call: true);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "span.begin", ex);
            return null;
        }
    }

    /// <summary>Makes <paramref name="span"/> the current span on the calling flow until disposed; spans started inside are its children.</summary>
    internal static IDisposable Enter(SdkSpan? span)
    {
        var previous = Ambient.Span.Value;
        if (span is not null) Ambient.Span.Value = span;
        return new Scope(span, previous);
    }

    /// <summary>
    /// Sends a wrapper's span and returns its ID for the call event's <c>span_id</c> (null when there is none). The
    /// span's status is error when <paramref name="call"/> has an <see cref="LlmCall.ErrorType"/>.
    /// </summary>
    internal static string? FinishWrapper(SdkSpan? span, Interaction interaction, LlmCall call, Exception? error = null)
    {
        if (span is null || span.Ended || span.Interaction != interaction || !span.TryEnd()) return null;
        try
        {
            var attributes = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["rudderstack.span_source"] = "wrapper" };
            attributes["gen_ai.operation.name"] = "chat";
            Put(attributes, "gen_ai.provider.name", call.Provider);
            Put(attributes, "gen_ai.request.model", call.RequestedModel ?? call.Model);
            Put(attributes, "gen_ai.response.model", call.Model);
            Put(attributes, "gen_ai.response.id", call.ResponseId);
            if (!call.UsageUnknown)
            {
                attributes["gen_ai.usage.input_tokens"] = call.InputTokens;
                attributes["gen_ai.usage.output_tokens"] = call.OutputTokens;
            }
            if (!string.IsNullOrEmpty(call.FinishReason)) attributes["gen_ai.response.finish_reasons"] = new JsonArray(call.FinishReason);

            var failed = call.ErrorType is not null;
            string? type = null, message = null;
            if (failed)
            {
                // Node: an exception's own type and message, else the error category as text.
                type = error?.GetType().Name ?? "string";
                message = error is null ? call.ErrorType : SafeMessage(error);
            }
            var name = $"chat {call.RequestedModel ?? call.Model ?? ""}".Trim();
            Send(span, new SpanDraft(name, attributes, call.EndedAt ?? RudderStackAI.Clock.GetUtcNow(), failed, type, message, ContentMasked: true));
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "span.finish", ex);
        }
        return span.SpanId;
    }

    /// <summary>
    /// The span a joined interaction's new spans nest under: <paramref name="spanId"/> in the interaction's trace; null
    /// when it is not a span ID.
    /// </summary>
    internal static SdkSpan? JoinedParent(Interaction interaction, string? spanId)
    {
        if (!ValidSpanId(spanId)) return null;
        return new SdkSpan
        {
            Interaction = interaction,
            InteractionId = interaction.Id,
            TraceId = interaction.SpanTraceId(),
            SpanId = spanId!,
            StartedAt = RudderStackAI.Clock.GetUtcNow(),
            Seq = Interlocked.Increment(ref sequence),
            Kinds = interaction.Capture.Spans,
        };
    }

    internal static bool ValidSpanId(string? id) => id is { Length: 16 } && IsLowerHex(id) && id.Any(c => c != '0');

    internal static bool ValidTraceId(string? id) => id is { Length: 32 } && IsLowerHex(id) && id.Any(c => c != '0');

    /// <summary>Sends the span's <c>ai_otel_span</c> event: no sampling, its own 32000-byte budget. Never throws.</summary>
    internal static void Send(SdkSpan span, SpanDraft draft)
    {
        try
        {
            // As in Node, an unconfigured client is not a warning: spans are optional extras.
            if (span.Client is not { } client)
            {
                DebugLog.Write("span dropped: no client");
                return;
            }
            if (SpanMessage.Build(span, draft) is not { } wire) return;
            FlushCoordinator.Remember(client);
            var options = new RudderOptions().SetTimestamp(wire.Timestamp.UtcDateTime).SetContext(wire.Context);
            if (wire.AnonymousId is not null) options.SetAnonymousId(wire.AnonymousId);
            try
            {
                // The client mints the messageId; Node's <trace_id>-<span_id> cannot be set through RudderAnalytics.
                client.Track(wire.UserId, SpanMessage.EventName, wire.Properties, options);
            }
            catch (Exception ex)
            {
                Warnings.Once(Warnings.TrackFailed, $"RudderStack client Track failed ({DebugLog.TypeName(ex)}); events may be lost");
                DebugLog.Write("Track threw", ex);
                return;
            }
            FlushCoordinator.Unflushed = true;
            ExitFlush.Arm();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "span", ex);
        }
    }

    internal static string? SafeMessage(Exception error)
    {
        try
        {
            return error.Message;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The innermost active SDK span of this interaction (of no interaction when null); ended ones are skipped.
    private static SdkSpan? SdkParent(Interaction? interaction)
    {
        var active = Ambient.Span.Value;
        while (active is not null && (active.Ended || active.Interaction != interaction)) active = active.Parent;
        return active;
    }

    private static SdkSpan Begin(Interaction? interaction, SdkSpan? active, DateTimeOffset startedAt, bool call)
    {
        EmitSource source;
        string? userId, anonymousId, interactionId = null, conversationId = null;
        JsonObject? context;
        SpanCapture kinds;
        if (interaction is not null)
        {
            source = interaction.SpanSource;
            (userId, anonymousId) = (interaction.UserId, interaction.AnonymousId);
            (interactionId, conversationId) = (interaction.Id, interaction.ConversationId);
            context = interaction.SpanContext();
            kinds = interaction.Capture.Spans;
        }
        else
        {
            var values = RudderStackAI.CurrentContext;
            var identity = IdentityResolver.Resolve(new IdentityInputs(), values);
            source = new EmitSource(Context: values?.Analytics);
            (userId, anonymousId) = (identity.UserId, identity.AnonymousId);
            context = MessageContext.Build(values?.Context, sessionId: null);
            kinds = CapturePolicyResolver.Resolve(RudderStackAI.Options.CaptureContent).Spans;
        }

        var candidate = active is not null ? (active.TraceId, active.SpanId) : W3cActivity();
        var traceId = interaction is not null ? interaction.SpanTraceId(candidate?.Trace) : candidate?.Trace ?? NewTraceId();
        return new SdkSpan
        {
            TraceId = traceId,
            SpanId = IdSource(8),
            ParentSpanId = candidate is { } c && c.Trace == traceId ? c.Span : null,
            Parent = active,
            Interaction = interaction,
            StartedAt = startedAt,
            Seq = Interlocked.Increment(ref sequence),
            Call = call,
            Client = ClientResolver.Resolve(source),
            UserId = userId,
            AnonymousId = anonymousId,
            InteractionId = interactionId,
            ConversationId = conversationId,
            Context = context,
            Kinds = kinds,
        };
    }

    // The ambient System.Diagnostics.Activity (what OpenTelemetry .NET spans are) when it carries a W3C trace.
    private static (string Trace, string Span)? W3cActivity()
    {
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity && activity.TraceId != default && activity.SpanId != default)
        {
            return (activity.TraceId.ToHexString(), activity.SpanId.ToHexString());
        }
        return null;
    }

    private static void Put(Dictionary<string, JsonNode?> attributes, string key, string? value)
    {
        if (value is not null) attributes[key] = value;
    }

    private static bool IsLowerHex(string id) => id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string RandomId(int bytes)
    {
        var buffer = new byte[bytes];
        do
        {
            RandomNumberGenerator.Fill(buffer);
        }
        while (buffer.All(b => b == 0));
        return Convert.ToHexString(buffer).ToLowerInvariant();
    }

    private sealed class Scope(SdkSpan? span, SdkSpan? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (span is not null && Interlocked.Exchange(ref disposed, 1) == 0 && ReferenceEquals(Ambient.Span.Value, span)) Ambient.Span.Value = previous;
        }
    }
}

/// <summary>The handle of a span that is not recorded: spans are off, or the work is the SDK's own.</summary>
internal sealed class NoopSpan : ISpan
{
    internal static readonly NoopSpan Instance = new();

    private NoopSpan()
    {
    }

    public string TraceId => "";

    public string SpanId => "";

    public void SetAttributes(IReadOnlyDictionary<string, object?> attributes)
    {
    }

    public void End(Exception? error = null)
    {
    }

    public void Dispose()
    {
    }
}
