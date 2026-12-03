namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>
    /// Starts a manual span: current for spans and model-call spans started on this flow until it ends, then sent as one
    /// <c>ai_otel_span</c> event. The handle does nothing when <see cref="AIOptions.EmitSpans"/> is off. Never throws.
    /// </summary>
    /// <param name="options">The span's name, operation and first attributes.</param>
    /// <returns>The span; dispose it or call <see cref="ISpan.End"/> to send it.</returns>
    public static ISpan StartSpan(SpanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SpanEmitter.StartManual(options);
    }
}
