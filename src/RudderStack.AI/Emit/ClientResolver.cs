extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>Picks the client an event goes through: interaction, then context, then integration, then configured.</summary>
internal static class ClientResolver
{
    internal static IRudderAnalyticsClient? Resolve(EmitSource source) =>
        source.Interaction ?? source.Context ?? source.Integration ?? RudderStackAI.Options.Analytics;
}
