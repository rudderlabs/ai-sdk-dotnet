namespace RudderStack.AI;

/// <summary>Caps on the memory the SDK holds. Each must be positive.</summary>
/// <param name="MaxOpenInteractions">Interactions open or paused at once; past it, new ones are not tracked.</param>
/// <param name="InteractionTtl">How long an interaction may stay open (1 hour when <see langword="null"/>); past it, it ends as <c>incomplete</c>.</param>
/// <param name="MaxCallsPerInteraction">Model calls and tool calls kept per interaction; past it, totals keep counting without per-call detail.</param>
/// <param name="MaxMapEntries">Entries in each of the SDK's own lookup maps; the oldest go first.</param>
public sealed record Limits(
    int MaxOpenInteractions = 10000,
    TimeSpan? InteractionTtl = null,
    int MaxCallsPerInteraction = 1000,
    int MaxMapEntries = 10000)
{
    internal static readonly TimeSpan DefaultInteractionTtl = TimeSpan.FromHours(1);

    /// <summary><see cref="InteractionTtl"/>, or its default.</summary>
    internal TimeSpan Ttl => InteractionTtl ?? DefaultInteractionTtl;
}
