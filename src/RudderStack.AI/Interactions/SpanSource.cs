namespace RudderStack.AI;

/// <summary>Internal evidence of a span-sourced call (Node <c>span-call-rules.ts</c>): what the nested-span rule reads.</summary>
internal sealed class SpanSource
{
    internal required string TraceId { get; init; }

    internal required string SpanId { get; init; }

    internal string? ParentSpanId { get; init; }

    internal string? ResponseId { get; init; }

    internal string? RequestModel { get; init; }

    internal string? ResponseModel { get; init; }

    internal double Start { get; init; }

    internal double End { get; init; }

    internal bool Usage { get; init; }

    internal bool Output { get; init; }

    internal bool Error { get; init; }

    internal bool Llm { get; init; }

    internal List<string> Ancestors
    {
        get;
        set
        {
            field = value;
            ancestorSet = null;
        }
    } = [];

    internal bool HasAncestor(string id) => (ancestorSet ??= [.. Ancestors]).Contains(id);

    /// <summary>True only when the known parent edges reach a root; a missing edge stays unknown.</summary>
    internal bool AncestorsComplete { get; set; }

    private HashSet<string>? ancestorSet;

    internal SpanSource Clone() => (SpanSource)MemberwiseClone();
}

/// <summary>Decides which span-sourced calls a surrounding span makes redundant (Node <c>skippedSpanCalls</c>).</summary>
internal static class SpanCallRules
{
    /// <summary>Wrappers, framework reports and merged wrapper twins are always authoritative.</summary>
    private static bool Skippable(RecordedCall c) => c.Span is not null && c.FromSpan && !c.Matched && !c.CallEventEmitted;

    internal static HashSet<RecordedCall> Skipped(IReadOnlyList<RecordedCall> calls, double endedAtMs)
    {
        var tagged = calls.Where(c => c.Span is not null).ToList();
        var decisions = new Dictionary<RecordedCall, bool>(ReferenceEqualityComparer.Instance);
        var visiting = new HashSet<RecordedCall>(ReferenceEqualityComparer.Instance);
        // Snapshot evidence is untrusted: a chain deeper than any real trace counts as a cycle instead of overflowing the stack.
        const int MaxDepth = 256;

        static bool? Descendant(SpanSource child, SpanSource parent)
        {
            if (child.TraceId != parent.TraceId) return false;
            if (child.HasAncestor(parent.SpanId)) return true;
            // A shared ancestor proves separate branches without needing its own parent edge.
            if (child.AncestorsComplete || child.Ancestors.Exists(parent.HasAncestor)) return false;
            return null;
        }

        // true = keep, false = skip; null = cycle (counts as not keep).
        bool? Decide(RecordedCall call)
        {
            if (!Skippable(call)) return true;
            if (decisions.TryGetValue(call, out var known)) return known;
            if (visiting.Count >= MaxDepth || !visiting.Add(call)) return null;
            var node = call.Span!;
            var keep = true;
            var models = new[] { node.RequestModel, node.ResponseModel }.Where(m => !string.IsNullOrEmpty(m)).ToList();
            var prepNode = node.Llm && !node.Usage && string.IsNullOrEmpty(node.ResponseId) && !node.Output && !node.Error;
            foreach (var other in tagged)
            {
                var evidence = other.Span!;
                if (ReferenceEquals(other, call) || evidence.TraceId != node.TraceId) continue;
                var below = Descendant(evidence, node);
                var prep = prepNode && evidence.Usage && evidence.Start >= node.Start - 1 && evidence.Start <= endedAtMs &&
                    below == false && Descendant(node, evidence) == false;
                var nested = false;
                if (below == true)
                {
                    var sameModel = new[] { evidence.RequestModel, evidence.ResponseModel }.Any(m => m is not null && models.Contains(m));
                    var overlaps = evidence.Start <= node.End && node.Start <= evidence.End;
                    nested = (string.IsNullOrEmpty(node.ResponseId) || node.ResponseId == evidence.ResponseId) &&
                        (!string.IsNullOrEmpty(evidence.ResponseId) || evidence.Usage) &&
                        (node.Error ? evidence.Error && sameModel && overlaps : !string.IsNullOrEmpty(evidence.ResponseId) || (sameModel && overlaps));
                }
                if ((prep || nested) && Decide(other) == true)
                {
                    keep = false;
                    break;
                }
            }
            visiting.Remove(call);
            decisions[call] = keep;
            return keep;
        }

        foreach (var call in tagged) Decide(call);
        return [.. decisions.Where(d => !d.Value).Select(d => d.Key)];
    }
}
