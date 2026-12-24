using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>One recorded model call (or an aggregate), as the totals, breakdown and call event read it.</summary>
internal sealed class RecordedCall
{
    internal string? Provider { get; set; }

    internal string? Model { get; set; }

    // The model as reported, for pricing and hooks; Model is canonical.
    internal string? RawModel { get; set; }

    internal string? UsageModel => RawModel ?? Model;

    internal string? RequestedModel { get; set; }

    internal int CallCount { get; set; } = 1;

    internal int ErrorCount { get; set; }

    internal long InputTokens { get; set; }

    internal long OutputTokens { get; set; }

    internal long? ReasoningTokens { get; set; }

    internal long CachedInputTokens { get; set; }

    internal long CacheWriteTokens { get; set; }

    internal long CacheWrite1hTokens { get; set; }

    internal string? ServiceTier { get; set; }

    internal long ServerToolCallCount { get; set; }

    internal IReadOnlyDictionary<string, int>? ServerToolCalls { get; set; }

    internal decimal? ServerToolCostUsd { get; set; }

    internal decimal? CostUsd { get; set; }
    internal CostSource? CostSource { get; set; }

    internal bool CostExplicit { get; set; }

    internal (decimal Usd, CostSource Source)? ReportedCost { get; set; }

    internal decimal? Credits { get; set; }

    internal bool CreditsExplicit { get; set; }

    internal string? AgentName { get; set; }

    internal string? CallPurpose { get; set; }

    internal bool? FallbackUsed { get; set; }

    internal bool? Byok { get; set; }

    // Fractional after a restore; events send it rounded half up.
    internal double? LatencyMs { get; set; }

    internal double? TimeToFirstTokenMs { get; set; }

    // The first token this call offers the answer; it counts only while the merged call is a success.
    internal DateTimeOffset? AnswerFirstTokenAt { get; set; }

    // The call's output text for the answer a span stands for; null once its call is filtered out.
    internal string? AnswerText { get; set; }

    internal bool AnswerFiltered { get; set; }

    internal string? FinishReason { get; set; }

    internal string? ErrorType { get; set; }

    internal string? ResponseId { get; set; }

    internal bool UsageKnown { get; set; } = true;

    internal bool FromSpan { get; set; }

    // Merged with its twin from the other source: no further twin joins it.
    internal bool Matched { get; set; }

    internal DateTimeOffset StartedAt { get; set; }

    internal DateTimeOffset EndedAt { get; set; }

    internal CallContentFields? Content { get; set; }

    // The capture report of the content's event: the call event reads the shared app context once.
    internal CaptureReport? CaptureReport { get; set; }

    internal string? SpanId { get; set; }

    internal long CallIndex { get; set; }

    internal bool CallEventPending { get; set; }

    // The call event was sent (a snapshot writes it so a restored record is not sent twice).
    internal bool CallEventEmitted { get; set; }

    // Place in the segment's order of model and tool calls (settles a tool call's wait), and the report number.
    internal int Order { get; set; }

    internal int ReportSequence { get; set; }

    // Evidence of a span-sourced report, for the nested-span rule.
    internal SpanSource? Span { get; set; }

    // Only the hook for this revision can publish credits.
    internal long Revision { get; set; }

    // The current pricing basis has an outstanding hook.
    internal bool PricingActive { get; set; }

    internal int PricingAttempts { get; set; }

    // Set on a folded group: what its folded reports had.
    internal FoldFlags? Overflow { get; set; }

    internal RecordedCall Clone() => (RecordedCall)MemberwiseClone();

    internal bool ApplyEstimatedCost(string? model, bool registeredOnly = false)
    {
        if (CostCalculator.Price(Provider, model, InputTokens, OutputTokens, CachedInputTokens, CacheWriteTokens,
            CacheWrite1hTokens, ServiceTier, ServerToolCalls, registeredOnly) is not { } priced)
        {
            return false;
        }
        CostUsd = priced.CostUsd;
        CostSource = priced.Source;
        ServerToolCostUsd = priced.ServerToolCostUsd;
        return true;
    }

    internal void ApplyReportedCost(bool preferRegistered)
    {
        if (ReportedCost is not null && preferRegistered && UsageKnown &&
            (InputTokens > 0 || OutputTokens > 0) && ErrorType != "cancelled" &&
            ApplyEstimatedCost(UsageModel, registeredOnly: true))
        {
            CostExplicit = false;
            return;
        }
        CostUsd = ReportedCost?.Usd;
        CostSource = ReportedCost?.Source;
        CostExplicit = ReportedCost is not null;
        ServerToolCostUsd = null;
    }
}

/// <summary>What the reports folded into one group had, for the "known only when every report had one" rules.</summary>
internal sealed class FoldFlags
{
    internal bool Ok { get; set; }

    internal bool UnpricedOk { get; set; }

    internal bool UnpricedServerTools { get; set; }

    internal bool UncreditedOk { get; set; }

    internal static FoldFlags Of(RecordedCall c) => new()
    {
        Ok = c.ErrorType is null,
        UnpricedOk = c.ErrorType is null && c.CostUsd is null,
        UnpricedServerTools = c.ServerToolCallCount > 0 && c.ServerToolCostUsd is null,
        UncreditedOk = c.ErrorType is null && c.Credits is null,
    };
}

/// <summary>
/// The model calls of one answer segment (Node <c>interaction.ts</c> call accounting): response-ID dedup, wrapper/span
/// twin merge, calls past <see cref="Limits.MaxCallsPerInteraction"/> folded into their breakdown group, the last call's
/// outcome, and the totals and <c>usage_breakdown</c> built from them. Not thread-safe: the owning interaction locks.
/// </summary>
internal sealed class CallAccounting
{
    // Response keys this interaction saw; a null value is a key from an earlier segment (counted, no record).
    private readonly Dictionary<string, RecordedCall?> seen = new(StringComparer.Ordinal);
    private readonly LinkedList<string> seenOrder = new();

    internal List<RecordedCall> Calls { get; } = [];

    // Calls past the cap, one aggregate per breakdown group.
    internal Dictionary<string, RecordedCall> Overflow { get; } = new(StringComparer.Ordinal);

    // Folded calls whose call event is pending, aggregated per group.
    internal Dictionary<string, RecordedCall> PendingOverflow { get; } = new(StringComparer.Ordinal);

    internal HashSet<RecordedCall> PendingTwinFolds { get; } = [];

    // Reports in this segment (folded ones included).
    internal int Reports { get; set; }

    // call_index of the next call minus 1: the calls reported before it, across pauses.
    internal long CallSequence { get; set; }

    internal RecordedCall? Last { get; set; }

    internal (RecordedCall Call, int Seq)? LastOk { get; set; }

    // An output-cap finish the app accepted (AcceptOutput).
    internal RecordedCall? Accepted { get; set; }

    internal int Compactions { get; set; }

    internal bool CapReported { get; set; }

    internal IEnumerable<RecordedCall> AllCalls => Overflow.Count == 0 ? Calls : Calls.Concat(Overflow.Values);

    internal static string BreakdownKey(RecordedCall c) =>
        string.Join('\u0001', c.AgentName ?? "", c.CallPurpose ?? "", c.Provider ?? "", c.Model ?? "", c.RequestedModel ?? "", c.ServiceTier ?? "");

    internal static string ResponseKey(string? provider, string responseId) => (provider ?? "") + '\u0001' + responseId;

    /// <summary>
    /// The call a report joins: the one counted under its response key (<c>Counted</c>; null when an earlier segment
    /// counted it), else the other source's unmatched twin. <paramref name="agentName"/> is the report's own.
    /// </summary>
    internal (RecordedCall? Call, bool Counted) Match(string? responseKey, RecordedCall report, string? agentName) =>
        responseKey is not null && seen.TryGetValue(responseKey, out var earlier)
            ? (earlier, true)
            : (Twin(Calls, report.Provider, report.RawModel, agentName, report.ResponseId, report.FromSpan, report.StartedAt, report.EndedAt), false);

    /// <summary>The remembered response keys as (provider, response ID) pairs, in snapshot order (UTF-16 ordinal).</summary>
    internal List<(string Provider, string Id)> SeenPairs()
    {
        var pairs = seen.Keys.Select(k => { var i = k.IndexOf('\u0001'); return (k[..i], k[(i + 1)..]); }).ToList();
        pairs.Sort((a, b) => a.Item1 != b.Item1 ? string.CompareOrdinal(a.Item1, b.Item1) : string.CompareOrdinal(a.Item2, b.Item2));
        return pairs;
    }

    /// <summary>Puts the seen keys in snapshot order, which also decides which an in-process cap evicts first.</summary>
    internal void OrderSeen()
    {
        var pairs = SeenPairs();
        var kept = pairs.ToDictionary(p => ResponseKey(p.Provider, p.Id), p => seen[ResponseKey(p.Provider, p.Id)], StringComparer.Ordinal);
        seen.Clear();
        seenOrder.Clear();
        foreach (var (Provider, Id) in pairs)
        {
            var key = ResponseKey(Provider, Id);
            seen[key] = kept[key];
            seenOrder.AddLast(key);
        }
    }

    /// <summary>A response key an earlier segment counted (no record), as a restored snapshot lists it.</summary>
    internal void RestoreSeen(string provider, string id, int max)
    {
        var key = ResponseKey(provider, id);
        if (seen.Count >= max || seen.ContainsKey(key)) return;
        seen[key] = null;
        seenOrder.AddLast(key);
    }

    /// <summary>Points a seen key at a restored record that carries its response ID.</summary>
    internal void BindSeen(RecordedCall call)
    {
        if (string.IsNullOrEmpty(call.ResponseId)) return;
        var key = ResponseKey(call.Provider, call.ResponseId);
        if (seen.ContainsKey(key)) seen[key] = call;
    }

    internal bool HasResponse(string? provider, string responseId) => seen.ContainsKey(ResponseKey(provider, responseId));

    /// <summary>Whether <paramref name="call"/> is the other source's report of the same call, not merged yet.</summary>
    internal static bool IsTwin(RecordedCall call, bool fromSpan) => call.FromSpan != fromSpan && !call.Matched;

    /// <summary>Whether a repeat of <paramref name="earlier"/> adds metadata it lacks or changes its flags.</summary>
    internal static bool Enriches(RecordedCall earlier, RecordedCall report) =>
        (report.AgentName is not null && earlier.AgentName is null) ||
        (report.CallPurpose is not null && earlier.CallPurpose is null) ||
        (report.FallbackUsed is { } f && f != earlier.FallbackUsed) ||
        (report.Byok is { } b && b != earlier.Byok);

    /// <summary>A repeat fills in missing metadata and updates the flags.</summary>
    internal static void Enrich(RecordedCall earlier, RecordedCall report, bool repeat, bool priced)
    {
        earlier.AgentName ??= report.AgentName;
        earlier.CallPurpose ??= report.CallPurpose;
        if (!repeat)
        {
            earlier.FallbackUsed = report.FallbackUsed ?? earlier.FallbackUsed;
            earlier.Byok = report.Byok ?? earlier.Byok;
        }
        if (!earlier.CreditsExplicit)
        {
            earlier.Credits = repeat || priced ? report.Credits : earlier.Credits ?? report.Credits;
            earlier.CreditsExplicit = report.CreditsExplicit;
        }
    }

    internal static RecordedCall? PendingTwin(IEnumerable<RecordedCall> pending, RecordedCall report)
    {
        if (report.ResponseId is not null)
        {
            var exact = pending.FirstOrDefault(call => IsTwin(call, report.FromSpan) &&
                call.Provider == report.Provider && call.ResponseId == report.ResponseId);
            if (exact is not null) return exact;
        }
        return Twin(pending, report.Provider, report.RawModel, report.AgentName, report.ResponseId,
            report.FromSpan, report.StartedAt, report.EndedAt);
    }

    /// <summary>The other source's unmatched report of the same call: same provider, compatible model and agent, overlapping window.</summary>
    private static RecordedCall? Twin(IEnumerable<RecordedCall> candidates, string? provider, string? model, string? agentName, string? responseId, bool fromSpan, DateTimeOffset startedAt, DateTimeOffset endedAt)
    {
        RecordedCall? best = null;
        var bestDistance = double.MaxValue;
        var slack = TimeSpan.FromMilliseconds(1);
        foreach (var c in candidates)
        {
            if (c.FromSpan == fromSpan || c.Matched || (c.Provider ?? "") != (provider ?? "")) continue;
            if (c.AgentName is { Length: > 0 } a && agentName is { Length: > 0 } b && a != b) continue;
            if (!string.IsNullOrEmpty(c.ResponseId) && !string.IsNullOrEmpty(responseId)) continue;
            if (!SameModel(c.RawModel ?? c.Model, model) || c.StartedAt > endedAt + slack || startedAt > c.EndedAt + slack) continue;
            var distance = Math.Abs((c.StartedAt - startedAt).TotalMilliseconds) + Math.Abs((c.EndedAt - endedAt).TotalMilliseconds);
            if (best is null || distance < bestDistance)
            {
                best = c;
                bestDistance = distance;
            }
        }
        return best;
    }

    /// <summary>Counts a new call: its <c>call_index</c>, outcome and place (stored, or folded past the cap). False when folded.</summary>
    internal bool Admit(RecordedCall call, string? responseKey, int max)
    {
        Reports++;
        call.CallIndex = CallSequence + 1;
        CallSequence = Totals.Add(CallSequence, call.CallCount);
        NoteOutcome(call);
        if (responseKey is not null) AdmitSeen(responseKey, call, max);
        if (Calls.Count < max)
        {
            Calls.Add(call);
            return true;
        }
        if (call.PricingActive) PendingTwinFolds.Add(call);
        else Fold(call);
        return false;
    }

    internal bool FoldPendingTwin(RecordedCall call)
    {
        if (!PendingTwinFolds.Remove(call)) return false;
        Fold(call);
        return true;
    }

    private void Fold(RecordedCall call)
    {
        // Past the cap only totals are kept.
        call.Content = null;
        call.SpanId = null;
        var key = BreakdownKey(call);
        if (Overflow.TryGetValue(key, out var folded))
        {
            FoldInto(folded, call);
        }
        else
        {
            var first = call.Clone();
            first.Matched = true;
            first.CallEventPending = false;
            first.CaptureReport = null;
            first.Overflow = FoldFlags.Of(call);
            Overflow[key] = first;
        }
    }

    /// <summary>Adds a folded call's pending call event to its group's aggregate.</summary>
    internal void PendOverflowEvent(RecordedCall call)
    {
        var key = BreakdownKey(call);
        if (PendingOverflow.TryGetValue(key, out var pending))
        {
            FoldInto(pending, call);
        }
        else
        {
            var first = call.Clone();
            first.Overflow = FoldFlags.Of(call);
            PendingOverflow[key] = first;
        }
    }

    /// <summary>A twin report of <paramref name="kept"/>: a twin that stands for more calls takes more places in <c>call_index</c>.</summary>
    internal void MergeTwin(RecordedCall kept, RecordedCall later)
    {
        CallSequence = Totals.Add(CallSequence, Math.Max(0, later.CallCount - kept.CallCount));
        MergeInto(kept, later);
        var seq = Calls.IndexOf(kept);
        if (seq >= 0) NoteOutcome(kept, seq);
    }

    /// <summary>The status a hint or the last call gives, unless a later call replaced it (Node <c>#providerFailure</c>).</summary>
    internal (string Status, string ErrorType)? ProviderFailure(OutcomeHint? hint)
    {
        if (hint is { } h && h.Calls == Reports)
        {
            if (h.ErrorType is { } type && type != "app_error" && h.Status != "success") return (h.Status, type);
            return null;
        }
        var errorType = Last?.ErrorType ?? (Last is null ? null : FinishError(Last));
        return errorType is not null && errorType != "app_error" ? (ErrorClassifier.StatusFor(errorType), errorType) : null;
    }

    /// <summary>The error type a call's finish reason gives the answer; an accepted cap gives none.</summary>
    internal string? FinishError(RecordedCall c) =>
        c.FinishReason is { } reason && InteractionState.FinishErrors.TryGetValue(reason, out var type) && !(type == "length" && ReferenceEquals(c, Accepted))
            ? type
            : null;

    /// <summary>Starts the next segment: calls and outcomes are forgotten, response keys kept without their records.</summary>
    internal void ResetSegment()
    {
        Calls.Clear();
        Overflow.Clear();
        PendingOverflow.Clear();
        Reports = 0;
        Compactions = 0;
        Last = null;
        LastOk = null;
        Accepted = null;
        CapReported = false;
        foreach (var key in seenOrder) seen[key] = null;
    }

    internal static void WriteUsage(JsonObject properties, IReadOnlyList<RecordedCall> all, bool includeTokens = true)
    {
        properties["llm_call_count"] = all.Aggregate(0L, (total, call) => Totals.Add(total, call.CallCount));
        if (includeTokens)
        {
            var input = all.Aggregate(0L, (total, call) => Totals.Add(total, call.InputTokens));
            var output = all.Aggregate(0L, (total, call) => Totals.Add(total, call.OutputTokens));
            properties["total_input_tokens"] = input;
            properties["total_output_tokens"] = output;
            if (all.Any(call => call.ReasoningTokens is not null))
                properties["total_reasoning_tokens"] = all.Aggregate(0L, (total, call) => Totals.Add(total, call.ReasoningTokens ?? 0));
            properties["total_tokens"] = Totals.Add(input, output);
            properties["total_cached_input_tokens"] = all.Aggregate(0L, (total, call) => Totals.Add(total, call.CachedInputTokens));
            properties["total_cache_write_tokens"] = all.Aggregate(0L, (total, call) => Totals.Add(total, call.CacheWriteTokens));
        }
        if (Totals.Priced(all) is { } cost)
        {
            properties["total_cost_usd"] = (double)cost.CostUsd;
            properties["total_cost_source"] = cost.Source.Wire();
        }
        if (Totals.Credited(all) is { } credits) properties["total_credits"] = (double)credits;
        var breakdown = UsageBreakdown(all);
        if (breakdown.Count > 0) properties["usage_breakdown"] = breakdown;
    }

    private static JsonArray UsageBreakdown(IReadOnlyList<RecordedCall> all)
    {
        var groups = new Dictionary<string, List<RecordedCall>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var c in all)
        {
            var key = BreakdownKey(c);
            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = [];
                order.Add(key);
            }
            list.Add(c);
        }
        var breakdown = new JsonArray();
        foreach (var key in order)
        {
            var calls = groups[key];
            var first = calls[0];
            var entry = new JsonObject();
            if (!string.IsNullOrEmpty(first.AgentName)) entry["agent_name"] = first.AgentName;
            if (!string.IsNullOrEmpty(first.CallPurpose)) entry["call_purpose"] = first.CallPurpose;
            entry["provider"] = first.Provider;
            entry["model"] = first.Model;
            if (!string.IsNullOrEmpty(first.RequestedModel)) entry["requested_model"] = first.RequestedModel;
            long callCount = 0, input = 0, output = 0, cached = 0, write = 0, write1h = 0, serverTools = 0, errors = 0;
            long? reasoning = null;
            foreach (var c in calls)
            {
                callCount = Totals.Add(callCount, c.CallCount);
                input = Totals.Add(input, c.InputTokens);
                output = Totals.Add(output, c.OutputTokens);
                if (c.ReasoningTokens is { } r) reasoning = Totals.Add(reasoning ?? 0, r);
                cached = Totals.Add(cached, c.CachedInputTokens);
                write = Totals.Add(write, c.CacheWriteTokens);
                write1h = Totals.Add(write1h, c.CacheWrite1hTokens);
                serverTools = Totals.Add(serverTools, c.ServerToolCallCount);
                errors = Totals.Add(errors, c.ErrorCount);
            }
            entry["call_count"] = callCount;
            entry["input_tokens"] = input;
            entry["output_tokens"] = output;
            if (reasoning is { } rt) entry["reasoning_tokens"] = rt;
            entry["total_tokens"] = Totals.Add(input, output);
            entry["cached_input_tokens"] = cached;
            entry["cache_write_tokens"] = write;
            if (write1h > 0) entry["cache_write_1h_tokens"] = write1h;
            if (first.ServiceTier is { Length: > 0 } tier) entry["service_tier"] = tier;
            if (serverTools > 0)
            {
                entry["server_tool_call_count"] = serverTools;
                var fees = calls.Where(c => c.ServerToolCallCount > 0).ToList();
                if (fees.TrueForAll(c => c.ServerToolCostUsd is not null) && Totals.Sum(fees.Select(c => c.ServerToolCostUsd)) is { } fee)
                {
                    entry["server_tool_cost_usd"] = (double)fee;
                }
            }
            entry["error_count"] = errors;
            if (Totals.Priced(calls) is { } cost)
            {
                entry["cost_usd"] = (double)cost.CostUsd;
                entry["cost_source"] = cost.Source.Wire();
            }
            if (Totals.Credited(calls) is { } credits) entry["credits"] = (double)credits;
            breakdown.Add(entry);
        }
        return breakdown;
    }

    private void AdmitSeen(string key, RecordedCall call, int max)
    {
        // Keys from completed segments yield to the current segment's; they are the oldest, so at the front.
        while (seen.Count >= max && seenOrder.First is { } oldest && seen[oldest.Value] is null)
        {
            seen.Remove(oldest.Value);
            seenOrder.RemoveFirst();
        }
        if (seen.Count < max || seen.ContainsKey(key))
        {
            if (!seen.ContainsKey(key)) seenOrder.AddLast(key);
            seen[key] = call;
        }
    }

    private void NoteOutcome(RecordedCall call, int? at = null)
    {
        var seq = at ?? (Reports - 1);
        var latest = seq == Reports - 1;
        if (latest) Last = call;
        if (call.ErrorType is null)
        {
            if (LastOk is not { } ok || seq >= ok.Seq) LastOk = (call, seq);
            return;
        }
        if (LastOk is { } current && ReferenceEquals(current.Call, call))
        {
            LastOk = null;
            for (var n = Calls.Count - 1; n >= 0; n--)
            {
                if (!ReferenceEquals(Calls[n], call) && Calls[n].ErrorType is null)
                {
                    LastOk = (Calls[n], n);
                    break;
                }
            }
        }
        // A failure learned after a success must remain unresolved.
        if (latest && LastOk is { } lastOk) LastOk = (lastOk.Call, Math.Min(lastOk.Seq, Reports - 2));
    }

    /// <summary>Response and request model names of one call: equal, or one extends the other (Node <c>sameModel</c>).</summary>
    internal static bool SameModel(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return true;
        var x = ProviderNormalization.CanonicalModel(a).ToLowerInvariant();
        var y = ProviderNormalization.CanonicalModel(b).ToLowerInvariant();
        if (x.Contains("claude", StringComparison.Ordinal) || y.Contains("claude", StringComparison.Ordinal)) return x == y;
        return ProviderNormalization.IsVersionOf(x, y) || ProviderNormalization.IsVersionOf(y, x);
    }

    /// <summary>Folds a second report of one call into the first (Node <c>mergeTwin</c>): the adapter's numbers win when it knew the usage.</summary>
    internal static void MergeInto(RecordedCall kept, RecordedCall later)
    {
        var preferRegistered = RudderStackAI.Options.PreferRegisteredPrices;
        var reportedCost = later.ReportedCost ?? kept.ReportedCost;
        if (!preferRegistered)
        {
            var explicitUsd = later.CostExplicit ? later.CostUsd : kept.CostExplicit ? kept.CostUsd : null;
            reportedCost = explicitUsd is { } usd ? (usd, CostSource.Reported) : null;
        }
        var earlierCredits = kept.CreditsExplicit ? kept.Credits : null;
        var laterCredits = later.CreditsExplicit ? later.Credits : null;
        kept.Matched = true;
        kept.SpanId ??= later.SpanId;
        kept.Content = later.FromSpan ? kept.Content ?? later.Content : later.Content ?? kept.Content;
        kept.CallCount = Math.Max(kept.CallCount, later.CallCount);
        var adapterIsLater = !later.FromSpan;
        var useLaterUsage = (adapterIsLater && later.UsageKnown && later.ErrorType is null) || (!kept.UsageKnown && later.UsageKnown);
        if (useLaterUsage)
        {
            kept.RawModel = later.UsageModel ?? (preferRegistered ? kept.UsageModel : null);
            kept.ServiceTier = later.ServiceTier;
            kept.InputTokens = later.InputTokens;
            kept.OutputTokens = later.OutputTokens;
            kept.ReasoningTokens = later.ReasoningTokens;
            kept.CachedInputTokens = later.CachedInputTokens;
            kept.CacheWriteTokens = later.CacheWriteTokens;
            kept.CacheWrite1hTokens = later.CacheWrite1hTokens;
            kept.ServerToolCallCount = later.ServerToolCallCount;
            kept.ServerToolCalls = later.ServerToolCalls;
            kept.ServerToolCostUsd = later.ServerToolCostUsd;
            kept.CostUsd = later.CostUsd;
            kept.CostExplicit = later.CostExplicit;
            kept.CostSource = later.CostSource;
            kept.UsageKnown = true;
        }
        else if (preferRegistered && kept.UsageModel is null)
        {
            kept.RawModel = later.UsageModel;
        }
        if (kept.CostUsd is null && kept.ErrorType is null && !kept.UsageKnown)
        {
            kept.CostUsd = later.CostUsd;
            kept.CostSource = later.CostSource;
        }
        // The latest provider classification wins; a known finish failure stays more specific.
        if (later.ErrorType is not null || !later.FromSpan)
        {
            kept.ErrorType = later.ErrorType;
            kept.ErrorCount = later.ErrorCount;
        }
        if (kept.FinishReason is null || !InteractionState.FinishErrors.ContainsKey(kept.FinishReason))
        {
            kept.FinishReason = InteractionState.NonEmpty(later.FinishReason) ?? kept.FinishReason;
        }
        else if (later.FinishReason is { } f && InteractionState.FinishErrors.TryGetValue(f, out var t) && t == "length")
        {
            kept.FinishReason = later.FinishReason;
        }
        kept.ReportedCost = (kept.ErrorType is null ? (useLaterUsage ? later : kept).ReportedCost : null) ?? reportedCost;
        if (kept.ErrorType is not null || (kept.ReportedCost is not null && (preferRegistered || !kept.CostExplicit)))
        {
            kept.ApplyReportedCost(preferRegistered);
        }
        kept.Credits = useLaterUsage || kept.ErrorType is not null ? laterCredits ?? earlierCredits : earlierCredits ?? laterCredits;
        kept.CreditsExplicit = kept.Credits is not null;
        kept.Model ??= later.Model;
        kept.RequestedModel ??= later.RequestedModel;
        kept.AgentName ??= later.AgentName;
        kept.ResponseId ??= later.ResponseId;
        kept.CallPurpose ??= later.CallPurpose;
        kept.FallbackUsed ??= later.FallbackUsed;
        kept.Byok ??= later.Byok;
        kept.LatencyMs ??= later.LatencyMs;
        kept.TimeToFirstTokenMs ??= later.TimeToFirstTokenMs;
        if (kept.AnswerFirstTokenAt is null || later.AnswerFirstTokenAt < kept.AnswerFirstTokenAt) kept.AnswerFirstTokenAt = later.AnswerFirstTokenAt;
    }

    /// <summary>Adds <paramref name="call"/> to a folded group (Node <c>foldCall</c>): totals summed; cost and fees known only when every call's is.</summary>
    internal static void FoldInto(RecordedCall into, RecordedCall call)
    {
        var o = into.Overflow ??= new FoldFlags();
        if (call.ErrorType is null) o.Ok = true;
        if (call.ErrorType is null && call.CostUsd is null) o.UnpricedOk = true;
        if (call.ErrorType is null && call.Credits is null) o.UncreditedOk = true;
        if (call.ServerToolCallCount > 0 && call.ServerToolCostUsd is null) o.UnpricedServerTools = true;
        into.CallCount = (int)Math.Min(int.MaxValue, (long)into.CallCount + call.CallCount);
        into.ErrorCount = (int)Math.Min(int.MaxValue, (long)into.ErrorCount + call.ErrorCount);
        into.InputTokens = Totals.Add(into.InputTokens, call.InputTokens);
        into.OutputTokens = Totals.Add(into.OutputTokens, call.OutputTokens);
        if (call.ReasoningTokens is { } r) into.ReasoningTokens = Totals.Add(into.ReasoningTokens ?? 0, r);
        into.CachedInputTokens = Totals.Add(into.CachedInputTokens, call.CachedInputTokens);
        into.CacheWriteTokens = Totals.Add(into.CacheWriteTokens, call.CacheWriteTokens);
        into.CacheWrite1hTokens = Totals.Add(into.CacheWrite1hTokens, call.CacheWrite1hTokens);
        into.ServerToolCallCount = Totals.Add(into.ServerToolCallCount, call.ServerToolCallCount);
        into.ServerToolCostUsd = o.UnpricedServerTools ? null : Totals.Sum([into.ServerToolCostUsd ?? 0, call.ServerToolCostUsd ?? 0]);
        into.CostUsd = o.UnpricedOk || (into.CostUsd is null && call.CostUsd is null) ? null : Totals.Sum([into.CostUsd ?? 0, call.CostUsd ?? 0]);
        into.CostSource = into.CostUsd is null ? null : CostSources.LeastCertain(into.CostSource, call.CostUsd is null ? null : call.CostSource);
        into.Credits = o.UncreditedOk || (into.Credits is null && call.Credits is null) ? null : Totals.Sum([into.Credits ?? 0, call.Credits ?? 0]);
        // Read as one call by the totals: successful when any was.
        into.ErrorType = o.Ok ? null : into.ErrorType ?? call.ErrorType;
        into.LatencyMs = null;
        into.TimeToFirstTokenMs = null;
        into.Order = call.Order;
    }
}

/// <summary>A status hint (Node <c>#outcome</c>): what <c>End</c> reports unless a call is recorded after it.</summary>
internal readonly record struct OutcomeHint(string Status, string? ErrorType, string? PauseReason, int Calls);

/// <summary>Sums that never overflow: token counts saturate, costs are unknown when they would overflow.</summary>
internal static class Totals
{
    internal static long Add(long a, long b) => b > 0 && a > long.MaxValue - b ? long.MaxValue : a + b;

    internal static decimal? Sum(IEnumerable<decimal?> values)
    {
        try
        {
            decimal total = 0;
            foreach (var v in values) total += v ?? 0;
            return CostCalculator.Round8(total);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sum of the known costs, or null when no call was priced or a successful one was not (a partial total would
    /// understate spend). Failed calls add only a reported cost or the registered price that replaced it (Node <c>pricedTotal</c>).
    /// </summary>
    internal static (decimal CostUsd, CostSource Source)? Priced(IReadOnlyCollection<RecordedCall> calls)
    {
        CostSource? source = null;
        decimal total = 0;
        try
        {
            foreach (var call in calls)
            {
                if (call.CostUsd is { } cost)
                {
                    total += cost;
                    source = CostSources.LeastCertain(source, call.CostSource ?? CostSource.Registered);
                }
                else if (call.ErrorType is null)
                {
                    return null;
                }
            }
            return source is { } known ? (CostCalculator.Round8(total), known) : null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>Sum of the calls' credits, under the same rule as <see cref="Priced"/>.</summary>
    internal static decimal? Credited(IReadOnlyCollection<RecordedCall> calls)
    {
        if (!calls.Any(c => c.Credits is not null) || calls.Any(c => c.ErrorType is null && c.Credits is null)) return null;
        return Sum(calls.Select(c => c.Credits));
    }
}
