extern alias Rudder;

using Rudder::RudderStack.Model;

namespace RudderStack.AI;

/// <summary>
/// The message context the client is handed: the app's keys plus our <c>wrapperLibrary</c>, with an outer layer's
/// nested inside ours, never replacing it. <c>library</c> stays the client's own (<see cref="RudderContext"/> sets it).
/// </summary>
internal static class WrapperLibrary
{
    internal const string Key = "wrapperLibrary";

    internal static RudderContext MessageContext(IDictionary<string, object?>? app, string integration, object? outer)
    {
        var context = new RudderContext();
        if (app is not null)
        {
            foreach (var (key, value) in app)
            {
                if (key is not ("library" or Key)) context[key] = value!;
            }
        }
        context[Key] = Ours(integration, outer);
        return context;
    }

    private static Dictionary<string, object?> Ours(string integration, object? outer)
    {
        var ours = new Dictionary<string, object?>(5, StringComparer.Ordinal)
        {
            ["name"] = RudderStackAI.LibraryName,
            ["version"] = RudderStackAI.Version,
            ["specVersion"] = RudderStackAI.SpecVersion,
            ["integration"] = string.IsNullOrEmpty(integration) ? "manual" : integration,
        };
        // As Node's `if (app.wrapperLibrary)`: a falsy value is not nested.
        if (outer is not (null or false or "")) ours[Key] = outer;
        return ours;
    }
}
