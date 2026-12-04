namespace RudderStack.AI;

/// <summary>
/// The open interactions (Node <c>interaction-registry.ts</c> admission): at most <see cref="Limits.MaxOpenInteractions"/>
/// (a new one past the cap runs untracked), and stale ones ended <c>incomplete</c> with <c>end_reason: ttl_expired</c>.
/// The TTL is checked when interactions start and end, at most once a second: there is no timer. A paused interaction
/// keeps its slot through a weak reference: it frees the slot once the app drops it and it is collected, and a restore
/// that carries its pause token takes the slot over.
/// </summary>
internal static class InteractionRegistry
{
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(1);
    private static readonly object Gate = new();
    // Each open interaction with the order it was admitted (or resumed) in, for the join by a reused ID.
    private static readonly Dictionary<Interaction, long> Open = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, (WeakReference<Interaction> Ref, long Order)> Paused = new(StringComparer.Ordinal);
    private static DateTimeOffset nextSweep = DateTimeOffset.MinValue;
    private static long admitted;

    /// <summary>How long a pause waits for pricing in flight on another thread (a test seam; 5 s in production).</summary>
    internal static TimeSpan PricingWait { get; set; } = TimeSpan.FromSeconds(5);

    internal static int Count
    {
        get
        {
            lock (Gate)
            {
                PrunePaused();
                return Open.Count + Paused.Count;
            }
        }
    }

    /// <summary>Admits a restored interaction that carried the pause token of a live paused object: that object's slot becomes its.</summary>
    internal static Interaction? TakeOver(Interaction restored, string? token)
    {
        lock (Gate)
        {
            if (token is null || !Paused.Remove(token, out var paused) || !paused.Ref.TryGetTarget(out var original)) return null;
            Open[restored] = paused.Order; // keeps the paused object's admission order

            return original;
        }
    }

    /// <summary>The open (not paused, not ended) interaction with this ID; the most recently admitted when the ID was reused.</summary>
    internal static Interaction? FindOpen(string id)
    {
        lock (Gate) return Open.Where(o => o.Key.Id == id).OrderByDescending(o => o.Value).Select(o => o.Key).FirstOrDefault();
    }

    /// <summary>The open interactions, not the paused ones.</summary>
    internal static List<Interaction> OpenInteractions()
    {
        lock (Gate) return [.. Open.Keys];
    }

    /// <summary>A paused interaction leaves the open set but keeps its slot, weakly.</summary>
    internal static void Pause(Interaction interaction, string token)
    {
        lock (Gate)
        {
            if (!Open.Remove(interaction, out var order)) order = ++admitted;
            if (Paused.Count >= RudderStackAI.Options.Limits.MaxOpenInteractions) PrunePaused();
            Paused[token] = (new WeakReference<Interaction>(interaction), order);
        }
    }

    /// <summary>An in-process resume: the interaction is open again (it always succeeds).</summary>
    internal static void Resume(Interaction interaction, string? token)
    {
        lock (Gate)
        {
            // Reopening keeps the original lookup position (Node interaction-registry).
            var order = token is not null && Paused.Remove(token, out var paused) ? paused.Order : ++admitted;
            Open[interaction] = order;
        }
    }

    private static void PrunePaused()
    {
        foreach (var dead in Paused.Where(p => !p.Value.Ref.TryGetTarget(out _)).Select(p => p.Key).ToList()) Paused.Remove(dead);
    }

    /// <summary>Admits a new interaction; false (reported once) when the open ones are at the cap.</summary>
    internal static bool Admit(Interaction interaction)
    {
        Sweep();
        var max = RudderStackAI.Options.Limits.MaxOpenInteractions;
        if (TryAdmit(interaction, max)) return true;
        Sweep(force: true);
        if (TryAdmit(interaction, max)) return true;
        ErrorReporter.Report(
            ErrorKind.LimitReached,
            "maxOpenInteractions",
            new RudderStackAIException(
                ErrorKind.LimitReached,
                $"Limits.MaxOpenInteractions ({max}) interactions are open or paused; new ones run untracked until some end"));
        return false;
    }

    // Normal admission never enumerates: paused slots are pruned only when the cap is reached.
    private static bool TryAdmit(Interaction interaction, int max)
    {
        lock (Gate)
        {
            if (Open.Count + Paused.Count >= max) PrunePaused();
            if (Open.Count + Paused.Count >= max) return false;
            Open[interaction] = ++admitted;
            return true;
        }
    }

    /// <summary>Forgets an ended interaction, then sweeps.</summary>
    internal static void Remove(Interaction interaction, string? token = null)
    {
        lock (Gate)
        {
            Open.Remove(interaction);
            if (token is not null && Paused.TryGetValue(token, out var held) && held.Ref.TryGetTarget(out var target) && ReferenceEquals(target, interaction))
            {
                Paused.Remove(token);
            }
        }
        Sweep();
    }

    /// <summary>Ends open interactions older than the TTL; paused ones wait for their resume.</summary>
    internal static void Sweep(bool force = false)
    {
        var now = RudderStackAI.Clock.GetUtcNow();
        List<Interaction> open;
        lock (Gate)
        {
            if (!force && now < nextSweep) return;
            nextSweep = now + SweepEvery;
            open = [.. Open.Keys];
        }
        // Outside the registry lock: reading an interaction's state takes its own lock.
        var cutoff = now - RudderStackAI.Options.Limits.Ttl;
        var stale = open.Where(i => !i.Paused && i.StartedAt < cutoff).ToList();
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
            admitted = 0;
            Paused.Clear();
            PricingWait = TimeSpan.FromSeconds(5);
            nextSweep = DateTimeOffset.MinValue;
        }
    }
}
