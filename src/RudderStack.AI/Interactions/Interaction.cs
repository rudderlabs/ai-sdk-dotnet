extern alias Rudder;

using System.Text.Json.Nodes;
using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// One prompt and its answer: the model and tool calls recorded into it become one <c>ai_response_received</c> (per
/// paused or final segment), after the held <c>ai_user_prompt_created</c>. Start one with
/// <see cref="RudderStackAI.RunInteractionAsync{T}"/> or <see cref="RudderStackAI.StartInteraction"/>. Thread-safe;
/// no member throws into your code.
/// </summary>
public sealed partial class Interaction
{
    private Interaction? successor;

    internal void RedirectTo(Interaction restored)
    {
        lock (gate)
        {
            lock (restored.gate)
            {
                restored.bindings += bindings;
                bindings = 0;
                Volatile.Write(ref successor, restored);
            }
        }
    }

    internal Interaction Resolve()
    {
        var current = this;
        while (Volatile.Read(ref current.successor) is { } next) current = next;
        return current;
    }

    private const string PromptEvent = "ai_user_prompt_created";
    private const string ResponseEvent = "ai_response_received";
    private const string CallEvent = "ai_llm_response_received";

    // Guards the state below. Events are built under it; Emitter and every user callback run after it is released.
    private readonly object gate = new();
    private readonly CallAccounting calls = new();
    private readonly ToolEventRules tools = new();
    private readonly Queue<Draft> outbox = new();
    private readonly InteractionInfo info;
    private readonly IRudderAnalyticsClient? analytics;
    private readonly IRudderAnalyticsClient? adapterAnalytics;
    private readonly IReadOnlyDictionary<string, object?>? appContext;
    private readonly long? sessionId;
    private readonly Func<bool>? disconnected;
    // A continuation's context (Node #scope): its own resolved values, cookies already read. A fresh run keeps the caller's.
    private readonly AIContextValues scope;
    private string? integration;
    private bool draining;
    private bool settled;
    private bool ended;
    private bool clientDisconnected;
    private DateTimeOffset segmentStart;
    private DateTimeOffset? pausedAt;
    private DateTimeOffset? firstToken;
    private TimeSpan pausedTotal;
    private int pauseCount;
    private OutcomeHint? hint;
    private (string? Model, string? Provider, int Calls)? primary;
    // A marked selection survives later calls (Node primary.persistent); only a pause segment cut clears it.
    private bool primaryPersistent;
    private string? intent;
    private string? outcome;
    private string? confidence;
    private string? traceId;

    internal Interaction(InteractionOptions options, IRudderAnalyticsClient? adapterAnalytics = null)
    {
        options ??= new InteractionOptions();
        var snap = options.Resume?.Root;
        Resumed = snap is not null;
        var ctx = RudderStackAI.CurrentContext;
        var identity = IdentityResolver.Resolve(
            new IdentityInputs
            {
                UserId = options.UserId,
                AnonymousId = options.AnonymousId,
                Cookies = options.Cookies,
                CookieHeader = options.CookieHeader,
                IdentityFromCookies = snap is null ? options.IdentityFromCookies : false,
            },
            ctx);
        // A snapshot's identity and run fields are authoritative, also where it leaves one out: the restoring request's
        // cookies and options belong to someone else.
        string? Opt(string key, string? option) => snap is null ? option : SnapshotText.Of(snap, key);
        UserId = snap is null ? identity.UserId : SnapshotText.Of(snap, "user_id");
        AnonymousId = snap is null ? identity.AnonymousId : SnapshotText.Of(snap, "anonymous_id");
        sessionId = snap is null ? identity.SessionId : SnapshotText.PositiveInt(snap, "session_id");
        Trigger = Opt("trigger", options.Trigger) switch
        {
            null or "user" => "user",
            "system" => "system",
            _ => Invalid("invalid-trigger", "invalid trigger; using user", "user"),
        };
        Id = InteractionState.NonEmpty(Opt("interaction_id", options.InteractionId)) ?? Guid.NewGuid().ToString();
        ConversationId = InteractionState.NonEmpty(Opt("conversation_id", options.ConversationId)) ??
            InteractionState.NonEmpty(ctx?.ConversationId) ?? (options.OneShot ? Id : Guid.NewGuid().ToString());
        string? Field(string key, string? option, string? fromContext = null) =>
            InteractionState.NonEmpty(Opt(key, option)) ?? (snap is null ? InteractionState.NonEmpty(fromContext) : null);
        info = new InteractionInfo(
            Id,
            ConversationId,
            Trigger,
            Field("feature", options.Feature, ctx?.Feature),
            SurfaceOf(Opt("surface", options.Surface)) ?? (snap is null ? SurfaceOf(ctx?.Surface) : null),
            Field("account_id", options.AccountId, ctx?.AccountId),
            Field("on_behalf_of", options.OnBehalfOf, ctx?.OnBehalfOf),
            Field("trigger_source", options.TriggerSource),
            Field("task_name", options.TaskName),
            Field("trigger_event_id", options.TriggerEventId),
            Field("parent_interaction_id", options.ParentInteractionId),
            Field("agent_version", options.AgentVersion, ctx?.AgentVersion),
            Field("variant", options.Variant, ctx?.Variant));
        intent = Opt("intent", options.Intent);
        traceId = Opt("trace_id", options.TraceId);
        Capture = CapturePolicyResolver.Resolve(RudderStackAI.Options.CaptureContent, options.CaptureContent);
        ToolBreakdownOn = options.ToolBreakdown ?? RudderStackAI.Options.ToolBreakdown;
        Classify = options.Classify ?? (Trigger == "user");
        analytics = options.Analytics ?? ctx?.Analytics;
        this.adapterAnalytics = adapterAnalytics;
        appContext = snap is null ? options.Context ?? ctx?.Context : SnapshotContext.Merge(snap, options.Context ?? ctx?.Context);
        disconnected = ctx?.Disconnected;
        var started = RudderStackAI.Clock.GetUtcNow();
        segmentStart = started;
        if (snap is not null)
        {
            pauseCount = Clamp(SnapshotText.Count(snap, "pause_count"));
            var waited = started.ToUnixTimeMilliseconds() - SnapshotText.Count(snap, "paused_at");
            pausedTotal = TimeSpan.FromMilliseconds(SnapshotText.Count(snap, "total_paused_ms") + Math.Max(0, waited));
            foreach (var (provider, id) in SnapshotSeen.Pairs(snap)) calls.RestoreSeen(provider, id, RudderStackAI.Options.Limits.MaxCallsPerInteraction);
        }
        scope = new AIContextValues
        {
            UserId = UserId,
            AnonymousId = AnonymousId,
            ConversationId = ConversationId,
            Feature = info.Feature,
            Surface = info.Surface,
            AccountId = info.AccountId,
            OnBehalfOf = info.OnBehalfOf,
            AgentVersion = info.AgentVersion,
            Variant = info.Variant,
            Analytics = analytics ?? adapterAnalytics,
            Context = WithSession(appContext, sessionId),
            Disconnected = disconnected,
            IdentityFromCookies = false,
        };
        var takenOver = snap is not null ? InteractionRegistry.TakeOver(this, SnapshotText.Of(snap, "pause_token")) : null;
        Untracked = takenOver is null && !InteractionRegistry.Admit(this);
        if (snap is not null && !Untracked)
        {
            try
            {
                RestorePending(snap);
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.Internal, "Interaction.restore", ex);
            }
        }
        KeepPrompt(options.PromptText);
        // Publish to existing scopes only after the restored accumulator is initialized.
        takenOver?.RedirectTo(this);
    }

    // A stand-in when construction failed: never tracked, so it sends nothing, but the app's work still runs.
    private Interaction()
    {
        Id = Guid.NewGuid().ToString();
        ConversationId = Id;
        Trigger = "user";
        info = new InteractionInfo(Id, ConversationId, Trigger, null, null, null, null, null, null, null, null, null, null);
        Capture = CapturePolicyResolver.Resolve();
        scope = new AIContextValues { ConversationId = ConversationId, IdentityFromCookies = false };
        Untracked = true;
    }

    internal static Interaction Fallback() => new();

    /// <summary>The interaction ID (<c>interaction_id</c>).</summary>
    public string Id { get; }

    /// <summary>The conversation ID (<c>conversation_id</c>).</summary>
    public string ConversationId { get; }

    internal string? UserId { get; }

    internal string? AnonymousId { get; }

    internal string Trigger { get; }

    internal ResolvedCapture Capture { get; }

    internal bool ToolBreakdownOn { get; }

    internal bool Classify { get; }

    internal bool Untracked { get; }

    // Continued from a pause snapshot: sends no prompt and no task start, and runs in its own saved scope like a paused one.
    internal bool Resumed { get; set; }

    internal bool Ended
    {
        get
        {
            lock (gate) return ended;
        }
    }

    internal bool Paused
    {
        get
        {
            lock (gate) return (pausedAt is not null || pausing) && !ended;
        }
    }

    /// <summary>Whether the run is paused (<see cref="Pause"/>) and not resumed or ended yet.</summary>
    public bool IsPaused => Paused;

    // The current segment's start: the TTL is measured from it.
    internal DateTimeOffset StartedAt
    {
        get
        {
            lock (gate) return segmentStart;
        }
    }

    /// <summary>
    /// Makes this interaction current for the calling flow until disposed, so model calls report into it.
    /// <see cref="RudderStackAI.CurrentContext"/> keeps the caller's values, with this interaction's agent version and
    /// variant over them; after a pause or a resume it is the interaction's own identity, conversation and fields.
    /// </summary>
    /// <remarks>
    /// Like any <see cref="AsyncLocal{T}"/> value, it does not flow out of an <c>async</c> method that calls it: prefer
    /// <see cref="RunAsync{T}(Func{Task{T}})"/>, which owns the scope.
    /// </remarks>
    public IDisposable Activate()
    {
        var outer = Ambient.Context.Value;
        var previous = (Ambient.Interaction.Value, outer);
        bool saved;
        lock (gate) saved = Resumed || pauseCount > 0;
        Ambient.Interaction.Value = this;
        // Node run(): a continuation runs in its saved scope; a fresh run merges only agentVersion and variant.
        Ambient.Context.Value = saved ? scope
            : info.AgentVersion is null && info.Variant is null ? outer
            : (outer ?? new AIContextValues()) with
            {
                AgentVersion = info.AgentVersion ?? outer?.AgentVersion,
                Variant = info.Variant ?? outer?.Variant,
            };
        return new Restore(previous);
    }

    /// <summary>Runs <paramref name="fn"/> with this interaction current, so model calls inside report into it.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="fn">The work.</param>
    /// <returns>What <paramref name="fn"/> returns; its exception is rethrown unchanged.</returns>
    public async Task<T> RunAsync<T>(Func<Task<T>> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        using (Activate()) return await fn().ConfigureAwait(false);
    }

    /// <summary>Runs <paramref name="fn"/> with this interaction current, so model calls inside report into it.</summary>
    /// <param name="fn">The work; its exception is rethrown unchanged.</param>
    public async Task RunAsync(Func<Task> fn)
    {
        ArgumentNullException.ThrowIfNull(fn);
        using (Activate()) await fn().ConfigureAwait(false);
    }

    /// <summary>Sets the intent. After the prompt event was sent it lands on <c>ai_response_received</c> only.</summary>
    /// <param name="intent">What the user wants.</param>
    public void SetIntent(string intent)
    {
        lock (gate) this.intent = intent;
    }

    /// <summary>Sets the outcome (for example <c>resolved</c>, <c>escalated</c>) before the interaction ends.</summary>
    /// <param name="outcome">The outcome.</param>
    public void SetOutcome(string outcome)
    {
        lock (gate) this.outcome = outcome;
    }

    /// <summary>Sets how confident the agent was in its answer: <c>low</c>, <c>medium</c> or <c>high</c>; another value is not sent.</summary>
    /// <param name="confidence">The confidence.</param>
    public void SetConfidence(string confidence)
    {
        if (confidence is not null && !InteractionState.Confidences.Contains(confidence))
        {
            Warnings.Once("invalid-confidence", "invalid confidence; not sent");
            return;
        }
        lock (gate) this.confidence = confidence;
    }

    /// <summary>Links the interaction to a trace in Langfuse, LangSmith or OpenTelemetry (<c>trace_id</c>).</summary>
    /// <param name="traceId">The trace ID.</param>
    public void SetTraceId(string traceId)
    {
        lock (gate) this.traceId = traceId;
    }

    /// <summary>Counts context compactions in this answer segment (<c>compaction_count</c>).</summary>
    /// <param name="count">How many; negative counts as 0.</param>
    public void RecordCompaction(int count = 1)
    {
        lock (gate)
        {
            if (!ended && count > 0) calls.Compactions = (int)Math.Min(int.MaxValue, (long)calls.Compactions + count);
        }
    }

    /// <summary>
    /// Accepts the latest call's output although it stopped at the output-token cap: that cap no longer makes the answer
    /// incomplete. The call keeps its <c>finish_reason</c>; a later call that hits the cap counts again.
    /// </summary>
    public void AcceptOutput()
    {
        lock (gate)
        {
            calls.Accepted = calls.Last;
            if (hint is { ErrorType: "length" } h && h.Calls == calls.Reports) hint = null;
        }
    }

    /// <summary>Sends <c>ai_user_prompt_created</c>; <see cref="RudderStackAI.StartInteraction"/> does it for <c>user</c> interactions.</summary>
    /// <param name="promptText">The prompt, sent as <c>prompt_text</c> only with content capture on (masked).</param>
    /// <param name="inputMethod"><c>input_method</c> (<c>text</c>, <c>voice</c>, <c>button</c>).</param>
    /// <param name="attachmentCount"><c>attachment_count</c>; a negative count is left out.</param>
    /// <param name="attachmentTypes"><c>attachment_types</c>: <c>image</c>, <c>audio</c>, <c>video</c>, <c>pdf</c>, else <c>file</c>.</param>
    public void EmitPrompt(string? promptText = null, string? inputMethod = null, int? attachmentCount = null, IReadOnlyList<string>? attachmentTypes = null)
    {
        try
        {
            var kinds = AttachmentKinds(attachmentTypes);
            lock (gate)
            {
                if (Untracked || ended) return;
                outbox.Enqueue(new Draft(PromptEvent, RudderStackAI.Clock.GetUtcNow(), _ =>
                {
                    var p = EventBuilder.Base(info);
                    if (!string.IsNullOrEmpty(inputMethod)) p["input_method"] = inputMethod;
                    if (attachmentCount is >= 0) p["attachment_count"] = attachmentCount.Value;
                    if (kinds is not null) p["attachment_types"] = new JsonArray([.. kinds.Select(k => (JsonNode)k)]);
                    string? currentIntent;
                    lock (gate) currentIntent = intent;
                    if (!string.IsNullOrEmpty(currentIntent)) p["intent"] = currentIntent;
                    if (promptText is not null && Capture.AnswerText && EventBuilder.Mask(promptText) is { } masked) p["prompt_text"] = masked;
                    return p;
                }));
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "EmitPrompt", ex);
        }
        Drain();
    }

    /// <summary>
    /// Reports one model call (or <see cref="LlmCall.CallCount"/> aggregated calls). Returns false when it was ignored: a
    /// repeated provider response ID, or the interaction already ended.
    /// </summary>
    /// <param name="call">The call.</param>
    public bool RecordCall(LlmCall call)
    {
        if (call is null) return false;
        try
        {
            var admitted = RecordCallCore(call);
            // A rejected duplicate must not replace the turn the classifier and evaluator will see.
            if (admitted) KeepText(call);
            return admitted;
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "RecordCall", ex);
            return false;
        }
        finally
        {
            Drain();
        }
    }

    /// <summary>
    /// Counts a tool call the model made. A call already counted under the same <see cref="ToolCall.Id"/> is not counted
    /// again; its name and outcome fill in.
    /// </summary>
    /// <param name="call">The call.</param>
    public void RecordToolCall(ToolCall call)
    {
        if (call is null) return;
        RecordToolCalls([call]);
    }

    /// <summary>Counts <paramref name="count"/> tool calls with no ID or name.</summary>
    /// <param name="count">How many; 0 or less records nothing.</param>
    public void RecordToolCall(int count)
    {
        if (count <= 0) return;
        var capped = false;
        try
        {
            lock (gate)
            {
                if (Untracked || ended) return;
                Resume();
                var before = tools.CapHit;
                tools.RecordCount(count, RudderStackAI.Options.Limits.MaxCallsPerInteraction);
                capped = !before && tools.CapHit && !calls.CapReported;
                if (capped) calls.CapReported = true;
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "RecordToolCall", ex);
        }
        if (capped) ReportCap();
    }

    /// <summary>
    /// Reports how a tool call recorded under <see cref="ToolResult.Id"/> went. Results for IDs this interaction never
    /// recorded (earlier turns) are ignored.
    /// </summary>
    /// <param name="result">The outcome.</param>
    public void RecordToolResult(ToolResult result)
    {
        if (result is null) return;
        try
        {
            var size = ToolEventRules.SizeOutsideLock(result.Name, result.Result);
            lock (gate)
            {
                if (Untracked || ended) return;
                if (tools.RecordResult(result, size) is { } tool) ToolEvent(tool, final: false);
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "RecordToolResult", ex);
        }
        Drain();
    }

    /// <summary>
    /// Ends the answer and sends its <c>ai_response_received</c>. A <c>paused</c> end sends this segment and keeps the
    /// interaction open; a final end is idempotent. Waits at most 5 s for a stream report in flight on another thread.
    /// If another thread is sending this interaction's events, that thread sends these too and runs their callbacks
    /// (<see cref="ToolEventRule"/> <c>When</c>/<c>Properties</c>, the redact hook); <see cref="RudderStackAI.FlushAsync"/> waits for it.
    /// </summary>
    /// <param name="options">How it ended; unset fields are derived from the calls.</param>
    public void End(EndOptions? options = null) => EndCore(options ?? new EndOptions(), wait: options?.EndReason is null);

    // A call's own finalizer must not overwrite the SDK's end reason.
    internal void EndOwnInteraction(EndOptions? options = null) => EndCore(options ?? new EndOptions(), wait: true, ownInteraction: true);

    // A status hint: what End reports unless a call is recorded after it.
    internal void HintOutcome(string status, string? errorType = null, string? pauseReason = null)
    {
        lock (gate)
        {
            if (status == "error" && errorType == "app_error" && calls.ProviderFailure(hint) is not null) return;
            hint = new OutcomeHint(status, errorType, pauseReason, calls.Reports);
        }
    }

    // Overrides primary_model / primary_provider (defaults to the last successful call) until a later call.
    internal void SetPrimaryModel(string model, string? provider = null, bool persistent = false)
    {
        lock (gate)
        {
            if (primaryPersistent && !persistent) return;
            primary = (ProviderNormalization.CanonicalModel(model), provider, calls.Reports);
            primaryPersistent = persistent;
        }
    }

    // The first streamed token of the answer; the earliest mark wins.
    internal void MarkFirstToken(DateTimeOffset? at = null)
    {
        lock (gate)
        {
            if (ended || pausedAt is not null) return;
            var mark = at ?? RudderStackAI.Clock.GetUtcNow();
            if (mark >= segmentStart && (firstToken is null || mark < firstToken)) firstToken = mark;
        }
    }

    // A model call starts in this interaction: the held prompt goes out now.
    internal void CallStarted(string? from)
    {
        lock (gate)
        {
            if (ended) return;
            Resume();
            integration ??= from;
            settled = true;
        }
        Drain();
    }

    // The client went away before the answer finished.
    internal void ClientGone()
    {
        lock (gate)
        {
            if (!ended) clientDisconnected = true;
        }
    }

    // How an exception that ended the answer ends it (Node answerEnd); never waits for stream reports.
    internal void EndWithError(Exception error)
    {
        try
        {
            var (status, errorType) = ErrorClassifier.Classify(error);
            EndCore(new EndOptions { Status = status, ErrorType = errorType }, wait: false);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "end", ex);
        }
    }

    private bool RecordCallCore(LlmCall input)
    {
        var options = RudderStackAI.Options;
        var model = input.Model;
        var provider = ProviderNormalization.RoutedProvider(input.Provider, model);
        var fromSpan = input.Integration?.StartsWith("tracing", StringComparison.Ordinal) == true;
        var now = RudderStackAI.Clock.GetUtcNow();
        var endedAt = input.EndedAt ?? now;
        var startedAt = input.StartedAt is { } s && s < endedAt ? s : endedAt;
        var responseKey = InteractionState.NonEmpty(input.ResponseId) is { } id ? CallAccounting.ResponseKey(provider, id) : null;
        var inputTokens = InteractionState.Count(input.InputTokens);
        var outputTokens = InteractionState.Count(input.OutputTokens);
        var cachedTokens = InteractionState.Count(input.CachedInputTokens);
        var writeTokens = InteractionState.Count(input.CacheWriteTokens);
        var write1hTokens = Math.Min(InteractionState.Count(input.CacheWrite1hTokens), writeTokens);
        var serviceTier = ProviderNormalization.NormalizeServiceTier(input.ServiceTier, provider);
        var serverTools = input.ServerToolCalls?.Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) ?? [];
        var usageKnown = !input.UsageUnknown;
        var reported = CostCalculator.ReportedCost(input.CostUsd);
        var cost = reported is { } rc ? InteractionState.Money(rc) : null;
        CostSource? costSource = cost is not null ? CostSource.Reported : null;
        decimal? serverFee = null;
        // Failed calls keep reported amounts, but never estimates from usage.
        if (input.ErrorType is null && cost is null && usageKnown)
        {
            var priced = CostCalculator.Price(provider, model, inputTokens, outputTokens, cachedTokens, writeTokens, write1hTokens, serviceTier, serverTools);
            cost = priced?.CostUsd;
            costSource = priced?.Source;
            serverFee = priced?.ServerToolCostUsd;
        }
        var callCount = Math.Max(input.CallCount, 1);
        var agentName = InteractionState.NonEmpty(input.AgentName);
        var timed = input.StartedAt is not null;
        // Credits, the merged metadata and the content are filled in below.
        var recorded = new RecordedCall
        {
            Provider = provider,
            Model = model is null ? null : ProviderNormalization.CanonicalModel(model),
            RawModel = model,
            RequestedModel = ProviderNormalization.RoutedModel(input.RequestedModel, model),
            CallCount = callCount,
            ErrorCount = (int)Math.Min(InteractionState.Count(input.ErrorCount ?? (input.ErrorType is not null ? callCount : 0)), callCount),
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            // Never more than output, which already holds it, unless output is 0: a call with reasoning has output, so 0 means its total is unknown.
            ReasoningTokens = input.ReasoningTokens is { } r ? (outputTokens > 0 ? Math.Min(InteractionState.Count(r), outputTokens) : InteractionState.Count(r)) : null,
            CachedInputTokens = cachedTokens,
            CacheWriteTokens = writeTokens,
            CacheWrite1hTokens = write1hTokens,
            ServiceTier = serviceTier,
            ServerToolCallCount = serverTools.Values.Aggregate(0L, (a, n) => Totals.Add(a, n)),
            ServerToolCostUsd = serverFee,
            CostUsd = cost,
            CostSource = costSource,
            CostExplicit = reported is not null,
            AgentName = agentName,
            CallPurpose = InteractionState.NonEmpty(input.CallPurpose),
            FallbackUsed = input.FallbackUsed,
            Byok = input.Byok,
            LatencyMs = timed ? (long)Math.Round((endedAt - startedAt).TotalMilliseconds, MidpointRounding.AwayFromZero) : null,
            TimeToFirstTokenMs = timed && input.FirstTokenAt is { } first && first >= startedAt && first <= endedAt
                ? (long)Math.Round((first - startedAt).TotalMilliseconds, MidpointRounding.AwayFromZero)
                : null,
            FinishReason = InteractionState.NonEmpty(input.FinishReason),
            ErrorType = input.ErrorType,
            ResponseId = InteractionState.NonEmpty(input.ResponseId),
            UsageKnown = usageKnown,
            FromSpan = fromSpan,
            StartedAt = startedAt,
            EndedAt = endedAt,
            AnswerText = Capture.AnswerText ? input.OutputText : null,
            SpanId = input.SpanId,
            Span = input.Span,
        };
        RecordedCall? retained;
        CallJoin join;
        bool suppressed;
        lock (gate)
        {
            if (Untracked) return false;
            if (ended)
            {
                DebugLog.Write("call reported after the interaction ended");
                return false;
            }
            settled = true;
            var (match, counted) = calls.Match(responseKey, recorded, agentName);
            // Counted by an earlier segment, or a repeat that adds nothing.
            if (counted && (match is null || (!CallAccounting.IsTwin(match, fromSpan) && !CallAccounting.Enriches(match, recorded))))
            {
                match?.AgentName ??= agentName;
                return false;
            }
            retained = match;
            join = CallAccounting.Join(retained, recorded, CreditsOf(input.Credits));
            suppressed = retained?.PricingActive == true;
            if (join.Repeat)
            {
                // Published before user code runs, so a nested repeat prices all the metadata.
                retained!.AgentName ??= recorded.AgentName;
                retained.CallPurpose ??= recorded.CallPurpose;
                retained.FallbackUsed = recorded.FallbackUsed;
                retained.Byok = recorded.Byok;
                retained.Revision++;
            }
        }

        var credits = join.Credits;
        decimal? pricedReportedCost = null;
        var hook = join.RunHook && !suppressed ? options.Credits : null;
        CreditsInput? retryInput = null;
        var overlapAttempts = 0;
        var snapshot = retained;
        CaptureReport? report = null;
        var capped = false;

        // Pricing is in flight until the call is admitted: a pause from another thread waits for it (and the call joins its segment).
        var pricing = hook is not null;
        if (pricing)
        {
            lock (gate) pricingInFlight++;
        }
        try
        {
            bool? result = null;
            if (hook is not null)
            {
                var pricedCalls = join.Repeat ? retained!.CallCount : Math.Max(callCount, retained?.CallCount ?? 1);
                // What an attempt prices: a retry moves past the merged basis once a nested report changed the call.
                var useOwn = join.ReplacesTwin || snapshot is null;
                using (CallbackGuard.Enter(this))
                {
                    try
                    {
                        credits = CreditsRunner.Price(
                            hook,
                            () =>
                            {
                                lock (gate)
                                {
                                    var attempt = recorded.PricingAttempts++;
                                    snapshot?.PricingActive = true;
                                    if (retryInput is not null) return (retryInput, 0);
                                    var meta = recorded;
                                    if (attempt > 0 && snapshot is not null)
                                    {
                                        useOwn = join.ReplacesTwin && !snapshot.Matched;
                                        var earlier = useOwn ? recorded : snapshot;
                                        pricedCalls = join.Repeat ? earlier.CallCount : Math.Max(Math.Max(earlier.CallCount, callCount), snapshot.CallCount);
                                        meta = new RecordedCall
                                        {
                                            AgentName = snapshot.AgentName ?? recorded.AgentName,
                                            CallPurpose = snapshot.CallPurpose ?? recorded.CallPurpose,
                                            FallbackUsed = snapshot.FallbackUsed ?? recorded.FallbackUsed,
                                            Byok = snapshot.Byok ?? recorded.Byok,
                                        };
                                    }
                                    if (join.Repeat) snapshot!.Credits = null;
                                    var basis = useOwn ? recorded : snapshot!;
                                    var other = useOwn ? snapshot : recorded;
                                    var costBasis = snapshot is not null && CallAccounting.IsTwin(snapshot, fromSpan) &&
                                        basis.CostSource != CostSource.Reported && other?.CostSource == CostSource.Reported ? other : basis;
                                    pricedReportedCost = costBasis.CostSource == CostSource.Reported ? costBasis.CostUsd : null;
                                    return (CreditsInputOf(basis, pricedCalls, meta, costBasis), snapshot?.Revision ?? 0);
                                }
                            },
                            (pricedInput, revision, pricedCredits) =>
                            {
                                lock (gate)
                                {
                                    snapshot?.PricingActive = false;
                                    if (retryInput is null && (snapshot?.Revision ?? 0) != revision) return false;
                                }
                                result = Admit(pricedInput, pricedCredits);
                                return result is not null;
                            },
                            () => overlapAttempts);
                    }
                    finally
                    {
                        if (snapshot is not null)
                        {
                            lock (gate) snapshot.PricingActive = false;
                        }
                    }
                }
            }
            result ??= Admit(null, credits);
            if (capped) ReportCap();
            return result.GetValueOrDefault();
        }
        finally
        {
            if (pricing)
            {
                lock (gate)
                {
                    pricingInFlight--;
                    Monitor.PulseAll(gate);
                }
            }
        }

        bool? Admit(CreditsInput? pricedInput, decimal? pricedCredits)
        {
            recorded.Credits = retryInput is null ? pricedCredits : null;
            recorded.CreditsExplicit = join.CreditsExplicit;

            // Captured and masked outside the lock: app serializers and the redact hook are user code.
            if (report is null && options.EmitLlmCalls && Capture.LlmCalls && (input.InputMessages is not null || input.OutputText is not null || input.OutputToolCalls is not null))
            {
                report = new CaptureReport();
                try
                {
                    using (CallbackGuard.Enter(this)) recorded.Content = EventBuilder.MaskContent(CallContent.Capture(input.InputMessages, input.OutputText, input.OutputToolCalls, report));
                }
                catch (Exception ex)
                {
                    ErrorReporter.Report(ErrorKind.Internal, "call content", ex);
                }
            }

            lock (gate)
            {
                if (ended) return false;
                // Matched again: the credits hook may have recorded (or matched) a twin meanwhile.
                var (match, counted) = calls.Match(responseKey, recorded, agentName);
                var twin = match is not null && CallAccounting.IsTwin(match, fromSpan);
                if (twin && !ReferenceEquals(match, retained) && match is { CreditsExplicit: false } &&
                    (fromSpan
                        ? recorded.CostExplicit && match is { CostExplicit: false, UsageKnown: true, ErrorType: null }
                        : !recorded.CostExplicit && match.CostExplicit) &&
                    (pricedInput is not null || retryInput is not null))
                {
                    var merged = CallAccounting.PreviewTwin(match, recorded);
                    var mergedInput = CreditsInputOf(fromSpan ? match : merged, merged.CallCount, merged, merged);
                    if (pricedInput is not null && pricedInput != mergedInput)
                    {
                        if (retryInput is null) overlapAttempts = match.PricingAttempts;
                        snapshot = match;
                        retryInput = mergedInput;
                        return null;
                    }
                    recorded.Credits = pricedCredits;
                    pricedReportedCost = merged.CostUsd;
                }
                integration ??= input.Integration;
                var recordedWhilePaused = pausedAt is not null;
                Resume();
                // The last successful span call is the answer when end gets no text; not while a pause is delivering.
                if (pausedAt is null && string.IsNullOrEmpty(input.ErrorType) && fromSpan && Capture.AnswerText)
                {
                    spanResponseText = input.OutputText;
                    spanResponseSource = recorded;
                }
                if (counted && match is null) return false;
                // Only new calls and twins contribute timing; repeats can enrich metadata only.
                // A call recorded while paused belongs to the delivered segment, not the resumed one.
                // The token stays with the call until the answer is built: a twin can still change the call's outcome.
                // One before the segment start is not the answer's, and kept it would hide a twin's valid one.
                // Nor is one before the call's own start, which is clamped when the call ends first.
                if (!recordedWhilePaused && (match is null || twin) &&
                    recorded.TimeToFirstTokenMs is not null && input.ErrorType is null && input.FirstTokenAt >= segmentStart &&
                    input.FirstTokenAt >= input.StartedAt)
                {
                    recorded.AnswerFirstTokenAt = input.FirstTokenAt;
                }
                if (match is not null && twin)
                {
                    MergeTwin(match, recorded, pricedReportedCost);
                    // A folded call is not read again: its first token marks the answer now.
                    if (match.ErrorType is null && match.AnswerFirstTokenAt is { } late && !calls.Calls.Contains(match)) MarkFirstToken(late);
                    EmitReadyCalls();
                    return !fromSpan;
                }
                if (match is not null)
                {
                    var named = string.IsNullOrEmpty(match.AgentName);
                    CallAccounting.Enrich(match, recorded, join.Repeat, hook is not null && retryInput is null);
                    if (named && !string.IsNullOrEmpty(match.AgentName)) tools.RestampCall(match, calls.Calls, calls.AllCalls);
                    if (pausedAt is null) EmitReadyCalls();
                    return false;
                }
                recorded.ReportSequence = calls.Reports + 1;
                tools.Writes++;
                tools.StampCall(recorded);
                var admitted = calls.Admit(recorded, responseKey, options.Limits.MaxCallsPerInteraction);
                // A folded call is not read again: its first token marks the answer now.
                if (!admitted && recorded.AnswerFirstTokenAt is { } folded) MarkFirstToken(folded);
                if (!admitted && !calls.CapReported)
                {
                    calls.CapReported = true;
                    capped = true;
                }
                if (options.EmitLlmCalls)
                {
                    recorded.CallEventPending = true;
                    if (!admitted) calls.PendOverflowEvent(recorded);
                    recorded.CaptureReport = report;
                    EmitReadyCalls();
                }
            }
            return true;
        }
    }

    // Folds a twin report in; one that names the agent of an agentless call moves that call's place in the wait order.
    private void MergeTwin(RecordedCall kept, RecordedCall later, decimal? pricedReportedCost)
    {
        var named = string.IsNullOrEmpty(kept.AgentName);
        calls.MergeTwin(kept, later, pricedReportedCost);
        if (ReferenceEquals(spanResponseSource, later)) spanResponseSource = kept;
        kept.AnswerText = later.AnswerText ?? kept.AnswerText;
        if (named && !string.IsNullOrEmpty(kept.AgentName)) tools.RestampCall(kept, calls.Calls, calls.AllCalls);
    }

    // The credits hook's input: the basis call's usage with the report's merged metadata.
    private static CreditsInput CreditsInputOf(RecordedCall b, int callCount, RecordedCall meta, RecordedCall costBasis) => new()
    {
        Provider = b.Provider,
        Model = b.RawModel ?? b.Model,
        InputTokens = b.InputTokens,
        OutputTokens = b.OutputTokens,
        ReasoningTokens = b.ReasoningTokens,
        CachedInputTokens = b.CachedInputTokens,
        CacheWriteTokens = b.CacheWriteTokens,
        ServiceTier = b.ServiceTier,
        CostUsd = costBasis.CostUsd is { } c ? (double)c : null,
        CostSource = costBasis.CostSource?.Wire(),
        CallCount = callCount,
        AgentName = meta.AgentName,
        CallPurpose = meta.CallPurpose,
        FallbackUsed = meta.FallbackUsed,
        Byok = meta.Byok,
    };

    private static decimal? CreditsOf(double? value) =>
        value is { } v && double.IsFinite(v) && v >= 0 ? InteractionState.Money(v) : null;

    private void RecordToolCalls(IReadOnlyList<ToolCall> list)
    {
        var capped = false;
        try
        {
            // Measured before the lock: the walk runs app code (enumerators, getters, converters).
            var sizes = list.Select(c => ToolEventRules.SizeOutsideLock(c?.Name, c?.Result)).ToList();
            lock (gate)
            {
                if (Untracked || ended) return;
                var max = RudderStackAI.Options.Limits.MaxCallsPerInteraction;
                var before = tools.CapHit;
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is not { } call) continue;
                    // An earlier item's event may have paused the run.
                    Resume();
                    if (tools.Record(call, max, sizes[i]) is { } tool) ToolEvent(tool, final: false);
                }
                capped = !before && tools.CapHit && !calls.CapReported;
                if (capped) calls.CapReported = true;
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "RecordToolCall", ex);
        }
        if (capped) ReportCap();
        Drain();
    }

    private static void ReportCap() =>
        ErrorReporter.Report(
            ErrorKind.LimitReached,
            "maxCallsPerInteraction",
            new RudderStackAIException(
                ErrorKind.LimitReached,
                $"an interaction recorded more than Limits.MaxCallsPerInteraction ({RudderStackAI.Options.Limits.MaxCallsPerInteraction}) calls; only its totals grow"));

    // Under the lock: the declared event of a settled call (any call when final), once.
    private void ToolEvent(RecordedTool tool, bool final)
    {
        if (ended || pausedAt is not null || tool.Fired || tool.Capped || tool.Name is null || (!tool.Settled && !final)) return;
        if (ToolEventRules.RuleOf(tool) is not { } rule) return;
        tool.Fired = true;
        var args = tool.Args;
        var result = tool.Result;
        // A pause froze the rules: they are not evaluated again, which is also why a restored run needs no arguments.
        var frozen = tool.Frozen;
        tool.Args = tool.Result = null;
        var sdk = EventBuilder.Base(info);
        sdk["trigger"] = Trigger;
        if (tool.AgentName is { } agent) sdk["agent_name"] = agent;
        sdk["tool_name"] = tool.Name;
        if (tool.Id is { } id) sdk["tool_call_id"] = id;
        sdk["tool_status"] = ToolEventRules.Status(tool);
        if (ToolEventRules.EventErrorType(tool, frozen?.ErrorType) is { } failure) sdk["error_type"] = failure;
        // An unknown outcome never reports a 0 duration.
        if (tool.DurationMs is { } ms && !(tool.Error is null && ms == 0)) sdk["tool_duration_ms"] = (long)Math.Round(ms, MidpointRounding.AwayFromZero);
        if (tool.McpServer is { } server) sdk["mcp_server"] = server;
        // A frozen outcome without a size predates the result: the size measured since stands.
        if ((frozen?.ResultSizeBytes ?? tool.ResultSize) is { } size) sdk["result_size_bytes"] = size;
        var capture = Capture;
        Enqueue(new Draft(rule.Event, RudderStackAI.Clock.GetUtcNow(), report =>
        {
            var outcome = frozen ?? ComputeRuleOutcome(rule, args, result, null, report);
            if (outcome.Suppressed) return null;
            JsonObject custom = [];
            // Policy at delivery: a restoring worker's privacy settings apply to what was frozen elsewhere.
            foreach (var (key, value) in outcome.Properties)
            {
                if (ContentProperties.DropContentProperty(key, capture) || InteractionState.ToolEventReserved.Contains(ContentProperties.NormalizePropertyKey(key))) continue;
                custom[key] = value?.DeepClone();
            }
            if (frozen is null) lock (gate) tool.EventEmitted = true;
            var (p, kept) = EventBuilder.Merge(custom, sdk);
            if (EventBuilder.FitCustom(rule.Event, p, kept))
            {
                Warnings.Once("tool-event-too-large", $"{rule.Event} was over {EventFitter.MaxPropertiesBytes} bytes; sent without its Properties output");
            }
            return p;
        }));
    }

    // Under the lock: call events whose numbers are final, in order; a span's report waits for its wrapper twin.
    private void EmitReadyCalls(bool all = false)
    {
        foreach (var call in calls.Calls)
        {
            if (!all && call.CallEventPending && !call.Matched && (call.FromSpan || !call.UsageKnown) && call.LatencyMs is not null) return;
            EmitCallEvent(call);
        }
        foreach (var call in calls.PendingOverflow.Values) EmitCallEvent(call);
        calls.PendingOverflow.Clear();
    }

    private void EmitCallEvent(RecordedCall call)
    {
        if (!call.CallEventPending) return;
        call.CallEventPending = false;
        call.CallEventEmitted = true;
        var props = EventBuilder.CallEvent(info, call, Capture.LlmCalls);
        call.Content = null;
        Enqueue(new Draft(CallEvent, RudderStackAI.Clock.GetUtcNow(), _ => props, call.CaptureReport));
        call.CaptureReport = null;
    }

    private void EndCore(EndOptions o, bool wait, bool ownInteraction = false)
    {
        using var sdkEnd = o.EndReason is null ? null : new SdkEnd(this);
        if (wait) WaitForReports();
        var gone = false;
        if (disconnected is { } check && o.ClientDisconnected != true)
        {
            try
            {
                gone = check();
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.UserCallback, "disconnected", ex);
            }
        }
        var closed = false;
        string? warning = null;
        TurnSnapshot? text = null;
        try
        {
            string? status;
            string? pauseReason = null;
            var pauseNow = false;
            bool pausedBefore;
            lock (gate)
            {
                if (ended || pausing || (o.EndReason is not null && pausedAt is not null)) return;
                if (Untracked)
                {
                    ended = true;
                    closed = true;
                    return;
                }
                status = o.Status;
                if (status is not null && !InteractionState.ResponseStatuses.Contains(status))
                {
                    // A typo must not lose the answer: the status is derived from the calls instead.
                    warning = "End: invalid status; using the status derived from the calls";
                    status = null;
                }
                if (o.ClientDisconnected == true || gone) clientDisconnected = true;
                if (ownInteraction && ReferenceEquals(sdkBeforeEnd?.Owner, this)) return;
                var pauseHint = hint is { } h && h.Calls == calls.Reports ? h : (OutcomeHint?)null;
                pauseNow = o.EndReason is null && (status == "paused" || (status is null && pauseHint?.Status == "paused"));
                pauseReason = o.PauseReason ?? pauseHint?.PauseReason;
                pausedBefore = pausedAt is not null;
            }
            if (pauseNow)
            {
                PauseCore(pauseReason, o.ResponseText, o.ExtraProperties);
                return;
            }
            RunBeforeEnd("end", sdkEnd);
            lock (gate)
            {
                if (ended || pausing || (o.EndReason is not null && pausedAt is not null)) return;
                // A pause a finalizer requested stands unless the caller named a final status.
                if (!pausedBefore && o.EndReason is null && status is null && pausedAt is not null) return;
                var pauseHint = hint is { } h && h.Calls == calls.Reports ? h : (OutcomeHint?)null;
                if (o.EndReason is null && (status == "paused" || (status is null && pauseHint?.Status == "paused")))
                {
                    pauseNow = true;
                    pauseReason = o.PauseReason ?? pauseHint?.PauseReason;
                }
                else
                {
                    // Ended while paused: the wait counts as paused time and the final segment starts now. Not a resume: a
                    // tool the pause still waits on never ran, so nothing counts it.
                    if (pausedAt is { } since)
                    {
                        var now = RudderStackAI.Clock.GetUtcNow();
                        if (now > since) pausedTotal += now - since;
                        pausedAt = null;
                        segmentStart = now;
                        tools.DropAwaited();
                    }
                    // Calls whose outcome never arrived are sent now, as unknown.
                    foreach (var tool in tools.Tools.ToList())
                    {
                        if (!ToolEventRules.StructuredPending(tool)) ToolEvent(tool, final: true);
                    }
                    FilterSpanCalls();
                    // Only a final end drops forced structured-output calls that never ran.
                    tools.DropStructuredPending();
                    ended = true;
                    closed = true;
                    EmitReadyCalls(all: true);
                    var sdk = BuildResponse(status, o.ErrorType, o.PauseReason, o.EndReason, o.BlockReason, final: true);
                    EnqueueResponse(sdk, o.ResponseText ?? spanResponseText, o.ExtraProperties);
                    text = TakeText(sdk["response_status"]?.GetValue<string>() == "success", o.ResponseText);
                }
            }
            if (pauseNow) PauseCore(pauseReason, o.ResponseText, o.ExtraProperties);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "end", ex);
            lock (gate)
            {
                ended = true;
                closed = true;
            }
        }
        finally
        {
            if (warning is not null) Warnings.Once("invalid-status", warning);
            if (closed) InteractionRegistry.Remove(this, pauseToken);
            Drain();
            if (text is not null) ScheduleText(text);
        }
    }

    /// <summary>
    /// Resumes a paused run in this process: the next segment starts now. A model or tool call recorded while paused resumes
    /// it too. Does nothing unless paused.
    /// </summary>
    public void Resume()
    {
        lock (gate)
        {
            if (pausedAt is not { } since || ended || pausing) return;
            var now = RudderStackAI.Clock.GetUtcNow();
            if (now > since) pausedTotal += now - since;
            pausedAt = null;
            segmentStart = now;
            InteractionRegistry.Resume(this, pauseToken);
        }
    }

    // masked: responseText was masked already (a pause masks before it captures the totals).
    private void EnqueueResponse(JsonObject sdk, string? responseText, IReadOnlyDictionary<string, object?>? extra, bool masked = false)
    {
        var capture = Capture;
        Enqueue(new Draft(ResponseEvent, RudderStackAI.Clock.GetUtcNow(), report =>
        {
            if (masked)
            {
                if (responseText is not null) sdk["response_text"] = responseText;
            }
            else if (responseText is not null && capture.AnswerText && EventBuilder.Mask(responseText) is { } text)
            {
                sdk["response_text"] = text;
            }
            var custom = EventBuilder.Custom(extra, capture, InteractionState.Reserved, sdk, report);
            var (p, kept) = EventBuilder.Merge(custom, sdk);
            EventBuilder.FitCustom(ResponseEvent, p, kept);
            return p;
        }));
    }

    // Under the lock: the SDK's ai_response_received properties of this segment (Node #build).
    private JsonObject BuildResponse(string? status, string? errorType, string? pauseReason, string? endReason, string? blockReason, bool final)
    {
        if (status == "error" && errorType == "app_error" && calls.ProviderFailure(hint) is { } failure) (status, errorType) = failure;
        // The SDK closing an open interaction (shutdown, TTL): the answer never finished.
        if (endReason is not null) status = "incomplete";
        if (status is null && hint is { } h && h.Calls == calls.Reports)
        {
            status = h.Status;
            errorType ??= h.ErrorType;
            pauseReason ??= h.PauseReason;
        }
        var last = calls.Last;
        if (status is null)
        {
            // The last call decides; a last answer cut off at the output-token limit, or filtered, did not finish.
            var finished = last is null ? null : calls.FinishError(last);
            if (last?.ErrorType is { } failed)
            {
                status = ErrorClassifier.StatusFor(failed);
                errorType ??= failed;
            }
            else if (finished is not null)
            {
                errorType ??= finished;
                status = ErrorClassifier.StatusFor(finished);
            }
            else
            {
                status = "success";
            }
        }
        if (status == "cancelled") errorType ??= "cancelled";

        var p = EventBuilder.Base(info);
        p["response_status"] = status;
        if (endReason is not null) p["end_reason"] = endReason;
        if (status == "paused")
        {
            if (pauseReason is not null && !InteractionState.PauseReasons.Contains(pauseReason))
            {
                Warnings.Once("invalid-pause-reason", "invalid pause reason; using other");
                pauseReason = null;
            }
            p["pause_reason"] = pauseReason ?? "other";
        }
        if (status == "blocked")
        {
            if (blockReason is not null && !InteractionState.BlockReasons.Contains(blockReason))
            {
                Warnings.Once("invalid-block-reason", "invalid block reason; using other");
                blockReason = null;
            }
            p["block_reason"] = blockReason ?? "other";
        }
        p["trigger"] = Trigger;
        if (clientDisconnected) p["client_disconnected"] = true;
        var lastOk = calls.LastOk?.Call;
        var named = lastOk ?? last;
        var over = primary is { } pr && (primaryPersistent || (calls.LastOk?.Seq ?? -1) < pr.Calls) ? pr : ((string? Model, string? Provider, int Calls)?)null;
        var primaryModel = over is { } o ? o.Model : named?.Model;
        var primaryProvider = over is { } o2 ? o2.Provider : named?.Provider;
        if (!string.IsNullOrEmpty(primaryModel)) p["primary_model"] = primaryModel;
        if (!string.IsNullOrEmpty(primaryProvider)) p["primary_provider"] = primaryProvider;
        var now = RudderStackAI.Clock.GetUtcNow();
        p["latency_ms"] = Math.Max(0, (long)Math.Round((now - segmentStart).TotalMilliseconds, MidpointRounding.AwayFromZero));
        // Recorded calls' first tokens count by each call's merged outcome, beside the stream marks.
        var first = firstToken;
        foreach (var c in calls.Calls)
        {
            if (c.ErrorType is null && c.AnswerFirstTokenAt is { } at && at >= segmentStart && (first is null || at < first)) first = at;
        }
        if (first is { } ft) p["time_to_first_token_ms"] = (long)Math.Round((ft - segmentStart).TotalMilliseconds, MidpointRounding.AwayFromZero);
        var all = calls.AllCalls.ToList();
        p["llm_call_count"] = all.Aggregate(0L, (a, c) => Totals.Add(a, c.CallCount));
        var toolList = tools.AllTools.Where(t => status != "paused" || !tools.Carried(t)).ToList();
        p["tool_call_count"] = toolList.Aggregate(0L, (a, t) => Totals.Add(a, t.Calls));
        // A cancelled turn with no recorded call has unknown usage: omitted rather than reported as free.
        if (status != "cancelled" || calls.Reports > 0)
        {
            var input = all.Aggregate(0L, (a, c) => Totals.Add(a, c.InputTokens));
            var output = all.Aggregate(0L, (a, c) => Totals.Add(a, c.OutputTokens));
            p["total_input_tokens"] = input;
            p["total_output_tokens"] = output;
            if (all.Exists(c => c.ReasoningTokens is not null)) p["total_reasoning_tokens"] = all.Aggregate(0L, (a, c) => Totals.Add(a, c.ReasoningTokens ?? 0));
            p["total_tokens"] = Totals.Add(input, output);
            p["total_cached_input_tokens"] = all.Aggregate(0L, (a, c) => Totals.Add(a, c.CachedInputTokens));
            p["total_cache_write_tokens"] = all.Aggregate(0L, (a, c) => Totals.Add(a, c.CacheWriteTokens));
        }
        if (Totals.Priced(all) is { } cost)
        {
            p["total_cost_usd"] = (double)cost.CostUsd;
            p["total_cost_source"] = cost.Source.Wire();
        }
        if (Totals.Credited(all) is { } credits) p["total_credits"] = (double)credits;
        if (calls.Compactions > 0) p["compaction_count"] = calls.Compactions;
        if (lastOk?.FinishReason is { } finish) p["finish_reason"] = finish;
        if (status != "success" && status != "blocked" && errorType is not null) p["error_type"] = errorType;
        if (!string.IsNullOrEmpty(intent)) p["intent"] = intent;
        if (!string.IsNullOrEmpty(outcome)) p["outcome"] = outcome;
        if (!string.IsNullOrEmpty(confidence)) p["confidence"] = confidence;
        var breakdown = calls.UsageBreakdown();
        if (breakdown.Count > 0) p["usage_breakdown"] = breakdown;
        if (ToolBreakdownOn && toolList.Count > 0) p["tool_breakdown"] = ToolEventRules.Breakdown(toolList);
        if (!string.IsNullOrEmpty(traceId)) p["trace_id"] = traceId;
        if (final && pauseCount > 0)
        {
            p["pause_count"] = pauseCount;
            p["total_paused_ms"] = (long)Math.Round(pausedTotal.TotalMilliseconds, MidpointRounding.AwayFromZero);
        }
        return p;
    }

    // Under the lock. The prompt waits for the first call or any other event, keeping its timestamp.
    private void Enqueue(Draft draft)
    {
        outbox.Enqueue(draft);
        settled = true;
    }

    // Sends queued events in order, one drainer at a time and never under the lock; a held prompt waits until settled.
    private void Drain()
    {
        TaskCompletionSource done;
        lock (gate)
        {
            if (draining || !settled || outbox.Count == 0) return;
            draining = true;
            // Registered before any other thread can see the drain, so FlushAsync waits for the events it still holds.
            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FlushCoordinator.TrackPending(done.Task);
        }
        try
        {
            while (true)
            {
                Draft? next;
                lock (gate)
                {
                    if (!settled || !outbox.TryDequeue(out next))
                    {
                        draining = false;
                        return;
                    }
                }
                try
                {
                    Send(next);
                }
                catch (Exception ex)
                {
                    // One event lost; the ones queued after it still go.
                    ErrorReporter.Report(ErrorKind.Internal, "emit", ex);
                }
            }
        }
        finally
        {
            done.TrySetResult();
        }
    }

    private void Send(Draft draft)
    {
        // App code runs in here (serializers, redaction, rule callbacks, the client's Track): it cannot pause this run.
        using var scope = CallbackGuard.Enter(this);
        // One report per event: a value in both the context and the properties is read once.
        var report = draft.Report ?? new CaptureReport();
        JsonObject? properties;
        try
        {
            properties = draft.Build(report);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, draft.Event, ex);
            return;
        }
        if (properties is null) return;
        var context = MessageContext.Build(appContext, sessionId, report);
        string? from;
        lock (gate) from = integration;
        Emitter.Emit(
            new TrackEnvelope(draft.Event, properties, context, UserId, AnonymousId, draft.Timestamp, from ?? "", null),
            new EmitSource(Interaction: analytics, Integration: adapterAnalytics));
    }

    // The app's context with the cookie session the interaction read (Node's #context). Each event checks whether the app
    // sets its own sessionId, as End does; an inherited view keeps its run's session.
    private static IReadOnlyDictionary<string, object?>? WithSession(IReadOnlyDictionary<string, object?>? app, long? sessionId) =>
        sessionId is { } id && app is not SessionContext ? new SessionContext(app, id) : app;

    internal static string? SurfaceOf(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (InteractionState.Surfaces.Contains(value)) return value;
        Warnings.Once("invalid-surface", "invalid surface; not sent");
        return null;
    }

    private static List<string>? AttachmentKinds(IReadOnlyList<string>? types)
    {
        if (types is null) return null;
        var kinds = new List<string>();
        foreach (var t in types)
        {
            if (string.IsNullOrEmpty(t)) continue;
            var kind = t.ToLowerInvariant();
            kind = InteractionState.AttachmentTypes.Contains(kind) ? kind : "file";
            if (!kinds.Contains(kind)) kinds.Add(kind);
        }
        return kinds.Count > 0 ? kinds : null;
    }

    private static string Invalid(string key, string message, string fallback)
    {
        Warnings.Once(key, message);
        return fallback;
    }

    /// <summary>An event waiting to be sent; <see cref="Build"/> runs outside the lock (masking, app values, rule callbacks).</summary>
    private sealed record Draft(string Event, DateTimeOffset Timestamp, Func<CaptureReport, JsonObject?> Build, CaptureReport? Report = null);

    private sealed class Restore((Interaction? Interaction, AIContextValues? Context) previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Ambient.Interaction.Value = previous.Interaction;
            Ambient.Context.Value = previous.Context;
        }
    }
}
