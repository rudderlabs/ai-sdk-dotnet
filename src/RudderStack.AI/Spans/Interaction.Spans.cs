using System.Text.Json.Nodes;

namespace RudderStack.AI;

public sealed partial class Interaction
{
    private string? sdkTraceId;

    // The W3C trace the interaction's SDK spans share: the first span fixes it, an inherited trace included.
    internal string SpanTraceId(string? candidate = null, bool adopt = false)
    {
        lock (gate)
        {
            if (adopt && candidate is not null) sdkTraceId = candidate;
            return sdkTraceId ??= candidate ?? SpanEmitter.NewTraceId();
        }
    }

    internal EmitSource SpanSource => new(Interaction: analytics, Integration: adapterAnalytics);

    // The app's message context, copied as an event of this interaction carries it.
    internal JsonObject? SpanContext() => MessageContext.Build(appContext, sessionId);
}
