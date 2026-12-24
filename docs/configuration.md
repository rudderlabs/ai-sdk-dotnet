# Configuration

- [Client and Configure](#client-and-configure)
- [Options](#options)
- [Interactions](#interactions)
- [Identity and cookies](#identity-and-cookies)
- [Context](#context)
- [Tasks](#tasks)
- [Pauses and resumes](#pauses-and-resumes)
- [Pricing](#pricing)
- [Classifier and evaluator](#classifier-and-evaluator)
- [Sampling](#sampling)
- [Flush and shutdown](#flush-and-shutdown)
- [Errors and warnings](#errors-and-warnings)

## Client and Configure

The SDK sends every event through a RudderAnalytics client (`IRudderAnalyticsClient`) you create and own. The SDK never closes or disposes it.

```csharp
var analytics = new RudderClient(writeKey, new RudderConfig(dataPlaneUrl));
RudderStackAI.Configure(o => o.Analytics = analytics);
```

The client for an event is, in order: the interaction's `Analytics`, the context's, the integration's, then `AIOptions.Analytics`. With none, the SDK sends nothing and warns once.

`Configure` is process-wide. Its callback gets a copy of the current options, so only the properties it sets change. The copy is validated, then replaces the current options in one step. An invalid option throws `ArgumentException` naming the option, and nothing changes. The callback runs under a lock, so it must not wait for another thread that calls `Configure`. Outside `Configure` validation, the SDK never throws into your code.

Records such as `Limits` are changed with `with`: `o.Limits = o.Limits with { MaxCallsPerInteraction = 500 }`.

## Options

| Option | Default | Effect |
| --- | --- | --- |
| `Analytics` | none | Fallback RudderStack client. |
| `CaptureContent` | `None` | Which text to send, as `true`, `false` or a `CaptureContentPolicy`; see [privacy](privacy.md#content-capture). |
| `EmitLlmCalls` | off | One `ai_llm_response_received` per model call. |
| `EmitSpans` | off | Wrapper chat spans and manual spans as `ai_otel_span` events. Independent of `EmitLlmCalls`. |
| `EmitTaskStarted` | off | `ai_task_started` when a task starts. |
| `ToolBreakdown` | off | `tool_breakdown` on `ai_response_received`. |
| `IdentityFromCookies` | on | Read identity from the RudderStack JavaScript SDK cookies. |
| `Redact`, `RedactHook` | on, none | Built-in masking and your own; see [privacy](privacy.md#masking). |
| `EventRules` | none | [Declared tool events](events.md#declared-tool-events), by tool name. |
| `Classifier`, `Evaluator` | none | [Classifier and evaluator](#classifier-and-evaluator). |
| `Credits` | none | Your own credit price per call; see [pricing](#pricing). |
| `Prices` | none | Model prices; see [pricing](#pricing). |
| `AzureDeploymentModels` | none | Azure deployment name to base model, for pricing only. |
| `ServerFeedback` | on | Turn `TrackAction` off when the browser sends its own copy. |
| `OnError` | none | Told about contained failures; see [errors](#errors-and-warnings). |
| `FlushOnExit` | on | Best-effort flush at process exit; see [flush and shutdown](#flush-and-shutdown). |
| `SampleRates` | none | Share of each event to send; see [sampling](#sampling). |
| `Limits` | see below | Memory caps. |

`Limits`: `MaxOpenInteractions` (10000), `InteractionTtl` (1 hour), `MaxCallsPerInteraction` (1000) and `MaxMapEntries` (10000), each positive. Past `MaxOpenInteractions`, new interactions are not tracked. An interaction open past its TTL ends as `incomplete` with `end_reason: ttl_expired`. Past `MaxCallsPerInteraction`, totals keep counting but per-call detail is dropped. Hitting a cap reports `ErrorKind.LimitReached`.

## Interactions

One interaction is one prompt and its answer, across all its model calls.

```csharp
var answer = await RudderStackAI.RunInteractionAsync(
    new InteractionOptions { UserId = user.Id, ConversationId = chatId, Feature = "support_bot", Surface = Surfaces.Web },
    interaction => chat.CompleteChatAsync(messages));
```

- `RunInteractionAsync` makes the interaction current for the body, then ends it. An exception ends it with the classified error and is rethrown unchanged. A body that pauses leaves the run paused.
- `RunInteractionStream` and `interaction.Bind(stream)` end the interaction when the stream finishes, `cancelled` when the consumer stops early. Each read runs with the interaction current. A stream created outside an interaction and first read inside one binds to the interaction current at the first read.
- `StartInteraction` creates one without making it current. Pair it with `interaction.RunAsync(...)` and `interaction.End()`.
- Outside an interaction, each model call is its own answer. A tool result sent in the next request then never reaches the first call, so run the whole tool loop inside one interaction.
- A model call after its interaction ended is reported as a separate answer with `parent_interaction_id` set, and the SDK warns once.
- On the interaction: `SetIntent`, `SetOutcome`, `SetConfidence`, `SetTraceId`, `RecordCompaction`, `AcceptOutput`, `End(EndOptions)`, `Pause`, `Resume`, `GetUsage`, and `RecordCall`, `RecordToolCall`, `RecordToolResult` for [manual recording](integrations.md#manual-recording).
- `End` racing `Pause` from another thread keeps whichever the interaction accepts first; the other is ignored. This is unusual in practice.

`InteractionOptions` fields: identity (`UserId`, `AnonymousId`, `ConversationId`, `OneShot`, `InteractionId`), business context (`Feature`, `Surface`, `AccountId`, `OnBehalfOf`, `AgentVersion`, `Variant`), run context (`Trigger`, `TriggerSource`, `TriggerEventId`, `TaskName`, `ParentInteractionId`, `Intent`, `TraceId`), per-interaction overrides (`Analytics`, `CaptureContent`, `ToolBreakdown`, `Classify`, `IdentityFromCookies`, `Context`, `Cookies`, `CookieHeader`), the prompt event (`EmitPrompt`, `InputMethod`, `PromptText`, `AttachmentCount`, `AttachmentTypes`) and `Resume`. The XML docs describe each.

### Read usage mid-turn

```csharp
if (interaction.GetUsage().CostUsd >= budgetUsd) StopTheAgent();
```

`GetUsage()` returns the tokens, cost and per-model `Breakdown` that `ai_response_received` would report now, without sending anything. After `End()` it returns the final numbers.

- `CostUsd` is `null` when a successful call has no price ([Cost](events.md#cost)).
- Calls still running are not counted.
- A pause starts the numbers again from zero, as it does for the event.
- To tell the agent's own calls from calls made inside tools, label them with `AgentName` or `CallPurpose`: each label gets its own `Breakdown` entry.
- The event may drop breakdown entries to fit the size limit; `GetUsage()` keeps them all.

## Identity and cookies

Each event needs a `userId` or an `anonymousId`. The SDK resolves them per field, first match wins:

1. `UserId` / `AnonymousId` of the interaction options.
2. The values of `UseContext`.
3. The RudderStack JavaScript SDK cookies `rl_anonymous_id`, `rl_user_id` and `rl_session`, from `Cookies` or `CookieHeader` of the options, then of the context, unless `IdentityFromCookies` is off. The cookie values are decoded as the browser SDK encodes them.
4. An event that ends up with neither ID, whatever its trigger (user interactions and the `Track*` helpers included), is sent with `anonymousId: "ai_system"`.

The cookie fallback is not independent per field: when the first two steps resolve an `AnonymousId`, the `rl_user_id` cookie is not used, even when `UserId` is unset. The event then has that anonymous ID and no user ID.

`context.sessionId` comes from `rl_session`. Cookies and the `Cookie` header carry credentials: `InteractionOptions.ToString()` leaves them out; keep them out of your own logs.

## Context

`UseContext` sets defaults for the code that runs inside the scope, typically one web request:

```csharp
using (RudderStackAI.UseContext(new AIContextValues { UserId = user.Id, AccountId = org.Id, CookieHeader = request.Headers.Cookie }))
{
    await HandleAsync();
}
```

`AIContextValues` holds `UserId`, `AnonymousId`, `ConversationId`, `Feature`, `AccountId`, `OnBehalfOf`, `Surface`, `AgentVersion`, `Variant`, `Analytics`, `Context`, `Cookies`, `CookieHeader` and `Disconnected`. Options passed to an interaction win over the context. The scope follows the async flow, so it reaches the code you `await` and is restored when disposed. `Disconnected` is read when the interaction ends: when it returns true, the answer carries `client_disconnected: true`.

`Context` of the options or the context is merged into every message's `context`. Cyclic edges and containers past 64 levels are left out. A `wrapperLibrary` key in it is nested; see [events](events.md#contextwrapperlibrary).

## Tasks

`RunTaskAsync(name, TaskOptions, fn)` runs a background job (schedule, webhook, queue, another agent) as one system interaction:

```csharp
await RudderStackAI.RunTaskAsync("alert-triage", new TaskOptions { AccountId = workspaceId, TriggerSource = "schedule" },
    task => TriageAsync());
```

- The actor is the system: the user, anonymous ID, conversation and cookies are never taken from the enclosing interaction or the context. Put the human the work is for in `OnBehalfOf`.
- Inside an interaction, a task chains to it: `parent_interaction_id`, the parent's conversation and `trigger_source: agent`. `Detached = true` stops that.
- The task flushes the RudderStack clients when it ends, so workers and serverless handlers can exit right after; `Flush = false` or a chained task does not. Classification and flush share one 2 s budget (`FlushTimeout`).
- `JoinInteraction(interactionId)` makes an interaction open in this process current for a scope, for a child run that has only the ID. An unknown, paused or ended ID warns and changes nothing.

## Pauses and resumes

A run that waits for an approval or a person's answer can pause:

```csharp
var snapshot = interaction.Pause(new PauseOptions { Reason = PauseReasons.Approval });
string json = snapshot!.ToJson();      // store it anywhere

// later, possibly in another process:
if (PausedInteraction.TryParse(json, out var restored, out _))
{
    await RudderStackAI.RunInteractionAsync(new InteractionOptions { Resume = restored }, _ => ContinueAsync());
}
```

- `Pause` sends `ai_response_received` with `response_status: paused` and this segment's totals, then starts the next segment from zero, so summing the segments counts each call once. A paused run is never ended by the TTL or shutdown.
- A resumed run keeps the IDs and identity of the snapshot and sends no prompt event. The final answer adds `pause_count` and `total_paused_ms`. A snapshot that is not valid is ignored with a warning and a fresh interaction starts.
- `Pause` returns null once the interaction ended, or while another pause is in progress. It is refused from inside an SDK callback of the same interaction (credits hook, redaction hook, content serializer, declared tool event) and reports `ErrorKind.PauseRefused`. From another thread it waits up to 5 s for pricing in flight.
- Tool calls are counted exactly once across a pause by tool-call ID (the snapshot keeps the counted IDs as `counted_tool_ids`); model calls are de-duplicated by provider response ID. A tool-call repeat without a tool-call ID, or past `MaxCallsPerInteraction`, counts again.
- A snapshot holds the content of calls whose event is still pending, already masked under the pause-time policy. See [privacy](privacy.md#snapshots).

## Pricing

The SDK ships default list prices from [genai-prices](https://github.com/pydantic/genai-prices) (MIT; see `THIRD-PARTY-NOTICES`). They refresh about monthly and ship in regular releases, so models released after your SDK version have no default price. Use `RegisterPrice` at run time to override an estimate, for example with a negotiated rate.

Default prices are on unless you set `RudderStackAI.Configure(o => o.DefaultPrices = false)`. With them off, only reported costs and registered prices are used; `EstimateCost` returns `null` if no registered price matches.

Reported costs can be wrong for you, for example when a provider bills above the list price a framework reports. Set `RudderStackAI.Configure(o => o.PreferRegisteredPrices = true)` and a matching registered price replaces a reported cost, on successful and failed calls, when the call's token usage is known (`cost_source: "registered"`). Default prices never replace a reported cost. Off by default.

```csharp
RudderStackAI.Configure(o => o.Prices = new Dictionary<string, ModelPrice>
{
    ["gpt-4.1-mini"] = new ModelPrice(InputPerMillion: 0.4m, OutputPerMillion: 1.6m, CacheReadPerMillion: 0.1m),
});
```

1. **Reported cost** wins unless the registered-price override applies: for example, OpenRouter `usage.cost`, LiteLLM `x-litellm-response-cost`, or a provider or framework's cost passed in `LlmCall.CostUsd`.
2. **Registered prices** come next. `RegisterPrice`, `RegisterPrices` and `Configure(o => o.Prices = ...)` add to the same table; `ClearPrices` clears only that table. A name matches exactly, with a version suffix, or as the bare name in a router ID (`gpt-4o` matches `openai/gpt-4o-2024-08-06`, not `gpt-4o-mini`). The longest match wins; on a tie the exact provider beats its alias, which beats a provider-independent price. Cache rates fall back to the input rate; 1-hour writes fall back to the cache-write rate. `TierMultipliers` apply to token rates (default 1×); `LongContext` rates apply to every token above the input threshold, and `ServerToolFees` are added only when every tool kind used has a fee. Costs round half-up to eight decimals.
3. **Default prices** use the same matching rules, but only for their provider or its same-service alias. Tags such as `:free` are not version suffixes, so they need an exact default key. Any matching registered price beats a default, regardless of name length.
4. **Tokens only** when none matches. `EstimateCost` uses registered prices, then defaults if enabled, and returns `null` for an unpriced `CostInput`.

`cost_source` identifies `reported`, `registered` or `default` cost on calls and usage breakdowns. Totals use `total_cost_source` and take the least certain source in the sum (`default`, then `registered`, then `reported`). `classifier_cost_source` accompanies `classifier_cost_usd`, which is not included in the totals. Server-tool fees are part of the cost and have no source of their own. See [events](events.md#cost) for when costs are omitted. With `PreferRegisteredPrices`, a failed call that reported a cost and has known token usage gets the registered price instead, and that cost counts in totals.

Defaults use global Vertex AI rates and exclude regional and multi-region surcharges, Azure data-zone and regional premiums, and time-of-day discounts. Audio, image and other modality tokens are priced at text rates; fine-tuned IDs (`ft:...`) and mainly audio, image and realtime models have no default price. Batch pricing requires a reported batch tier. A tier multiplier applies to every token rate, so estimates are off when rates are discounted differently (for example, OpenAI batch cache reads and some long-context tiers). Register your own price for these cases or for negotiated rates. Aggregate usage is priced as one call, so it can cross a long-context threshold no individual call crossed.

`Credits` prices each successful call in your own units. `CreditsInput` includes the call's tokens and, when known, `CostUsd` and `CostSource`. The hook must return the same value for the same input. When wrapper and tracing reports merge, explicit credits (including zero) take precedence; otherwise only the hook result for the merged input counts. Each call has at most three hook attempts, including attempts before the merge. If the input keeps changing after that, calculated credits are omitted and `ErrorKind.CreditsUnstable` is reported.

A wrapper can still emit its call event before its tracing twin arrives. Ending with merged pricing in flight does not wait for the hook; the merged call counts once without the pending calculated credits.

## Classifier and evaluator

Both are callbacks you provide; the SDK sends their results as events.

```csharp
RudderStackAI.Configure(o =>
{
    o.Classifier = new ClassifierOptions
    {
        Classify = async (turn, ct) => new ClassifyResult { Intent = "refund_request", Outcome = Outcomes.Resolved },
        Intents = ["refund_request", "order_status"],
    };
    o.Evaluator = new EvaluatorOptions
    {
        Evaluate = async (turn, ct) => [new Score { EvaluationName = "helpfulness", ScoreValue = 4, Evaluator = "code" }],
    };
});
```

- They run in the background after each successful answer. The classifier runs for `user` interactions by default and not for `system` ones; `InteractionOptions.Classify` overrides that. `ClassifierOptions.Timeout` bounds it. `FlushAsync` and `ShutdownAsync` wait for both.
- The turn carries the prompt and answer text whenever the SDK knows them, regardless of `CaptureContent`: the policy limits what is sent in events, not what these callbacks receive, and the text is not masked. `FromChatClient` therefore passes it to its model even with capture off, so capture-off is not a privacy boundary for the classifier or evaluator. Tool names and the history are always present when known.
- An intent outside `Intents` becomes `other`; an outcome outside `Outcomes` becomes `unclear`.
- A callback that throws reports `ErrorKind.UserCallback` and sends nothing. The classifier's own calls are never tracked.
- `TrackClassification`, `TrackScore`, `TrackAction` and `TrackLimitReached` send the same events from your own pipeline; see [events](events.md).

## Sampling

`SampleRates` maps an event name to a share from 0 to 1. Events with the same `interaction_id` share one sampling draw. Each event compares that draw with its own rate. Events with the same rate are kept or dropped together; different rates can keep some events and drop others. Kept events with a rate below 1 carry `sample_rate`. A rate of 1 sends every event without `sample_rate`. Events not listed are all sent. Leave `ai_response_received` out: cost totals need every answer.

## Flush and shutdown

The RudderAnalytics client queues events and sends them in the background. Flush before the process stops, or the tail is lost.

- Supported path: call `await RudderStackAI.ShutdownAsync()` from `IHostApplicationLifetime.ApplicationStopped`, after the host drains in-flight requests (from `ApplicationStopping`, a request still running is recorded as `incomplete` with no model calls). It ends open interactions as `incomplete` with `end_reason: shutdown`, waits for classifications and evaluations, then flushes every client the SDK used. Paused interactions stay paused. It never disposes your client, never throws and is safe to call twice.

```csharp
lifetime.ApplicationStopped.Register(
    () => RudderStackAI.ShutdownAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
```

- `FlushAsync` and `Flush` do the flush part only, for scripts and serverless handlers that exit after each run. The default timeout is 10 s. They return false on a timeout (reported as `ErrorKind.FlushTimeout`) or when a client's `Flush` throws (`ErrorKind.FlushFailed`).
  Do not wait for `Flush` or `FlushAsync` from an SDK callback such as `Disconnected` while an interaction is ending: the flush can wait for that end until its timeout.
- With `FlushOnExit` (default), the SDK also flushes on `ProcessExit` when events were sent since the last flush, for at most 2 s. This is best effort: the runtime bounds exit handlers, your client may already be disposed, and it ends no interaction and reports nothing.
- `RunTaskAsync` flushes when a top-level task ends.

## Errors and warnings

The SDK never throws into your code after `Configure` validated. It contains each failure and tells `OnError` (an exception and an `ErrorInfo` with `Kind`, `Where` and `Reason`), at most once per `ErrorKind` per minute; an exception thrown by the hook is ignored. Without a hook it writes one warning per kind to stderr, naming the exception type only, never a message or payload. `ErrorKind` values: `Internal`, `UserCallback`, `PauseRefused`, `CreditsUnstable`, `LimitReached`, `RedactionTimeout`, `FlushTimeout`, `FlushFailed`, `ClientOutdated`.
