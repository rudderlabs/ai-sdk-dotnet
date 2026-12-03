namespace RudderStack.AI;

/// <summary>
/// The open interactions (Node <c>interaction-registry.ts</c> admission): at most <see cref="Limits.MaxOpenInteractions"/>
/// (a new one past the cap runs untracked), and stale ones ended <c>incomplete</c> with <c>end_reason: ttl_expired</c>.
/// The TTL is checked when interactions start and end, at most once a second: there is no timer.
/// </summary>
internal static class InteractionRegistry
{
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(1);
    private static readonly object Gate = new();
    private static readonly HashSet<Interaction> Open = new(ReferenceEqualityComparer.Instance);
    private static DateTimeOffset nextSweep = DateTimeOffset.MinValue;

    internal static int Count
    {
        get
        {
            lock (Gate) return Open.Count;
        }
    }

    /// <summary>Admits a new interaction; false (reported once) when the open ones are at the cap.</summary>
    internal static bool Admit(Interaction interaction)
    {
        Sweep();
        var max = RudderStackAI.Options.Limits.MaxOpenInteractions;
        lock (Gate)
        {
            if (Open.Count < max)
            {
                Open.Add(interaction);
                return true;
            }
        }
        Sweep(force: true);
        lock (Gate)
        {
            if (Open.Count < max)
            {
                Open.Add(interaction);
                return true;
            }
        }
        ErrorReporter.Report(
            ErrorKind.LimitReached,
            "maxOpenInteractions",
            new RudderStackAIException(
                ErrorKind.LimitReached,
                $"Limits.MaxOpenInteractions ({max}) interactions are open or paused; new ones run untracked until some end"));
        return false;
    }

    /// <summary>Forgets an ended interaction, then sweeps.</summary>
    internal static void Remove(Interaction interaction)
    {
        lock (Gate) Open.Remove(interaction);
        Sweep();
    }

    /// <summary>Ends open interactions older than the TTL; paused ones wait for their resume.</summary>
    internal static void Sweep(bool force = false)
    {
        var now = RudderStackAI.Clock.GetUtcNow();
        List<Interaction> stale;
        lock (Gate)
        {
            if (!force && now < nextSweep) return;
            nextSweep = now + SweepEvery;
            var cutoff = now - RudderStackAI.Options.Limits.Ttl;
            stale = [.. Open.Where(i => !i.Paused && i.StartedAt < cutoff)];
        }
        foreach (var interaction in stale) interaction.End(new EndOptions { Status = "incomplete", EndReason = "ttl_expired" });
        if (stale.Count > 0)
        {
            ErrorReporter.Report(
                ErrorKind.LimitReached,
                "interactionTtl",
                new RudderStackAIException(
                    ErrorKind.LimitReached,
                    $"{stale.Count} interaction(s) stayed open past Limits.InteractionTtl; ended as incomplete"));
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Open.Clear();
            nextSweep = DateTimeOffset.MinValue;
        }
    }
}
