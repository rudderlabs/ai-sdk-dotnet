namespace RudderStack.AI;

/// <summary>
/// The SDK's ambient state, one <see cref="AsyncLocal{T}"/> per slot. A value set in a synchronous method is the
/// caller's; it flows into awaited code and child tasks, never back out of an async method.
/// </summary>
internal static class Ambient
{
    /// <summary>The merged <see cref="RudderStackAI.UseContext(AIContextValues)"/> values in force.</summary>
    internal static readonly AsyncLocal<AIContextValues?> Context = new();

    /// <summary>The current interaction.</summary>
    internal static readonly AsyncLocal<Interaction?> Interaction = new();

    /// <summary>The scope an interaction's <c>Activate()</c> opened.</summary>
    internal static readonly AsyncLocal<ActivationScope?> Activation = new();

    /// <summary>The interaction whose stream report runs on this flow (its <c>End</c> must not wait for itself).</summary>
    internal static readonly AsyncLocal<Interaction?> Report = new();

    /// <summary>The scope a <c>JoinInteraction</c> opened.</summary>
    internal static readonly AsyncLocal<object?> Join = new();

    /// <summary>The current SDK span.</summary>
    internal static readonly AsyncLocal<SdkSpan?> Span = new();

    /// <summary>Set while the SDK makes its own model calls (classifier, evaluator): nothing inside is tracked.</summary>
    internal static readonly AsyncLocal<bool> Untracked = new();

    /// <summary>Clears every slot on the calling flow.</summary>
    internal static void ResetForTests()
    {
        Context.Value = null;
        Interaction.Value = null;
        Activation.Value = null;
        Report.Value = null;
        Join.Value = null;
        Span.Value = null;
        Untracked.Value = false;
    }
}
