namespace RudderStack.AI;

/// <summary>A declared tool event (<see cref="AIOptions.EventRules"/>): each call of the tool sends one event named <see cref="Event"/>.</summary>
/// <param name="Event">The event name, for example <c>ticket_created</c>. Names starting with <c>ai_</c> or <c>mcp_</c> are reserved.</param>
public sealed record ToolEventRule(string Event)
{
    /// <summary>
    /// Extra properties from the call's arguments and result (null when the integration did not see them). SDK-owned
    /// names are ignored. If it throws, or its output takes the event over the 30,000-byte properties budget, the event
    /// is sent without them.
    /// </summary>
    public Func<object?, object?, IReadOnlyDictionary<string, object?>?>? Properties { get; init; }

    /// <summary>Send the event only when this returns true for the call's arguments and result. If it throws, nothing is sent.</summary>
    public Func<object?, object?, bool>? When { get; init; }

    /// <summary>A rule that sends <paramref name="eventName"/> for every call of the tool.</summary>
    public static implicit operator ToolEventRule(string eventName) => FromString(eventName);

    /// <summary>A rule that sends <paramref name="eventName"/> for every call of the tool.</summary>
    public static ToolEventRule FromString(string eventName) => new(eventName);
}
