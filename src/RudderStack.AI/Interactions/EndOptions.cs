namespace RudderStack.AI;

/// <summary>How <see cref="Interaction.End"/> ends the answer. Unset fields are derived from the recorded calls.</summary>
public sealed record EndOptions
{
    /// <summary>
    /// <c>success</c>, <c>error</c>, <c>timeout</c>, <c>cancelled</c>, <c>incomplete</c>, <c>blocked</c> or <c>paused</c>; an
    /// invalid value warns and the status is derived from the calls. A generic <c>error</c> with <c>app_error</c> keeps a
    /// current provider failure.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>The <c>error_type</c> of a failed answer.</summary>
    public string? ErrorType { get; init; }

    /// <summary>The answer text, sent as <c>response_text</c> only with content capture on.</summary>
    public string? ResponseText { get; init; }

    /// <summary>Custom properties; SDK-owned names are ignored and content names need content capture.</summary>
    public IReadOnlyDictionary<string, object?>? ExtraProperties { get; init; }

    /// <summary>What a <c>paused</c> answer waits for: <c>approval</c>, <c>human_input</c>, <c>deferred_tool</c>, <c>auth_required</c> or <c>other</c>.</summary>
    public string? PauseReason { get; init; }

    /// <summary>Why a <c>blocked</c> answer was blocked: <c>guardrail</c>, <c>policy</c>, <c>unsupported</c>, <c>skipped</c> or <c>other</c>.</summary>
    public string? BlockReason { get; init; }

    /// <summary>The client went away before the answer finished (<c>client_disconnected</c>).</summary>
    public bool? ClientDisconnected { get; init; }

    // The SDK closing an open interaction (shutdown, TTL): the answer is incomplete and never waits.
    internal string? EndReason { get; init; }
}
