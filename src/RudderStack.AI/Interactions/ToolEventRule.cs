namespace RudderStack.AI;

/// <summary>A declared tool event (<see cref="AIOptions.EventRules"/>): each call of the tool sends one event named <see cref="Event"/>.</summary>
/// <param name="Event">The event name, for example <c>ticket_created</c>. Names starting with <c>ai_</c> or <c>mcp_</c> are reserved.</param>
public sealed record ToolEventRule(string Event)
{
    /// <summary>A rule that sends <paramref name="eventName"/> for every call of the tool.</summary>
    public static implicit operator ToolEventRule(string eventName) => FromString(eventName);

    /// <summary>A rule that sends <paramref name="eventName"/> for every call of the tool.</summary>
    public static ToolEventRule FromString(string eventName) => new(eventName);
}
