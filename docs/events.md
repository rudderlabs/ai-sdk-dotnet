# Events

AI interaction events, sample payloads and property rules. JSON Schema: [`spec/ai-events-v0.4.schema.json`](../spec/ai-events-v0.4.schema.json). Data catalog and tracking plan: [`spec/rudderstack-catalog/`](../spec/rudderstack-catalog).

- [Event size](#event-size)
- [Common fields](#common-fields)
- [ai_user_prompt_created](#ai_user_prompt_created)
- [ai_response_received](#ai_response_received)
- [Status](#status)
- [Totals and usage_breakdown](#totals-and-usage_breakdown)
- [Cost](#cost)
- [tool_breakdown](#tool_breakdown)
- [ai_llm_response_received](#ai_llm_response_received)
- [Spans](#spans)
- [Declared tool events](#declared-tool-events)
- [ai_interaction_classified](#ai_interaction_classified)
- [ai_interaction_scored](#ai_interaction_scored)
- [ai_user_action and ai_limit_reached](#ai_user_action-and-ai_limit_reached)
- [Error types](#error-types)
- [context.wrapperLibrary](#contextwrapperlibrary)

## Event size

Two limits apply, and they are different:

- The RudderAnalytics client drops a message over 32 KiB. RudderAnalytics for .NET counts the serialized message in UTF-16 units. The data plane's own limit is larger: the gateway caps a request at 4000 KiB.
- The SDK budgets `properties` at 30,000 bytes in UTF-8, the same in every language SDK, and fits the whole message to 32,256 UTF-8 bytes (32 KiB minus 512), which the client always accepts.

An event over budget is trimmed in this order, until it fits:

1. `output_text` and `output_tool_calls` that overflow on their own, then the call's `input_messages` (oldest after the system prompt first, then the longest strings), with `input_truncated: true`.
2. Captured text: `output_text`, `output_tool_calls`, `response_text`, `prompt_text`, an elicitation's `requested_fields`, `action_details.feedback_text`.
3. `tool_breakdown` and `usage_breakdown` entries, from the end, so the metrics still arrive.
4. When the rest of the message (large IDs, your `Context`) leaves less room than the budget, the properties are trimmed into what is left. Then the app's `context` is dropped, keeping `context.wrapperLibrary` and any outer one. Then the outer `wrapperLibrary`. Then the event itself, with a warning that names only the event.

A declared tool event over budget is sent without the output of its rule's `Properties`. Each trim logs one warning per process.

## Common fields

Every event is a RudderAnalytics `Track` with `userId` or `anonymousId`. See [identity](configuration.md#identity-and-cookies).

| Property | Source |
| --- | --- |
| `conversation_id` | `InteractionOptions.ConversationId`, else the context's, else the `interaction_id` with `OneShot`, else a new UUID. A task takes `TaskOptions.ConversationId`, else its parent's, never the context's. A `Resume` snapshot's ID wins. |
| `interaction_id` | `InteractionOptions.InteractionId`, else a new UUID. A `Resume` snapshot's ID wins. |
| `feature`, `surface`, `account_id`, `on_behalf_of` | The options, else the context. A `surface` outside the `Surfaces` constants is dropped with a warning. |
| `trigger_source` | `TriggerSource`; a task with a parent defaults to `agent`. |
| `task_name`, `trigger_event_id` | The task name or `TaskName`; `TriggerEventId`. |
| `parent_interaction_id` | `ParentInteractionId`, the enclosing interaction of a chained task, or the ended interaction a late call belonged to. |

Kept [sampled](configuration.md#sampling) events also carry `sample_rate`. Empty values are left out. The SDK never sends `source` (its events are the server copies) or `spec_version` (the version travels in `context.wrapperLibrary`).

## ai_user_prompt_created

The user asked something. Sent for a `user` interaction unless `EmitPrompt` is false; never for tasks, for resumed runs, or for interactions an integration opens on its own.

```json
{
  "event": "ai_user_prompt_created",
  "userId": "user_42",
  "properties": {
    "conversation_id": "8f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f",
    "interaction_id": "3b9e5d0a-7c2f-4e18-9a6b-2c4d6e8f0a1b",
    "feature": "support_bot",
    "surface": "web",
    "input_method": "text",
    "attachment_count": 1,
    "attachment_types": ["image"],
    "intent": "refund_request"
  }
}
```

- The event is held until the first model call starts (or a call is recorded, or the interaction ends), so it carries that call's integration in `context.wrapperLibrary`. Its timestamp is when `StartInteraction` ran.
- `intent` is the one set before the event goes out; a later `SetIntent` lands on `ai_response_received` only.
- `attachment_types` are `image`, `audio`, `video`, `pdf` or `file`, each sent once. Never file names or content.
- `prompt_text` is `PromptText`, only with [content capture](privacy.md#content-capture) on, masked.

## ai_response_received

One per answer, sent when the interaction ends or pauses.

```json
{
  "event": "ai_response_received",
  "userId": "user_42",
  "properties": {
    "conversation_id": "8f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f",
    "interaction_id": "3b9e5d0a-7c2f-4e18-9a6b-2c4d6e8f0a1b",
    "feature": "support_bot",
    "response_status": "success",
    "trigger": "user",
    "intent": "refund_request",
    "outcome": "resolved",
    "primary_model": "gpt-4.1-mini-2025-04-14",
    "primary_provider": "openai",
    "latency_ms": 2140,
    "time_to_first_token_ms": 610,
    "llm_call_count": 2,
    "tool_call_count": 1,
    "total_input_tokens": 2310,
    "total_output_tokens": 164,
    "total_tokens": 2474,
    "total_cached_input_tokens": 1024,
    "total_cache_write_tokens": 0,
    "total_cost_usd": 0.0008792,
    "total_cost_source": "registered",
    "finish_reason": "stop",
    "usage_breakdown": [
      { "provider": "openai", "model": "gpt-4.1-mini-2025-04-14", "call_count": 2, "input_tokens": 2310, "output_tokens": 164, "total_tokens": 2474, "cached_input_tokens": 1024, "cache_write_tokens": 0, "service_tier": "standard", "error_count": 0, "cost_usd": 0.0008792, "cost_source": "registered" }
    ]
  }
}
```

| Property | Derivation |
| --- | --- |
| `response_status` | See [Status](#status). |
| `pause_reason` | Only with status `paused`: `PauseOptions.Reason` or `EndOptions.PauseReason`, default `other`. |
| `pause_count`, `total_paused_ms` | Only on the final answer of a run that paused. |
| `end_reason` | Only when the SDK ended the interaction, with status `incomplete`: `ttl_expired` or `shutdown`. Calls recorded before keep their usage. |
| `trigger` | `user` or `system`. |
| `client_disconnected` | `true` when `EndOptions.ClientDisconnected` was set or the context's `Disconnected` returned true at the end. |
| `primary_model`, `primary_provider` | The last successful call's, else the last call's. |
| `latency_ms` | From `StartInteraction` (or the latest resume) to `End` or `Pause`. |
| `time_to_first_token_ms` | From the same start to the first streamed token an integration saw, or the earliest `FirstTokenAt` of a successful timed `RecordCall`; absent without a stream. |
| `llm_call_count` | Sum of `CallCount` over recorded calls, failed ones included. |
| `tool_call_count` | Tool calls the model made, de-duplicated by tool call ID, including provider-hosted tools. |
| `finish_reason` | The last successful call's. |
| `error_type` | Only when the status is not `success`; see [Error types](#error-types). |
| `intent`, `outcome`, `confidence` | `SetIntent` or the options, `SetOutcome`, `SetConfidence`. |
| `tool_breakdown` | Only with tool breakdown on. |
| `response_text` | `EndOptions.ResponseText`, only with content capture on, masked. |
| `trace_id` | `SetTraceId` or `InteractionOptions.TraceId`, when set. |

`EndOptions.ExtraProperties` adds your own properties. Names the SDK owns are ignored, and content-named keys are dropped when their capture is off; see [privacy](privacy.md#custom-properties).

Model names: `primary_model` and `usage_breakdown.model` use canonical Claude family names (`us.anthropic.claude-haiku-4-5-20251001-v1:0` becomes `claude-haiku-4-5`); OpenAI and Gemini IDs keep their original form. Price lookup uses the original deployed ID.

A background task's answer adds its system-actor fields: `anonymousId: "ai_system"`, `trigger: "system"`, `account_id`, `on_behalf_of`, `trigger_source`, `task_name` and `parent_interaction_id`. `ai_task_started` is sent with `EmitTaskStarted`, once when a task starts and never when it resumes; its `integration` is `manual`.

## Status

`response_status` is `success`, `error`, `timeout`, `cancelled`, `blocked`, `paused` or `incomplete`, decided in this order:

1. `EndOptions.Status`, when it is one of the `ResponseStatuses` constants (any other value warns and is ignored). `RunInteractionAsync` and `RunTaskAsync` end with the status of the exception the body threw (`timeout` for a timeout, `cancelled` for cancellation, else `error`); its `error_type` is the failed call's own when a wrapped call failed with that error, else the [classified](#error-types) one, with `app_error` in place of `api_error` when nothing in the exception chain names a provider.
2. Otherwise the last recorded call decides: a failed call gives the status of its `ErrorType` (`timeout`, `cancelled`, `max_turns` / `max_budget_usd` / `length` as `incomplete`, anything else `error`), even after earlier successful calls. A failed call followed by a successful retry is a success.
3. A successful last call with `finish_reason` `length` or `max_tokens` makes the answer `incomplete` with `error_type: length`; `content_filter` makes it `error` with `error_type: content_filter`. A refusal stays `success`. After `AcceptOutput()` the latest `length` no longer counts.
4. Otherwise `success`, also for an interaction without calls.

`cancelled` always carries `error_type: cancelled` unless another was given. `paused` comes from `Pause`, and `blocked` (`BlockReason`) or `incomplete` with a cap only from `EndOptions`: no integration produces them on its own.

## Totals and usage_breakdown

Token counts follow one convention for every provider: input includes cached and cache-write tokens, cache reads are also `cached_input_tokens`, and reasoning tokens are part of output.

- `total_input_tokens`, `total_output_tokens`, `total_cached_input_tokens`, `total_cache_write_tokens` sum every recorded call; `total_tokens` is input plus output.
- `total_reasoning_tokens` sums the calls that reported reasoning tokens (a reported `0` counts); absent when none did.
- A `cancelled` answer with no recorded call has no token totals: its usage is unknown, not zero.

`usage_breakdown` groups calls by agent name, call purpose, provider, model, requested model and service tier, in order first seen. Entries carry `provider`, `model` (null when empty), `call_count`, the token sums, `error_count`, `cost_usd`, `service_tier` (`batch`, `flex`, `standard`, `fast` or `other`), and when present `agent_name`, `requested_model`, `reasoning_tokens`, `cache_write_1h_tokens`, `server_tool_call_count` and `server_tool_cost_usd`.

## Cost

A call's cost is, in order: the `CostUsd` the provider or gateway reported (OpenRouter and LiteLLM `usage.cost`, LiteLLM's `x-litellm-response-cost` header); a matching [registered price](configuration.md#pricing); or a matching default list price. With `PreferRegisteredPrices`, a matching registered price can replace a reported cost. If none is available, the call keeps its tokens without `cost_usd`. Call events and `usage_breakdown` entries pair `cost_usd` with `cost_source` (`reported`, `registered`, or `default`).

A failed call (including a cancelled call) or one with unknown usage is priced only from a reported `CostUsd`, unless a registered price replaces it on a non-cancelled call with known usage. `total_cost_usd` is sent only when at least one call was priced and every successful call was, so a partial total never understates spend. `total_cost_source` is the least certain source among the summed calls: `default`, then `registered`, then `reported`. A priced `0` is sent as `0`. Costs round half-up to 8 decimals. `Credits` follows the same rule: omitted when any successful call has no credit price.

## tool_breakdown

With `ToolBreakdown` on, `ai_response_received` adds one entry per agent, MCP server, tool and parent tool:

```json
"tool_breakdown": [
  { "mcp_server": "github", "tool_name": "search", "call_count": 2, "error_count": 1, "error_types": { "denied": 1 }, "duration_ms": 840, "measured_count": 1, "max_duration_ms": 840 },
  { "tool_name": "lookup_order", "call_count": 3 }
]
```

Built from the same de-duplicated calls as `tool_call_count`. A flat `mcp__server__tool` name becomes `mcp_server: "server"`, `tool_name: "tool"`; an explicit `ToolCall.McpServer` wins. `error_count` is present when the outcome of at least one call is known. Durations are only the ones you report in `ToolCall.DurationMs` and `ToolResult.DurationMs`; no integration measures tool execution. Names and counts only: arguments and results are never sent.

## ai_llm_response_received

Only with `EmitLlmCalls`: one per recorded call, with `provider`, `model`, the token counts, `service_tier`, `cost_usd` and `cost_source`, `response_id`, `finish_reason`, `call_index` (1-based, across pauses) and when known `agent_name`, `requested_model`, `reasoning_tokens`, `cache_write_1h_tokens`, `server_tool_*` and `error_type`. Totals belong on `ai_response_received`; do not add these to it.

With content capture for `LlmCalls` also on: `input_messages` (system prompt, history, tool results, in the OpenTelemetry GenAI `[{ role, parts }]` shape), `input_truncated`, `output_text` and `output_tool_calls`. Strings are masked; one over 32,000 code points is shortened first; a failed hook drops the whole field. A `uri` part's URL is sent without its query string and fragment. Binary content is never sent: `data:` URIs become blob parts without bytes, and tool definitions are not sent. Calls folded past `MaxCallsPerInteraction` send no content.

## Spans

With `EmitSpans`, wrapper chat calls and spans from `StartSpan` are sent as `ai_otel_span` events, and a call's `ai_llm_response_received` carries the matching `span_id`. The span `messageId` is a random GUID: RudderAnalytics for .NET has no way to set a message ID, so it cannot be the `<trace_id>-<span_id>` the other SDKs use, and ingestion-side span de-duplication by `messageId` differs from them. Span content follows `CaptureContent.Spans`; see [privacy](privacy.md#content-capture).

## Declared tool events

Turn tool calls into your own product events:

```csharp
RudderStackAI.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule>
{
    ["save_memory"] = "memory_captured",
    ["create_ticket"] = new ToolEventRule("ticket_created")
    {
        Properties = (args, result) => new Dictionary<string, object?> { ["priority"] = (args as IDictionary<string, object?>)?["priority"] },
        When = (args, result) => result is not null,
    },
});
```

Each call of `create_ticket` then sends one `ticket_created` with your properties plus `conversation_id`, `interaction_id`, `trigger`, `tool_name`, `tool_call_id` (absent without a provider ID), `tool_status` (`success`, `error`, `unknown` or `denied`), `tool_duration_ms` (only when reported), `agent_name` when known, and `result_size_bytes` of an observed result. The SDK's properties win over yours.

- Sent once per de-duplicated tool call, as soon as its outcome or output is known; otherwise at the end of the interaction with `tool_status: "unknown"`. Tools without a rule send nothing.
- Arguments and results go to your delegates and are measured; they are sent only if `Properties` returns them, and then unmasked. Pass free text through [`MaskText`](privacy.md#masking) first.
- A `When` that returns false or throws skips the event. A `Properties` that throws, or whose output exceeds the properties budget, sends the event without your properties. A throw also reports `ErrorKind.UserCallback`.
- Event names starting with `ai_` or `mcp_` are rejected by `Configure`.
- Outside an interaction each call is its own answer, so the result in the next request never reaches the rule: the event goes out with `tool_status: "unknown"` and a null `result`. Run the tool loop inside one interaction when a rule needs results.

## ai_interaction_classified

Sent after the configured [classifier](configuration.md#classifier-and-evaluator) runs, or by `TrackClassification` for a classification your own pipeline made, for any interaction ID, including finished ones.

```json
{
  "event": "ai_interaction_classified",
  "properties": {
    "conversation_id": "8f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f",
    "interaction_id": "3b9e5d0a-7c2f-4e18-9a6b-2c4d6e8f0a1b",
    "trigger": "user",
    "intent": "refund_request",
    "outcome": "resolved",
    "classifier": "custom",
    "classifier_duration_ms": 640
  }
}
```

`classifier` is `custom` for your callback, `model` or `custom` from `TrackClassification`. `intent_summary` is masked, cut to one sentence of at most 25 words and 280 characters, and withheld when it still matches a sensitive pattern; it is withheld when `CaptureContent.IntentSummary` is false. `TrackClassification` needs the interaction ID, a conversation ID (or the context's), a non-empty `Intent` and a non-null `Outcome`, or it drops the event with a warning. Labels follow the configured `Intents` and `Outcomes`. `classifier_cost_usd` is never added to the interaction's totals. `classifier_cost_source` is `registered` or `default` for a model estimate, and `reported` for a cost supplied to `TrackClassification`.

## ai_interaction_scored

One event per score, from your evaluator after a successful answer or from `TrackScore` for a score from elsewhere (a human review, an offline judge).

```json
{
  "event": "ai_interaction_scored",
  "properties": {
    "conversation_id": "8f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f",
    "interaction_id": "3b9e5d0a-7c2f-4e18-9a6b-2c4d6e8f0a1b",
    "trigger": "user",
    "evaluation_name": "groundedness",
    "score_value": 0.82,
    "score_label": "pass",
    "evaluator": "model",
    "sampled": true
  }
}
```

`EvaluationName`, `Evaluator` (`model`, `code` or `human`) and at least one of a finite `ScoreValue` and a non-empty `ScoreLabel` are required; otherwise the score is dropped with a warning. `explanation` is sent only with the `ScoreExplanation` capture on, masked and capped at 280 characters.

## ai_user_action and ai_limit_reached

`TrackAction` sends `ai_user_action`, typically from a feedback endpoint:

```json
{
  "event": "ai_user_action",
  "userId": "user_42",
  "properties": {
    "conversation_id": "8f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f",
    "interaction_id": "3b9e5d0a-7c2f-4e18-9a6b-2c4d6e8f0a1b",
    "action_type": "feedback_given",
    "action_details": { "feedback_type": "thumbs", "feedback_value": 1 }
  }
}
```

- `ActionType` is one of the `ActionTypes` constants; another value is sent with a warning. `exported` uses `action_details.destination`, a snake_case label of 1 to 64 ASCII characters.
- `feedback_type`, `feedback_text`, `card_kind` and `target_type` are dropped with a warning when not strings. `feedback_text` is sent only with `FeedbackText` capture on, masked.
- Send `feedback_retracted` with the same `feedback_type` when a user takes feedback back: the latest event per `interaction_id` is the final state.
- The interaction ID and a conversation ID (or the context's) are required; without them the event is dropped with a warning. `ServerFeedback = false` turns `TrackAction` off when the browser sends its own copy (`source: "client"`).

`TrackLimitReached` sends `ai_limit_reached` when a user or account hits a limit your app enforces (`LimitType`, `Feature`). Provider rate limits are not this event: they are `error_type: rate_limit` on the answer.

## Error types

`error_type` on `ai_response_received` and `ai_llm_response_received`:

| Value | From |
| --- | --- |
| `rate_limit` | HTTP 429, the `insufficient_quota` and `rate_limit_exceeded` codes. |
| `timeout` | HTTP 408 and 504, a deadline, a network timeout. |
| `cancelled` | A cancelled token, a stream closed before it finished. |
| `auth_error` | HTTP 401 and 403. |
| `invalid_request` | HTTP 400 and 422. |
| `context_limit` | Context-overflow codes and messages, such as `context_length_exceeded`. |
| `connection_error` | A network error without a response. |
| `api_error` | Anything else from a provider, including 5xx and error events inside a stream. |
| `app_error` | The turn failed in your code with no model call failing. |
| `length`, `content_filter` | Derived from the last call's `finish_reason`. |
| `max_turns`, `max_budget_usd`, others | Only when you pass them in `EndOptions.ErrorType` or `LlmCall.ErrorType`. |

`RudderStackAI.ClassifyError(exception)` applies the mapping to any exception. It reads `HttpRequestException.StatusCode` and `System.ClientModel.ClientResultException.Status` with the provider's error body, walks inner exceptions, retry wrappers' last attempts and aggregate members (at most 100 errors), then cancellation and network errors. Exception types from other libraries are matched by name, so an unrelated `ValidationException` is read as `invalid_request`. A delegate or `Type` in captured content is left out silently, without an `OnError` notification.

## context.wrapperLibrary

`context.wrapperLibrary` sits beside the `context.library` RudderAnalytics sets. Each layer adds only itself and nests an existing one; the SDK never writes `library`.

```json
{
  "wrapperLibrary": { "name": "ai-sdk-dotnet", "version": "x.y.z", "specVersion": "0.4.0", "integration": "openai" }
}
```

`integration` is the one that started or recorded the interaction's first model call (`openai`, `microsoft-extensions-ai`), or `manual` for manual recording, `TrackAction`, `TrackScore` and interactions without calls. If your own message `Context` has a `wrapperLibrary`, it is nested inside the SDK's as `wrapperLibrary.wrapperLibrary`. Other keys of your context are sent as they are. An outer `wrapperLibrary` too large for the message is dropped last, before the event itself.

## MCP server events

`RudderStack.AI.ModelContextProtocol` emits these with `context.wrapperLibrary.integration = "mcp"`, independently of AI interactions:

| Event | Trigger |
| --- | --- |
| `mcp_client_seen` | Successful initialization or eligible request, deduplicated by window |
| `mcp_tool_called` | Tool completion, error or cancellation |
| `mcp_resource_read`, `mcp_prompt_used` | Resource read or prompt retrieval |
| `mcp_elicitation_completed` | Elicitation answer, failure or cancellation; opt-in `requested_fields` ([elicitation](integrations.md#elicitation)) |
| `mcp_feedback_submitted` | Valid call to the injected feedback tool |
| `mcp_capability_requested` | Valid call to the deprecated missing-capability tool |
| Customer-named declared event | A registered tool's event rule applies |
| `mcp_event_subscription_changed`, `mcp_event_delivered` | Experimental subscription and webhook delivery helpers |

Fields include request identity, sanitized client details, server and session IDs, status and timing. Tool arguments and results are never automatically sent. See [MCP integration options](integrations.md#mcp-servers) for content capture, joins and limits.

## Verify a capture

Save the events your app sends as UTF-8 JSONL: one analytics message per line, including `event`, `properties`, identity and `context`. The checker reads track messages and ignores other message types. It uses the schemas shipped with the tool.

With the .NET 10 SDK, run without installing a tool:

```sh
dnx RudderStack.AI.Check check events.jsonl
dnx RudderStack.AI.Check check events.jsonl --expect-legacy chatTurnCompleted --expect-joins
dnx RudderStack.AI.Check what-changes before.jsonl after.jsonl
```

The equivalent entry point is:

```sh
dotnet tool exec RudderStack.AI.Check check events.jsonl
```

`check` exits 0 for `RESULT: PASS`, 1 for a failed check, and 2 for bad arguments or an unreadable capture or schema. It checks the same event rules and prints the same report as the Node.js, Go and Python event checkers. `--expect-joins` makes missing browser/server copies fail; without it, gaps are notes. Repeat list flags once per value. For the full flag list:

```sh
dnx RudderStack.AI.Check -- --help
```

`what-changes` compares captures with the switch off and on. It ignores envelope timestamps, compares run-dependent IDs and timings by type, and redacts identities, emails, traits and timestamps from examples. OTLP payloads are omitted. Review the remaining fields before sharing the output.

For automated stdout comparisons, put `--verbosity quiet` before `--` to silence the SDK's package-resolution messages:

```sh
dnx RudderStack.AI.Check --verbosity quiet -- check events.jsonl
```

On .NET 8/9 SDKs, install the same package as a local tool in your app's directory (create the manifest once):

```sh
dotnet new tool-manifest
dotnet tool install --local RudderStack.AI.Check --version 0.21.1 # x-release-please-version
dotnet tool run rudderstack-ai-check -- check events.jsonl
dotnet tool run rudderstack-ai-check -- what-changes before.jsonl after.jsonl
```

The tool targets .NET 8 and rolls forward to newer runtimes. `--spec` and `--client-schema` accept schema overrides; the checker supports the same draft 2020-12 keywords as the Node.js checker and rejects unsupported keywords with exit 2. Go and Python accept additional override keywords. Override patterns use .NET regular expressions, so Unicode and regex syntax can differ from the other engines; the bundled schemas use shared ASCII patterns. Overrides with unusual `$id` forms or noncanonical JSON Pointer tokens may be rejected, and a schema whose `$ref` cycles without consuming input exits abnormally, as in the other checkers. Invalid `--capture-policy` JSON reports a generic message rather than Node's parser wording.
