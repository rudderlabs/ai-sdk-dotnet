namespace RudderStack.AI;

/// <summary>
/// Marks the flow while an SDK callback runs for an interaction, so <c>Pause</c> from inside it is refused. The marker
/// is an <see cref="AsyncLocal{T}"/>: it also flows into child tasks started inside a callback.
/// </summary>
internal static class CallbackGuard
{
    private sealed record Frame(Interaction? Owner, Frame? Parent);

    private static readonly AsyncLocal<Frame?> Current = new();

    /// <summary>Opens a callback scope of <paramref name="owner"/>; dispose it when the callback returns.</summary>
    internal static Scope Enter(Interaction owner) => Push(owner);

    /// <summary>Opens the <see cref="AIOptions.OnError"/> scope: a pause from the hook is allowed, whatever called it.</summary>
    internal static Scope EnterErrorHandler() => Push(null);

    /// <summary>True when the innermost callback on this flow that concerns <paramref name="interaction"/> is not an error hook.</summary>
    internal static bool InCallback(Interaction interaction)
    {
        for (var frame = Current.Value; frame is not null; frame = frame.Parent)
        {
            if (frame.Owner is null) return false;
            if (ReferenceEquals(frame.Owner, interaction)) return true;
        }
        return false;
    }

    internal static void ResetForTests() => Current.Value = null;

    private static Scope Push(Interaction? owner)
    {
        var previous = Current.Value;
        Current.Value = new Frame(owner, previous);
        return new Scope(previous);
    }

    internal readonly struct Scope(object? previous) : IDisposable
    {
        public void Dispose() => Current.Value = (Frame?)previous;
    }
}
