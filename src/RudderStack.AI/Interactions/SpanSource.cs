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

    internal List<string> Ancestors { get; set; } = [];

    /// <summary>True only when the known parent edges reach a root; a missing edge stays unknown.</summary>
    internal bool AncestorsComplete { get; set; }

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

        static bool? Descendant(SpanSource child, SpanSource parent)
        {
            if (child.TraceId != parent.TraceId) return false;
            if (child.Ancestors.Contains(parent.SpanId)) return true;
            // A shared ancestor proves separate branches without needing its own parent edge.
            if (child.AncestorsComplete || child.Ancestors.Exists(parent.Ancestors.Contains)) return false;
            return null;
        }

        // true = keep, false = skip; null = cycle (counts as not keep).
        bool? Decide(RecordedCall call)
        {
            if (!Skippable(call)) return true;
            if (decisions.TryGetValue(call, out var known)) return known;
            if (!visiting.Add(call)) return null;
            var node = call.Span!;
            var keep = true;
            foreach (var other in tagged)
            {
                var evidence = other.Span!;
                if (ReferenceEquals(other, call) || evidence.TraceId != node.TraceId) continue;
                var prep = node.Llm && !node.Usage && string.IsNullOrEmpty(node.ResponseId) && !node.Output && !node.Error &&
                    evidence.Usage && evidence.Start >= node.Start - 1 && evidence.Start <= endedAtMs &&
                    Descendant(evidence, node) == false && Descendant(node, evidence) == false;
                var models = new[] { node.RequestModel, node.ResponseModel }.Where(m => !string.IsNullOrEmpty(m)).ToList();
                var sameModel = new[] { evidence.RequestModel, evidence.ResponseModel }.Any(m => m is not null && models.Contains(m));
                var overlaps = evidence.Start <= node.End && node.Start <= evidence.End;
                var nested = Descendant(evidence, node) == true &&
                    (string.IsNullOrEmpty(node.ResponseId) || node.ResponseId == evidence.ResponseId) &&
                    (!string.IsNullOrEmpty(evidence.ResponseId) || evidence.Usage) &&
                    (node.Error ? evidence.Error && sameModel && overlaps : !string.IsNullOrEmpty(evidence.ResponseId) || (sameModel && overlaps));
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
