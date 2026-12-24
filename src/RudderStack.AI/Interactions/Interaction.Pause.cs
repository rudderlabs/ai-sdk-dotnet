using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

public sealed partial class Interaction
{
    private const int MaxContextBytes = 32_768;

    [ThreadStatic]
    private static SdkEnd? sdkBeforeEnd;

    private sealed class SdkEnd(Interaction owner) : IDisposable
    {
        private TaskCompletionSource? deferred;

        internal Interaction Owner { get; } = owner;

        internal void TrackDeferred()
        {
            if (deferred is not null) return;
            deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FlushCoordinator.TrackPending(deferred.Task);
        }

        public void Dispose() => deferred?.TrySetResult();
    }

    private readonly List<Action> beforeEnd = [];
    private readonly Dictionary<string, string?> spanParents = new(StringComparer.Ordinal);
    private bool pausing;
    private string? pauseToken;
    private int pricingInFlight;
    private string? formToken;
    private JsonObject? contextForm;
    private bool sessionHidden;
    private string? spanResponseText;
    private RecordedCall? spanResponseSource;

    /// <summary>
    /// Pauses the run while it waits for something outside it (an approval, a person's answer): sends
    /// <c>ai_response_received</c> with <c>response_status: paused</c> and this segment's totals, then starts the next
    /// segment's totals from zero, so summing the segments counts each call once. Returns the snapshot to
    /// <see cref="Resume"/> from, or to pass as <see cref="InteractionOptions.Resume"/> in another process; null once ended
    /// or while another pause is in progress. Pausing again before a resume sends nothing and returns the snapshot again.
    /// A paused run is never ended by the TTL or shutdown, and <see cref="RudderStackAI.RunInteractionAsync{T}"/> leaves it paused when its body returns.
    /// </summary>
    /// <remarks>
    /// Pause is refused (null, and an <see cref="AIOptions.OnError"/> report of kind <see cref="ErrorKind.PauseRefused"/>
    /// with reason <c>in_callback</c>) from any SDK callback of this interaction on the same flow: a credits hook, the
    /// client's <c>Track</c>, a redaction hook, a content serializer, or a declared tool event's <c>When</c> or
    /// <c>Properties</c>. Your application code, the error hook and another interaction's callbacks may pause. The marker is
    /// an <see cref="AsyncLocal{T}"/>, so a child task started inside such a callback inherits it and is refused too.
    /// From another thread, a pause waits up to 5 seconds for pricing in flight; past that it returns null with reason
    /// <c>pricing_in_flight</c> and the late credits land in the still open segment. On a thread with a
    /// <see cref="SynchronizationContext"/> a pause that would wait is refused at once. Never throws.
    /// </remarks>
    /// <param name="options">The reason, response text and extra properties of the paused response.</param>
    /// <returns>The snapshot; null when nothing was paused.</returns>
    public PausedInteraction? Pause(PauseOptions? options = null)
    {
        try
        {
            if (CallbackGuard.InCallback(this))
            {
                ErrorReporter.Report(ErrorKind.PauseRefused, "pause", null, "in_callback");
                return null;
            }
            return PauseCore(options?.Reason, options?.ResponseText, options?.ExtraProperties);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "pause", ex);
            return null;
        }
    }

    // Runs once before the answer is finalized (a pause or the final end); adapters flush buffered reports here.
    // Returns a remover: a hook whose work finished early takes itself out (Node beforeEnd).
    internal Action OnBeforeEnd(Action fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        lock (gate) beforeEnd.Add(fn);
        return () =>
        {
            lock (gate) beforeEnd.Remove(fn);
        };
    }

    // Keeps the ancestry of spans that are not model calls, so a nested span call is recognised later (Node recordSpanAncestry).
    internal void RecordSpanAncestry(string traceId, string spanId, string? parentSpanId)
    {
        lock (gate)
        {
            if (!ended) spanParents[$"{traceId}:{spanId}"] = parentSpanId;
        }
    }

    internal void TrackDeferredOwnEnd()
    {
        if (sdkBeforeEnd is { } sdkEnd && ReferenceEquals(sdkEnd.Owner, this)) sdkEnd.TrackDeferred();
    }

    private void RunBeforeEnd(string where, SdkEnd? sdkEnd = null)
    {
        List<Action> hooks;
        lock (gate)
        {
            hooks = [.. beforeEnd];
            beforeEnd.Clear();
        }
        var previous = sdkBeforeEnd;
        if (sdkEnd is not null) sdkBeforeEnd = sdkEnd;
        try
        {
            foreach (var hook in hooks)
            {
                try
                {
                    hook();
                }
                catch (Exception ex)
                {
                    ErrorReporter.Report(ErrorKind.Internal, where, ex);
                }
            }
        }
        finally
        {
            sdkBeforeEnd = previous;
        }
    }

    // Under the lock. False when pricing in flight on another thread did not settle in time (or may not be waited for).
    private bool WaitForPricing()
    {
        if (pricingInFlight == 0) return true;
        if (SynchronizationContext.Current is not null) return false;
        var waited = Stopwatch.StartNew();
        var bound = InteractionRegistry.PricingWait;
        while (pricingInFlight > 0 && !ended)
        {
            var left = bound - waited.Elapsed;
            if (left <= TimeSpan.Zero) return false;
            Monitor.Wait(gate, left);
        }
        return true;
    }

    private PausedInteraction? PauseCore(string? reason, string? responseText, IReadOnlyDictionary<string, object?>? extra)
    {
        var repeat = false;
        bool refused;
        bool saved;
        lock (gate)
        {
            if (ended || Untracked || pausing) return null;
            // Node #pause runs under #savedScope(): a continuation's app callbacks see the run's own saved context.
            saved = Resumed || pauseCount > 0;
            refused = !WaitForPricing();
            if (!refused && (ended || pausing)) return null;
            if (!refused)
            {
                pausing = true;
                repeat = pausedAt is not null;
                if (!repeat)
                {
                    pauseCount++;
                    endAfterStreams = false;
                    pauseToken = Guid.NewGuid().ToString();
                    InteractionRegistry.Pause(this, pauseToken);
                }
            }
        }
        if (refused)
        {
            ErrorReporter.Report(ErrorKind.PauseRefused, "pause", null, "pricing_in_flight");
            return null;
        }
        var outer = Ambient.Context.Value;
        if (saved) Ambient.Context.Value = scope;
        try
        {
            if (repeat)
            {
                // A tool settled since the pause has its result only here: its rules freeze into the snapshot.
                FreezeToolRules(settledOnly: true);
                return Snapshot();
            }
            CutSegment(reason, responseText, extra);
            return Snapshot();
        }
        finally
        {
            if (saved) Ambient.Context.Value = outer;
            lock (gate)
            {
                pausing = false;
                Monitor.PulseAll(gate);
            }
        }
    }

    // Node #pause: finalize the segment, send the paused response, start the next segment, freeze what restore cannot recompute.
    private void CutSegment(string? reason, string? responseText, IReadOnlyDictionary<string, object?>? extra)
    {
        if (disconnected is { } check)
        {
            var gone = false;
            try
            {
                gone = check();
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.UserCallback, "disconnected", ex);
            }
            if (gone) lock (gate) clientDisconnected = true;
        }
        RunBeforeEnd("pause");
        // The answer is chosen before any pause-time delivery: a span a callback records later does not replace it.
        string? frozenText;
        RecordedCall? frozenSource;
        lock (gate)
        {
            FilterSpanCalls();
            (frozenText, frozenSource) = (responseText ?? spanResponseText, responseText is null ? spanResponseSource : null);
            // Calls whose outcome never arrived are sent now, as unknown: the next segment starts empty.
            foreach (var tool in tools.Tools.ToList())
            {
                if (!tools.Carried(tool)) ToolEvent(tool, final: true);
            }
            FilterSpanCalls();
        }
        Drain();
        // Redaction and delivery can record calls, tools and agent changes: settle them before the segment's totals are computed.
        var selected = frozenText;
        string? captured;
        string? masked;
        do
        {
            captured = selected;
            masked = null;
            if (captured is not null && Capture.AnswerText)
            {
                using (CallbackGuard.Enter(this)) masked = EventBuilder.Mask(captured);
            }
            Settle();
            lock (gate)
            {
                // Only filtering the frozen answer's own call permits pause-time replacement.
                if (frozenSource is { AnswerFiltered: true })
                {
                    (frozenText, frozenSource) = (spanResponseText, spanResponseSource);
                }
                selected = frozenText;
            }
        }
        while (selected != captured);
        lock (gate)
        {
            // An End that finalized the run meanwhile stands: no paused response after the final one.
            if (ended) return;
            var sdk = BuildResponse("paused", null, reason, null, null, final: false);
            EnqueueResponse(sdk, masked, extra, masked: true);
            // Finalization belongs to segment latency, not to the wait before resume.
            pausedAt = RudderStackAI.Clock.GetUtcNow();
            calls.ResetSegment();
            tools.ResetSegment(RudderStackAI.Options.Limits.MaxCallsPerInteraction);
            DropText();
            hint = null;
            primary = null;
            primaryPersistent = false;
            clientDisconnected = false;
            firstToken = null;
            spanResponseText = null;
            spanResponseSource = null;
            tools.RestartOrder(calls.AllCalls);
        }
        // Delivery can record calls and tools: they belong to the next segment, ordered as a JSON restore orders them.
        Drain();
        lock (gate) tools.RestartOrder(calls.AllCalls);
        FreezeToolRules(settledOnly: false);
        lock (gate)
        {
            tools.RestartOrder(calls.AllCalls);
            calls.OrderSeen();
        }
    }

    // Re-runs tool events, span filtering and call events until delivery stops adding writes.
    private void Settle()
    {
        var seen = -1L;
        while (true)
        {
            lock (gate)
            {
                if (seen == tools.Writes) break;
                seen = tools.Writes;
                foreach (var tool in tools.Tools.ToList())
                {
                    if (!tools.Carried(tool)) ToolEvent(tool, final: true);
                }
                FilterSpanCalls();
                EmitReadyCalls(all: true);
            }
            Drain();
        }
    }

    // Freezes deferred rules while the raw values are still there; a tool the pause waits on keeps them for its result.
    private void FreezeToolRules(bool settledOnly)
    {
        List<RecordedTool> todo;
        lock (gate)
        {
            todo = [.. tools.Tools.Where(t => !t.Fired && !t.Capped && t.Frozen is null && t.Name is not null && !tools.Awaited(t) && (!settledOnly || t.Settled) && ToolEventRules.RuleOf(t) is not null)];
        }
        foreach (var tool in todo)
        {
            if (ToolEventRules.RuleOf(tool) is not { } rule) continue;
            object? args;
            object? result;
            long? size;
            lock (gate)
            {
                args = tool.Args;
                result = tool.Result;
                size = tool.ResultSize;
            }
            RuleOutcome outcome;
            using (CallbackGuard.Enter(this)) outcome = ComputeRuleOutcome(rule, args, result, size);
            lock (gate)
            {
                tool.Frozen = outcome;
                tool.Args = tool.Result = null;
            }
        }
    }

    // The rules of a declared tool event, evaluated once (user code: never under the lock).
    private RuleOutcome ComputeRuleOutcome(ToolEventRule rule, object? args, object? result, long? size, CaptureReport? report = null)
    {
        try
        {
            if (rule.When is { } when && !when(args, result)) return new RuleOutcome { Suppressed = true };
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.UserCallback, "eventRules.when", ex);
            return new RuleOutcome { Suppressed = true };
        }
        JsonObject custom = [];
        if (rule.Properties is { } properties)
        {
            try
            {
                custom = EventBuilder.Custom(properties(args, result), Capture, InteractionState.ToolEventReserved, null, report ?? new CaptureReport());
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.UserCallback, "eventRules.properties", ex);
            }
        }
        return new RuleOutcome { Properties = custom, ResultSizeBytes = size };
    }

    // Under the lock. Idempotent: drops the calls a surrounding span makes redundant (Node #filterSpanCalls).
    private void FilterSpanCalls()
    {
        var skipped = FindSkippedSpanCalls(calls.Calls);
        if (skipped.Count == 0) return;
        var before = calls.Calls.ToList();
        int RemovedBefore(int n) => before.Take(n).Count(skipped.Contains);
        if (primary is { } p) primary = (p.Model, p.Provider, p.Calls - RemovedBefore(p.Calls));
        if (hint is { } h) hint = h with { Calls = h.Calls - RemovedBefore(h.Calls) };
        var removed = skipped.Aggregate(0L, (a, c) => a + c.CallCount);
        calls.CallSequence -= removed;
        calls.Reports -= skipped.Count;
        calls.Calls.Clear();
        calls.Calls.AddRange(before.Where(c => !skipped.Contains(c)));
        // Filtered reports must not end an approval wait: surviving calls (folded ones too) keep their place in the order.
        tools.Agents.Calls.Clear();
        tools.Agents.Last = "";
        var latestOrder = 0;
        foreach (var call in calls.AllCalls)
        {
            var agent = InteractionState.NonEmpty(call.AgentName) ?? "";
            tools.Agents.Calls[agent] = Math.Max(tools.Agents.Calls.GetValueOrDefault(agent), call.Order);
            if (call.Order > latestOrder)
            {
                latestOrder = call.Order;
                tools.Agents.Last = agent;
            }
        }
        foreach (var call in calls.Calls)
        {
            if (call.ReportSequence > 0) call.ReportSequence -= RemovedBefore(call.ReportSequence);
        }
        var index = before.Count > 0 && before[0].CallIndex > 0 ? before[0].CallIndex : 1;
        foreach (var call in calls.Calls)
        {
            // Published indices stay; unpublished calls close the gaps the skipped ones left.
            if (!call.CallEventEmitted) call.CallIndex = index;
            index = (call.CallIndex > 0 ? call.CallIndex : index) + call.CallCount;
        }
        if (calls.Last is { } last && skipped.Contains(last)) calls.Last = calls.Calls.Count > 0 ? calls.Calls[^1] : null;
        if (calls.LastOk is { } ok)
        {
            if (skipped.Contains(ok.Call))
            {
                calls.LastOk = null;
                for (var n = 0; n < calls.Calls.Count; n++)
                {
                    if (calls.Calls[n].ErrorType is null) calls.LastOk = (calls.Calls[n], n);
                }
            }
            else
            {
                calls.LastOk = (ok.Call, ok.Seq - RemovedBefore(ok.Seq + 1));
            }
        }
        foreach (var call in calls.PendingOverflow.Values)
        {
            if (!call.CallEventEmitted && call.CallIndex > 0) call.CallIndex -= removed;
        }
        // Immediate span recording may have selected a redundant parent's answer.
        if (spanResponseSource is { } source && skipped.Contains(source))
        {
            var keptSpan = calls.Calls.LastOrDefault(c => c.Span is not null && c.ErrorType is null);
            spanResponseText = Capture.AnswerText ? keptSpan?.AnswerText : null;
            spanResponseSource = keptSpan;
        }
        foreach (var call in before.Where(skipped.Contains))
        {
            call.AnswerFiltered = true;
            call.AnswerText = null;
            call.Content = null;
            call.CallEventPending = false;
        }
    }

    // Under the lock: resolves non-model bridges before pending calls are counted or written.
    private HashSet<RecordedCall> FindSkippedSpanCalls(List<RecordedCall> records)
    {
        if (!records.Exists(call => call.Span is not null)) return [];
        CompleteSpanAncestry(records);
        return SpanCallRules.Skipped(records, RudderStackAI.Clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    private void CompleteSpanAncestry(List<RecordedCall> records)
    {
        if (!records.Exists(call => call.Span is not null)) return;
        var parents = new Dictionary<string, string?>(spanParents, StringComparer.Ordinal);
        foreach (var call in records)
        {
            if (call.Span is { } s) parents[$"{s.TraceId}:{s.SpanId}"] = s.ParentSpanId;
        }
        foreach (var call in records)
        {
            if (call.Span is not { } s) continue;
            var ancestors = new List<string>(s.Ancestors);
            var visited = new HashSet<string>(StringComparer.Ordinal) { s.SpanId };
            var parent = InteractionState.NonEmpty(s.ParentSpanId);
            while (parent is not null && !visited.Contains(parent))
            {
                if (!ancestors.Contains(parent)) ancestors.Add(parent);
                visited.Add(parent);
                // A missing entry is an evicted or unknown edge, not a root.
                if (!parents.TryGetValue($"{s.TraceId}:{parent}", out var next)) break;
                parent = InteractionState.NonEmpty(next);
            }
            s.Ancestors = ancestors;
            s.AncestorsComplete = s.AncestorsComplete || parent is null;
        }
    }

    // ---- snapshot ----

    private PausedInteraction Snapshot()
    {
        var s = new JsonObject();
        var emitCalls = RudderStackAI.Options.EmitLlmCalls;
        lock (gate)
        {
            CompleteSpanAncestry(calls.Calls);
            s["interaction_id"] = Id;
            s["conversation_id"] = ConversationId;
            s["trigger"] = Trigger;
            s["pause_count"] = pauseCount;
            s["total_paused_ms"] = (long)Math.Round(pausedTotal.TotalMilliseconds, MidpointRounding.AwayFromZero);
            s["paused_at"] = (pausedAt ?? RudderStackAI.Clock.GetUtcNow()).ToUnixTimeMilliseconds();
            s["report_count"] = calls.Reports;
            s["successful_call_sequence"] = calls.LastOk is { } lastOkSeq ? lastOkSeq.Seq + 1 : 0;
            s["pending_compactions"] = calls.Compactions;
            if (pauseToken is not null) s["pause_token"] = pauseToken;
            if (sdkTraceId is not null) s["sdk_trace_id"] = sdkTraceId;
            // Only call_index needs it, which is sent with EmitLlmCalls.
            if (calls.CallSequence > 0 && emitCalls) s["call_sequence"] = calls.CallSequence;
            var pairs = calls.SeenPairs();
            if (pairs.Count > 0) s["seen_response_ids"] = new JsonArray([.. pairs.Select(p => (JsonNode)new JsonArray(p.Provider, p.Id))]);
            if (primary is { } pr)
            {
                var o = new JsonObject { ["model"] = pr.Model };
                if (pr.Provider is not null) o["provider"] = pr.Provider;
                o["calls"] = pr.Calls;
                if (primaryPersistent) o["persistent"] = true;
                s["primary"] = o;
            }
            if (hint is { } h)
            {
                var o = new JsonObject { ["status"] = h.Status };
                if (h.ErrorType is not null) o["errorType"] = h.ErrorType;
                if (h.PauseReason is not null) o["pauseReason"] = h.PauseReason;
                o["calls"] = h.Calls;
                s["outcome_hint"] = o;
            }
            WriteCalls(s, emitCalls);
            WriteTools(s);
            var counted = tools.CountedIds.ToList();
            if (counted.Count > 0) s["counted_tool_ids"] = new JsonArray([.. counted.Select(id => (JsonNode)id)]);
            void Put(string key, string? value)
            {
                if (!string.IsNullOrEmpty(value)) s[key] = value;
            }
            Put("user_id", UserId);
            Put("anonymous_id", AnonymousId);
            Put("feature", info.Feature);
            Put("surface", info.Surface);
            Put("account_id", info.AccountId);
            Put("on_behalf_of", info.OnBehalfOf);
            Put("trigger_source", info.TriggerSource);
            Put("task_name", info.TaskName);
            Put("trigger_event_id", info.TriggerEventId);
            Put("parent_interaction_id", info.ParentInteractionId);
            Put("intent", intent);
            Put("outcome", outcome);
            Put("confidence", confidence);
            Put("integration", integration);
            Put("trace_id", traceId);
            Put("agent_version", info.AgentVersion);
            Put("variant", info.Variant);
        }
        if (ContextForm() is { } context) s["context"] = context;
        // Hidden when the context's JSON form leaves the session out (Node sessionHidden): a restore must not re-inject it.
        if (sessionId is { } session && !sessionHidden) s["session_id"] = session;
        return new PausedInteraction((JsonObject)Json.Copy(s)!);
    }

    // Snapshot counts are spec-valid safe integers (Node keeps doubles): clamp rather than wrap.
    private static int Clamp(double value) => value >= int.MaxValue ? int.MaxValue : (int)value;

    // The message context as events send it, taken once per pause: a repeated pause reuses it and runs no app code.
    private JsonObject? ContextForm()
    {
        string? token;
        lock (gate)
        {
            token = pauseToken;
            if (formToken == token) return contextForm;
        }
        JsonObject? form = null;
        // The session was injected when the app context has no sessionId of its own.
        var view = appContext;
        var appSession = sessionId is not null && MessageContext.SetsSession(view);
        var injected = sessionId is not null && !appSession;
        try
        {
            // App values run here (a getter, a converter): they cannot pause this run.
            using (CallbackGuard.Enter(this))
            {
                if (MessageContext.Build(view, sessionId) is { } built && JsonTree.TrySnapshot(built, out var plain) && SnapshotContext.FromPlain(plain) is JsonObject node)
                {
                    node.Remove("library");
                    form = node;
                }
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "pause.context", ex);
        }
        bool hidden;
        if (injected)
        {
            hidden = form is null || !form.ContainsKey(MessageContext.SessionIdKey);
            // Only the injected value goes; a sessionId the context sets itself is the app's key.
            if (form is not null && form.ContainsKey(MessageContext.SessionIdKey)) form.Remove(MessageContext.SessionIdKey);
        }
        else
        {
            hidden = view is not null && (form is null || (appSession && !form.ContainsKey(MessageContext.SessionIdKey)));
        }
        // No event carries a context this large, so no snapshot does.
        if (form is not null && (form.Count == 0 || Encoding.UTF8.GetByteCount(form.ToJsonString(Json.Options)) >= MaxContextBytes)) form = null;
        lock (gate)
        {
            formToken = token;
            contextForm = form;
            sessionHidden = hidden;
        }
        return form;
    }

    // Under the lock.
    private void WriteCalls(JsonObject s, bool emitCalls)
    {
        var all = calls.AllCalls.ToList();
        var last = calls.Last;
        var lastOk = calls.LastOk?.Call;
        var records = new JsonArray();
        foreach (var c in all)
        {
            var record = CallRecord(c, emitCalls);
            if (c.Overflow?.UnpricedOk == true) record["unpriced"] = true;
            if (c.Overflow?.UnpricedServerTools == true) record["fees_unknown"] = true;
            if (ReferenceEquals(c, last)) record["last"] = true;
            if (ReferenceEquals(c, lastOk)) record["last_ok"] = true;
            records.Add(record);
        }
        // A history-only call that is both the last and the last successful one is written once.
        var extra = new List<RecordedCall>();
        foreach (var c in new[] { last, lastOk })
        {
            if (c is not null && !all.Contains(c) && !extra.Contains(c)) extra.Add(c);
        }
        foreach (var c in extra)
        {
            var record = CallRecord(c, emitCalls);
            record["history_only"] = true;
            if (ReferenceEquals(c, last)) record["last"] = true;
            if (ReferenceEquals(c, lastOk)) record["last_ok"] = true;
            records.Add(record);
        }
        // A folded group's unsent call event: it restores as that event and adds no totals.
        foreach (var c in calls.PendingOverflow.Values)
        {
            var record = CallRecord(c, emitCalls);
            record["history_only"] = true;
            if (c.Overflow?.UnpricedOk == true) record["unpriced"] = true;
            if (c.Overflow?.UnpricedServerTools == true) record["fees_unknown"] = true;
            records.Add(record);
        }
        if (records.Count > 0) s["pending_calls"] = records;
    }

    private JsonObject CallRecord(RecordedCall c, bool emitCalls)
    {
        var r = new JsonObject();
        void Str(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value)) r[key] = value;
        }
        r["call_event_pending"] = c.CallEventPending;
        r["call_event_emitted"] = c.CallEventEmitted;
        Str("provider", c.Provider);
        Str("model", c.Model);
        Str("raw_model", c.RawModel);
        Str("requested_model", c.RequestedModel);
        Str("agent_name", c.AgentName);
        r["call_count"] = c.CallCount;
        if (emitCalls && c.CallIndex > 0) r["call_index"] = c.CallIndex;
        if (c.ReportSequence > 0) r["report_sequence"] = c.ReportSequence;
        Str("span_id", c.SpanId);
        r["error_count"] = c.ErrorCount;
        r["input_tokens"] = c.InputTokens;
        r["output_tokens"] = c.OutputTokens;
        if (c.ReasoningTokens is { } reasoning) r["reasoning_tokens"] = reasoning;
        r["cached_input_tokens"] = c.CachedInputTokens;
        r["cache_write_tokens"] = c.CacheWriteTokens;
        r["cache_write_1h_tokens"] = c.CacheWrite1hTokens;
        if (c.CostUsd is { } cost) r["cost_usd"] = (double)cost;
        r["cost_explicit"] = c.CostExplicit;
        if (c.CostSource is { } source) r["cost_source"] = source.Wire();
        if (c.Credits is { } credits) r["credits"] = (double)credits;
        r["credits_explicit"] = c.CreditsExplicit;
        Str("call_purpose", c.CallPurpose);
        if (c.FallbackUsed is { } fallback) r["fallback_used"] = fallback;
        if (c.Byok is { } byok) r["byok"] = byok;
        if (c.LatencyMs is { } latency) r["latency_ms"] = latency;
        if (c.TimeToFirstTokenMs is { } ttft) r["time_to_first_token_ms"] = ttft;
        Str("finish_reason", c.FinishReason);
        Str("error_type", c.ErrorType);
        Str("response_id", c.ResponseId);
        Str("service_tier", c.ServiceTier);
        r["server_tool_call_count"] = c.ServerToolCallCount;
        if (c.ServerToolCostUsd is { } fee) r["server_tool_cost_usd"] = (double)fee;
        r["usage_known"] = c.UsageKnown;
        r["from_span"] = c.FromSpan;
        r["matched"] = c.Matched;
        r["started_at"] = EpochMs(c.StartedAt);
        r["ended_at"] = EpochMs(c.EndedAt);
        if (c.Span is { } span) r["span_source"] = SpanSourceNode(span);
        // What its unsent call event would send now, fitted as emit would; content of an event already sent stays out.
        if (c.CallEventPending && Capture.LlmCalls && c.Content is not null)
        {
            var props = EventBuilder.CallEvent(info, c, content: true);
            if (JsonTree.TrySnapshot(props, out var plain) && plain is Dictionary<string, object?> map)
            {
                var sent = EventFitter.FitProperties(CallEvent, map);
                if (sent.GetValueOrDefault("input_messages") is List<object?> messages)
                {
                    r["input_messages"] = SnapshotContext.FromPlain(messages);
                    if (sent.GetValueOrDefault("input_truncated") is true) r["input_truncated"] = true;
                }
                if (sent.GetValueOrDefault("output_text") is string text) r["output_text"] = text;
                if (sent.GetValueOrDefault("output_tool_calls") is List<object?> toolCalls) r["output_tool_calls"] = SnapshotContext.FromPlain(toolCalls);
            }
        }
        return r;
    }

    private static double EpochMs(DateTimeOffset t) => (t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / (double)TimeSpan.TicksPerMillisecond;

    private static DateTimeOffset FromEpochMs(double ms) => DateTimeOffset.UnixEpoch.AddTicks((long)Math.Round(ms * TimeSpan.TicksPerMillisecond));

    private static JsonObject SpanSourceNode(SpanSource s)
    {
        var o = new JsonObject { ["traceId"] = s.TraceId, ["spanId"] = s.SpanId };
        if (s.ParentSpanId is not null) o["parentSpanId"] = s.ParentSpanId;
        if (s.ResponseId is not null) o["responseId"] = s.ResponseId;
        if (s.RequestModel is not null) o["requestModel"] = s.RequestModel;
        if (s.ResponseModel is not null) o["responseModel"] = s.ResponseModel;
        o["start"] = s.Start;
        o["end"] = s.End;
        o["usage"] = s.Usage;
        o["output"] = s.Output;
        o["error"] = s.Error;
        o["llm"] = s.Llm;
        o["ancestors"] = new JsonArray([.. s.Ancestors.Select(a => (JsonNode)a)]);
        if (s.AncestorsComplete) o["ancestorsComplete"] = true;
        return o;
    }

    // Under the lock.
    private void WriteTools(JsonObject s)
    {
        var records = new JsonArray();
        foreach (var t in tools.Tools.Concat(tools.Overflowed))
        {
            var w = t.Capped && t.Settled ? ToolEventRules.AsFoldedTotals(t) : t;
            var r = new JsonObject();
            void Str(string key, string? value)
            {
                if (!string.IsNullOrEmpty(value)) r[key] = value;
            }
            Str("tool_name", w.Name);
            Str("raw_name", w.RawName);
            Str("tool_call_id", w.Id);
            Str("agent_name", w.AgentName);
            Str("agent_key", w.AgentKey);
            // An empty key differs from an agent named later: restore must not fall back to that name.
            if (t.AgentKey == "" && !string.IsNullOrEmpty(t.AgentName)) r["agent_key"] = "";
            Str("mcp_server", w.McpServer);
            Str("parent_tool", w.ParentTool);
            r["call_count"] = w.Calls;
            if (w.Error is { } error) r["error"] = error;
            Str("error_type", w.ErrorType);
            if (w.DurationMs is { } duration) r["duration_ms"] = duration;
            r["settled"] = w.Settled;
            r["fired"] = w.Fired;
            if (w.StructuredCandidate)
            {
                r["structured_candidate"] = true;
                r["tool_event_emitted"] = t.EventEmitted;
            }
            // Seen without an outcome (a duration-only result) still ends a wait.
            if (w.ResultSeen) r["result_seen"] = true;
            if (w.FoldedErrors is { } folded) r["error_count"] = folded;
            if (w.FoldedMeasured > 0)
            {
                r["measured_count"] = w.FoldedMeasured;
                r["total_duration_ms"] = w.FoldedMs;
                r["max_duration_ms"] = w.FoldedMaxMs;
            }
            if (w.FoldedErrorTypes is { Count: > 0 } types)
            {
                var o = new JsonObject();
                foreach (var (type, n) in types) o[type] = n;
                r["error_types"] = o;
            }
            if (!tools.Tools.Contains(t) || t.Capped) r["overflow"] = true;
            if (t.Frozen is { } outcome)
            {
                var o = new JsonObject { ["suppressed"] = outcome.Suppressed, ["properties"] = outcome.Properties.DeepClone() };
                if (ToolEventRules.EventErrorType(t, outcome.ErrorType) is { } eventType) o["error_type"] = eventType;
                if (outcome.ResultSizeBytes is { } size) o["result_size_bytes"] = size;
                r["rule_outcome"] = o;
            }
            records.Add(r);
        }
        if (records.Count > 0) s["pending_tools"] = records;
    }

    // ---- restore ----

    private void RestorePending(JsonObject snap)
    {
        var options = RudderStackAI.Options;
        lock (gate)
        {
            if (SnapshotText.Of(snap, "outcome") is { } restoredOutcome) outcome = restoredOutcome;
            if (SnapshotText.Of(snap, "confidence") is { } c && InteractionState.Confidences.Contains(c)) confidence = c;
            if (SnapshotText.Of(snap, "integration") is { } from) integration = from;
            if (SnapshotText.Of(snap, "sdk_trace_id") is { } trace && trace.Length == 32 && trace.All(char.IsAsciiHexDigitLower) && trace.Any(ch => ch != '0')) sdkTraceId = trace;
            RestoreSelection(snap);
            var contentOn = options.EmitLlmCalls && Capture.LlmCalls;
            if (snap["pending_calls"] is JsonArray pendingCalls)
            {
                foreach (var node in pendingCalls)
                {
                    if (node is JsonObject p) RestoreCall(p, contentOn, options.EmitLlmCalls);
                }
            }
            if (PendingFields.SafeInt(snap["report_count"], 0, out var reports)) calls.Reports = Clamp(reports);
            if (calls.LastOk is { } ok && PendingFields.SafeInt(snap["successful_call_sequence"], 0, out var sequence)) calls.LastOk = (ok.Call, Clamp(sequence) - 1);
            calls.Compactions = PendingFields.SafeInt(snap["pending_compactions"], 0, out var compactions) ? Clamp(compactions) : 0;
            calls.CallSequence = PendingFields.SafeInt(snap["call_sequence"], 0, out var sequenceCount) ? (long)sequenceCount : 0;
            if (snap["pending_tools"] is JsonArray pendingTools)
            {
                foreach (var node in pendingTools)
                {
                    if (node is JsonObject p) RestoreTool(p);
                }
            }
            var max = options.Limits.MaxCallsPerInteraction;
            if (snap["counted_tool_ids"] is JsonArray ids)
            {
                foreach (var id in ids)
                {
                    if (PendingFields.Text(id, out var text)) tools.CountId(text, max);
                }
            }
            tools.RestartOrder(calls.AllCalls);
        }
    }

    // Under the lock. Python's older snapshots stored these as positional lists.
    private void RestoreSelection(JsonObject snap)
    {
        string? model = null;
        string? provider = null;
        JsonNode? count = null;
        var persistent = false;
        switch (snap["primary"])
        {
            case JsonArray a when a.Count >= 3:
                provider = PendingFields.Text(a[0], out var p0) ? p0 : null;
                model = PendingFields.Text(a[1], out var m0) ? m0 : null;
                count = a[2];
                persistent = a.Count > 3 && a[3] is JsonValue v3 && v3.GetValueKind() == System.Text.Json.JsonValueKind.True;
                break;
            case JsonObject o:
                provider = PendingFields.Text(o["provider"], out var p1) ? p1 : null;
                model = PendingFields.Text(o["model"], out var m1) ? m1 : null;
                count = o["calls"];
                persistent = o["persistent"] is JsonValue v4 && v4.GetValueKind() == System.Text.Json.JsonValueKind.True;
                break;
        }
        if (model is not null && PendingFields.SafeInt(count, 0, out var calls0))
        {
            primary = (model, provider, Clamp(calls0));
            primaryPersistent = persistent;
        }

        string? status = null;
        string? errorType = null;
        string? pauseReason = null;
        JsonNode? hintCalls = null;
        switch (snap["outcome_hint"])
        {
            case JsonArray a when a.Count >= 3:
                status = PendingFields.Text(a[0], out var s0) ? s0 : null;
                errorType = PendingFields.Text(a[1], out var e0) ? e0 : null;
                hintCalls = a[2];
                pauseReason = a.Count > 3 && PendingFields.Text(a[3], out var r0) ? r0 : null;
                break;
            case JsonObject o:
                status = PendingFields.Text(o["status"], out var s1) ? s1 : null;
                errorType = PendingFields.Text(o.ContainsKey("errorType") ? o["errorType"] : o["error_type"], out var e1) ? e1 : null;
                pauseReason = PendingFields.Text(o.ContainsKey("pauseReason") ? o["pauseReason"] : o["pause_reason"], out var r1) ? r1 : null;
                hintCalls = o["calls"];
                break;
        }
        if (status is not null && InteractionState.ResponseStatuses.Contains(status) && PendingFields.SafeInt(hintCalls, 0, out var hintCount)) hint = new OutcomeHint(status, errorType, pauseReason, Clamp(hintCount));
    }

    // Under the lock.
    private void RestoreCall(JsonObject p, bool content, bool emitCalls)
    {
        string? Str(string key) => PendingFields.Text(p[key], out var v) && v.Length > 0 ? v : null;
        long Whole(string key, long fallback = 0) => PendingFields.Number(p[key], out var v) && v >= 0 ? (long)v : fallback;
        double? Float(string key) => PendingFields.Number(p[key], out var v) && v >= 0 ? v : null;
        bool? Flag(string key) => PendingFields.Boolean(p[key]) ? p[key]!.GetValue<bool>() : null;
        decimal? Money(string key) => Float(key) is { } v ? InteractionState.Money(v) : null;

        var errorType = Str("error_type");
        var cost = Money("cost_usd");
        var credits = Money("credits");
        var costSource = CostSources.Parse(Str("cost_source"));
        var count = Clamp(Math.Max(1, Whole("call_count", 1)));
        var now = RudderStackAI.Clock.GetUtcNow();
        var c = new RecordedCall
        {
            Provider = Str("provider"),
            Model = Str("model"),
            RawModel = Str("raw_model"),
            RequestedModel = Str("requested_model"),
            AgentName = Str("agent_name"),
            CallCount = count,
            CallIndex = Whole("call_index"),
            // Older snapshots lack the order: their records keep snapshot order.
            ReportSequence = PendingFields.SafeInt(p["report_sequence"], 1, out var sequence) ? Clamp(sequence) : calls.Reports + 1,
            SpanId = Str("span_id"),
            ErrorCount = Clamp(Whole("error_count")),
            InputTokens = Whole("input_tokens"),
            OutputTokens = Whole("output_tokens"),
            ReasoningTokens = PendingFields.SafeInt(p["reasoning_tokens"], 0, out var reasoning) ? (long)reasoning : null,
            CachedInputTokens = Whole("cached_input_tokens"),
            CacheWriteTokens = Whole("cache_write_tokens"),
            CacheWrite1hTokens = Whole("cache_write_1h_tokens"),
            CostUsd = cost,
            // Legacy failed records could only have a reported cost; successful ones are ambiguous.
            CostExplicit = Flag("cost_explicit") ?? (errorType is not null && cost is not null),
            Credits = credits,
            CreditsExplicit = Flag("credits_explicit") ?? (credits is not null),
            CallPurpose = Str("call_purpose"),
            FallbackUsed = Flag("fallback_used"),
            Byok = Flag("byok"),
            LatencyMs = Float("latency_ms"),
            TimeToFirstTokenMs = Float("time_to_first_token_ms"),
            FinishReason = Str("finish_reason"),
            ErrorType = errorType,
            ResponseId = Str("response_id"),
            ServiceTier = Str("service_tier"),
            ServerToolCallCount = Whole("server_tool_call_count"),
            ServerToolCostUsd = Money("server_tool_cost_usd"),
            UsageKnown = Flag("usage_known") ?? true,
            FromSpan = Flag("from_span") ?? false,
            // Older snapshots lack matching state: keep their conservative no-match behaviour.
            Matched = Flag("matched") ?? true,
            StartedAt = Float("started_at") is { } started ? FromEpochMs(started) : now,
            EndedAt = Float("ended_at") is { } ended ? FromEpochMs(ended) : now,
            CallEventPending = emitCalls && Flag("call_event_pending") == true,
            CallEventEmitted = Flag("call_event_emitted") == true,
        };
        if (c.ErrorType is not null)
        {
            if (!c.CostExplicit && (c.ErrorType == "cancelled" || costSource != CostSource.Registered)) c.CostUsd = null;
            if (!c.CreditsExplicit) c.Credits = null;
        }
        if (Flag("unpriced") == true)
        {
            c.CostUsd = null;
            c.ErrorType = null;
        }
        if (Flag("fees_unknown") == true) c.ServerToolCostUsd = null;
        c.CostSource = c.CostUsd is null ? null : costSource ??
            (c.CostExplicit ? CostSource.Reported : CostSource.Registered);
        if (c.CostExplicit && c.CostUsd is { } usd) c.ReportedCost = (usd, CostSource.Reported);
        // Legacy Go snapshots used this flag for a folded group's partial credits.
        if (Flag("uncredited") == true) c.Credits = null;
        if (p["span_source"] is JsonObject spanNode) c.Span = SpanSourceOf(spanNode);
        // Sent as stored, never masked again, and only when this run captures call content.
        if (content && c.CallEventPending) c.Content = PendingContent(p);
        if (Flag("history_only") == true && c.CallEventPending && Flag("last") != true && Flag("last_ok") != true)
        {
            // Neither marker: a folded group's unsent call event, not the last call's outcome.
            c.Overflow = new FoldFlags
            {
                Ok = c.ErrorType is null,
                UnpricedOk = c.ErrorType is null && c.CostUsd is null,
                UnpricedServerTools = Flag("fees_unknown") == true,
                UncreditedOk = c.ErrorType is null && c.Credits is null,
            };
            calls.PendingOverflow[CallAccounting.BreakdownKey(c)] = c;
            return;
        }
        if (Flag("history_only") != true)
        {
            calls.Calls.Add(c);
            calls.Reports++;
        }
        if (Flag("last") == true) calls.Last = c;
        // A restored successful call precedes any override applied after restoration.
        if (Flag("last_ok") == true) calls.LastOk = (c, calls.Reports - 1);
        calls.BindSeen(c);
    }

    private static SpanSource SpanSourceOf(JsonObject o)
    {
        string? Text(string key) => PendingFields.Text(o[key], out var v) ? v : null;
        PendingFields.Number(o["start"], out var start);
        PendingFields.Number(o["end"], out var end);
        return new SpanSource
        {
            TraceId = Text("traceId") ?? "",
            SpanId = Text("spanId") ?? "",
            ParentSpanId = Text("parentSpanId"),
            ResponseId = Text("responseId"),
            RequestModel = Text("requestModel"),
            ResponseModel = Text("responseModel"),
            Start = start,
            End = end,
            Usage = o["usage"]?.GetValue<bool>() ?? false,
            Output = o["output"]?.GetValue<bool>() ?? false,
            Error = o["error"]?.GetValue<bool>() ?? false,
            Llm = o["llm"]?.GetValue<bool>() ?? false,
            Ancestors = o["ancestors"] is JsonArray a ? [.. a.Select(x => x!.GetValue<string>())] : [],
            AncestorsComplete = o["ancestorsComplete"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.True,
        };
    }

    // A pending call's stored content: copies, so the app mutating its snapshot later changes nothing.
    private static CallContentFields? PendingContent(JsonObject p)
    {
        var messages = p["input_messages"] is JsonArray m ? (JsonArray)m.DeepClone() : null;
        var text = PendingFields.Text(p["output_text"], out var t) ? t : null;
        var calls = p["output_tool_calls"] is JsonArray tc ? (JsonArray)tc.DeepClone() : null;
        if (messages is null && text is null && calls is null) return null;
        return new CallContentFields(messages, messages is not null && p["input_truncated"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.True, text, calls);
    }

    // Under the lock.
    private void RestoreTool(JsonObject p)
    {
        string? Str(string key) => PendingFields.Text(p[key], out var v) && v.Length > 0 ? v : null;
        bool Flag(string key) => PendingFields.Boolean(p[key]) && p[key]!.GetValue<bool>();
        double? Float(string key) => PendingFields.Number(p[key], out var v) && v >= 0 ? v : null;
        var t = new RecordedTool
        {
            Name = Str("tool_name"),
            RawName = Str("raw_name"),
            Id = Str("tool_call_id"),
            AgentName = Str("agent_name"),
            // The empty key is kept: it differs from falling back to the agent named later.
            AgentKey = PendingFields.Text(p["agent_key"], out var key) ? key : null,
            McpServer = Str("mcp_server"),
            ParentTool = Str("parent_tool"),
            Calls = PendingFields.SafeInt(p["call_count"], 0, out var n) ? Clamp(n) : 1,
            Error = PendingFields.Boolean(p["error"]) ? p["error"]!.GetValue<bool>() : null,
            ErrorType = Str("error_type"),
            DurationMs = Float("duration_ms"),
            Settled = Flag("settled"),
            Fired = Flag("fired"),
            StructuredCandidate = Flag("structured_candidate"),
            ResultSeen = Flag("result_seen"),
            EventEmitted = Flag("tool_event_emitted"),
            FoldedErrors = PendingFields.SafeInt(p["error_count"], 0, out var errors) ? Clamp(errors) : null,
            FoldedMeasured = PendingFields.SafeInt(p["measured_count"], 0, out var measured) ? Clamp(measured) : 0,
            FoldedMs = Float("total_duration_ms") ?? 0,
            FoldedMaxMs = Float("max_duration_ms") ?? 0,
        };
        if (p["rule_outcome"] is JsonObject o)
        {
            t.Frozen = new RuleOutcome
            {
                Suppressed = o["suppressed"]?.GetValue<bool>() ?? false,
                Properties = o["properties"] is JsonObject props ? (JsonObject)props.DeepClone() : [],
                ErrorType = PendingFields.Text(o["error_type"], out var type) ? type : null,
                ResultSizeBytes = PendingFields.SafeInt(o["result_size_bytes"], 0, out var size) ? (long)size : null,
            };
        }
        if (p["error_types"] is JsonObject types)
        {
            foreach (var (name, count) in types)
            {
                if (!PendingFields.SafeInt(count, 0, out var c) || c == 0) continue;
                var normalized = ErrorClassifier.ToolErrorType(name);
                t.FoldedErrorTypes ??= new Dictionary<string, int>(StringComparer.Ordinal);
                t.FoldedErrorTypes[normalized] = Clamp((long)t.FoldedErrorTypes.GetValueOrDefault(normalized) + Clamp(c));
            }
        }
        var overflow = Flag("overflow");
        // An overflow record with an ID that never ran was kept past the cap, in case a pause waits on it.
        var capped = overflow && t.Id is not null && !t.Settled;
        if (capped) t.Capped = true;
        if (overflow && !capped) tools.RestoreFolded(t);
        else tools.Restore(t);
    }
}
