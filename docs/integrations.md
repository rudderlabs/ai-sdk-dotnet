# Integrations

- [OpenAI](#openai)
- [Microsoft.Extensions.AI](#microsoftextensionsai)
- [MCP servers](#mcp-servers)
- [Manual recording](#manual-recording)
- [Deduplication](#deduplication)
- [Compatibility](#compatibility)
- [Platform limits](#platform-limits)

An integration records each model call (provider, model, tokens, timing, finish reason, tool calls and results, errors) into the current interaction. It never changes the request or the response your code sees, apart from the OpenAI `stream_options` injection below. Wrap the turn in `RunInteractionAsync` so the calls of one turn become one answer.

## OpenAI

Package `RudderStack.AI.OpenAI`. `AddRudderStack` adds a pipeline policy to any `System.ClientModel` client options:

```csharp
var options = new OpenAIClientOptions { Endpoint = new Uri("https://openrouter.ai/api/v1") }
    .AddRudderStack(new RudderStackOpenAIOptions(Provider: "openrouter"));
var chat = new ChatClient("openrouter/auto", new ApiKeyCredential(key), options);
```

`RudderStackOpenAIOptions(Provider, Analytics, CallPurpose, FallbackUsed, Byok, StreamUsage)`; every argument is optional.

- Tracked: POST requests whose path ends in `/chat/completions` or `/responses`. Everything else passes through. Non-streamed Responses with `background: true` are not tracked.
- The policy sits at the per-call position, so one SDK method is one call and a successful retry is not counted. Applying `AddRudderStack` twice still tracks each call once.
- `Provider` defaults to `openai`. A `*.openai.azure.com` host means `azure.ai.openai`, priced through `AzureDeploymentModels`. Set `Provider` for `openrouter`, `litellm` or another OpenAI-compatible endpoint. A reported `usage.cost` or `x-litellm-*` header wins unless the [registered-price override](configuration.md#pricing) applies.
- Streaming: the response stream is wrapped and the call is recorded when it ends. Stopping early or a cancelled token before the terminal event records `cancelled` (tokens seen are kept, unpriced); a deadline records `timeout`; a provider or read error records the mapped error with the tokens seen. A Responses stream without a terminal event is `api_error`; a Chat Completions stream that ends without `[DONE]` is not. If the interaction ends while a stream is open, the call is `cancelled` unless the terminal event was already seen.
- Streamed Chat Completions need `stream_options.include_usage` for token counts. By default the policy adds it unless you already set it to true (a `false` is replaced by `true`), removes the usage-only chunk it caused from what your code reads, and resends once without it only when the endpoint rejects the parameter with a 400 or 422 that names it or carries no error code. The rejection is remembered per host only when it named the parameter and the resend succeeded. `StreamUsage = true` always injects and never resends; set `StreamUsage = false` to never inject (a `false` in your own body does not opt out).
- Convenience streaming of the OpenAI .NET client (`CompleteChatStreamingAsync`) normally sets `include_usage` itself. On OpenAI 2.1.0, reusing `ChatCompletionOptions` after `CompleteChatAsync` omits it, so the policy injects it and hides the usage-only chunk as above.
- The OpenAI .NET client ignores an SSE `error` event: your code sees a normal end. The SDK records the call as failed.
- Azure OpenAI: `Azure.AI.OpenAI` 2.1.0, the latest stable release, is built against OpenAI 2.1.0 and fails at runtime (`MissingMethodException`) with OpenAI 2.6 or later. Keep OpenAI at 2.1.0 with it, as the [example](../examples/AzureOpenAI) does, or use a newer `Azure.AI.OpenAI` beta.
- A stream created outside an interaction and first read inside one belongs to the interaction current at the first read.
- Tool calls come from `tool_calls` of every choice and Responses `*_call` items (`mcp_call` with its server). Results are matched from the next request by ID. OpenAI reports no tool error flag, so the status stays `unknown`, except a Responses output with `successful: false`, which is `api_error`. Server tools are counted by kind. A request that forces one named function marks its response tool call as a structured-output candidate: with no result and no event rule it is not counted at the end.
- A `refusal` finish reason stays a `success`.

## Microsoft.Extensions.AI

Package `RudderStack.AI.Extensions.AI`. `UseRudderStack` wraps an `IChatClient`. Add it after `UseFunctionInvocation()`, so it sits next to the provider and sees every model call of the tool loop:

```csharp
IChatClient client = inner.AsBuilder().UseFunctionInvocation().UseRudderStack().Build();
```

Placed outside `UseFunctionInvocation()`, the whole tool loop is one call, and a wrapped client called from a tool runs untracked. Options are `Provider`, `Analytics`, `CallPurpose`, `FallbackUsed` and `Byok`.

To label each answer with a model, pass `ClassifierOptions.FromChatClient(client, "model-name", intents: [...])` as `AIOptions.Classifier`. The classifier call is never tracked.

- Provider is the option, else the client's `ChatClientMetadata.ProviderName`, normalised. Model is the response's `ModelId`, else `ChatOptions.ModelId`, else the metadata default; `requested_model` is `ChatOptions.ModelId`.
- Usage comes from `UsageDetails`. Cached input tokens are a subset of input and reasoning tokens a subset of output; neither is added again. Without usage the call is unpriced and has no `cost_usd`.
- `finish_reason` maps `stop`, `length`, `tool_calls` and `content_filter`. `ContentFilter` fails the answer with `error_type: content_filter`; `Length` leaves it `incomplete`.
- Tool calls come from `FunctionCallContent` in the response, results from `FunctionResultContent` in the next request, matched by `CallId`. `ChatToolMode.RequireSpecific(name)` marks matching calls as structured-output candidates.
- Streaming wraps the update stream, takes time to first token from the first update and aggregates at the end. Endings follow the OpenAI rules above. Cancellation of the request token is `cancelled`.
- Do not stack `UseRudderStack` over a client that already has `AddRudderStack` on its options: both would record the call.

### Limits of the `IChatClient` path

The shared `openai.chat` conformance cases run through the OpenAI client's `AsIChatClient()` and `UseRudderStack()`. The cases that cannot pass are listed with the field and the reason in [`meai-limits.json`](../tests/RudderStack.AI.Extensions.AI.Tests/meai-limits.json); the test fails when a listed case starts to pass.

| Case | Field | Reason |
| --- | --- | --- |
| `openai_chat_stream_usage_param_rejected` | `stream_options` | The OpenAI wrapper retries a rejected `stream_options.include_usage` without it. The Microsoft.Extensions.AI OpenAI adapter always sends it and has no retry, so the 400 reaches the app. |
| `gateway_litellm_proxy_headers` | `cost_usd` | `IChatClient` does not expose response headers, so the cost and served model a gateway reports in `x-litellm-*` headers are lost (`usage.cost` in the body is read). |
| `gateway_litellm_proxy_stream_usage_cost` | `model` | The served model and its provider come from the `x-litellm-model-name` header, which `IChatClient` does not expose (`usage.cost` is read from the raw chunk). |
| `openai_custom_tool_streamed_args` | `tool_call` | The OpenAI .NET client throws on a custom (non-function) tool call, so the response never reaches the middleware. |
| `openai_chat_stream_tool_no_id_wrapped_twice` | `tool_call_id` | A streamed tool call without an ID makes the adapter throw (`FunctionCallContent` needs a call ID). |
| `per_call_content_openai_chat_stream_error_partial_arguments` | `input_messages` | The adapter parses streamed tool arguments itself, so a cut-off (invalid JSON) argument string reaches the middleware as no arguments. |

Raw SSE `error` events, refusals and tool calls from additional choices are read from the raw OpenAI chunks and recorded.

## MCP servers

Package `RudderStack.AI.ModelContextProtocol` tracks servers built with the official `ModelContextProtocol` C# SDK. It requires the ASP.NET Core shared framework, works over stdio and Streamable HTTP, and makes no LLM calls or AI interactions.

```csharp
using RudderStack.AI.ModelContextProtocol;

builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithTools<GatewayTools>()
    .WithRudderStack(o =>
    {
        o.IdentifyAsync = (request, ct) => ValueTask.FromResult<McpIdentity?>(new()
        {
            UserId = request.User?.FindFirst("sub")?.Value,
            AccountId = request.User?.FindFirst("account_id")?.Value,
        });
    });
app.MapMcp("/mcp");
```

Configure the analytics client with `RudderStackAI.Configure`. Call `ShutdownAsync` after requests drain. A second `WithRudderStack` replaces options and preserves one tracking pipeline. Application handlers and filters keep their order.

If `IdentifyAsync` leaves `OAuthClientId` null, the SDK uses the request principal's `client_id` claim. If it returns an empty or whitespace-only ID, the SDK omits `oauth_client_id` from events and treats the ID as absent for inactivity sessions, without falling back to the claim.

Successful initialization emits `mcp_client_seen`, deduplicated for 24 hours by default. Calls emit `mcp_tool_called`, `mcp_resource_read` and `mcp_prompt_used`; elicitation emits `mcp_elicitation_completed`. Identity is resolved once per request from its verified claims. Client details prefer initialize and request metadata, then session state, `ResolveClient`, remembered initialization, `ClientInfoFallback` and the HTTP User-Agent allowlist. Raw User-Agent headers are never emitted. Request `_meta` supplies interaction and trace joins. `mcp_session_id` comes from the first of these that applies, and `mcp_session_id_source` names it:

1. `transport`: the ID the transport issued.
2. `client_header`: the `Mcp-Session-Id` header, when it is a nonzero UUID or 32 hex digits. Any other non-blank header sends no `mcp_session_id`.
3. `client_conversation`: for a request with neither, the client's own conversation ID from `params._meta` (table below), sent as `sha256:` plus the first 16 hex digits of the SHA-256 of `<key>:<value>`. The raw value is never sent. It must be a string of 1 to 128 printable ASCII characters after trimming; for `sessionId` and `vscode.conversationId` it must be a UUID (lowercased; 32 bare hex digits do not count). A key from another client, or a value that fails, is ignored.
4. `inactivity`: a UUID the SDK mints per server name, client name (from any source), OAuth client ID, user ID (else anonymous ID) and account ID; a blank value counts as absent. A request 30 minutes or more after the key's latest one starts a new ID. This needs a user ID, anonymous ID or OAuth client ID; without one there is no `mcp_session_id`. Requests with a session or a conversation ID neither use nor extend the window.

| Client (`client_name`, any ASCII case) | `_meta` key |
| --- | --- |
| `openai-mcp` | `openai/session` |
| `codex-mcp-client` | `sessionId` |
| `Visual Studio Code`, `Visual Studio Code - Insiders` | `vscode.conversationId` |
| `claude-code`, `Anthropic/ClaudeAI` | `com.anthropic/session` |
| `Cursor`, `cursor-vscode` | `gen_ai.conversation.id` |

Claude Code 2.1.335 sends no conversation key, so its calls get `inactivity` sessions. VS Code sends a UUID only for local chats. An `inactivity` session lives in one process: behind several replicas without sticky routing, or after a restart, one conversation can carry several `mcp_session_id`s, just as each process reports its own `mcp_client_seen`. A `client_conversation` ID is the same hash everywhere and does not split. `call_index`, `ms_since_previous_call` and `retry_count` count within the raw session, else the caller's valid `interaction_id`, else the derived session; with none of them they are left out. `mcp_event_subscription_changed` and `mcp_event_delivered` carry the session ID your code passes and no source ([fixture](../spec/fixtures/mcp-derived-session-v0.1.json)).

Tool arguments, results, resource contents, prompt text and elicitation answers are never automatically captured; with `ResolveToolName`, only the name your callback returns is sent. `CaptureContent` enables masked, capped `call_reason`, feedback text and final error messages. `true` or `Default = true` also sends an elicitation's `requested_fields` ([Elicitation](#elicitation)). Content and declared-event properties wait for transport acceptance, with a ten-second bound; acceptance does not prove client receipt. Tracking uses the core sampling, size budgets, error reporter and shutdown flush.

Opt-in options:

- `RequestContext = new() { Enabled = true, Intents = ["lookup"] }` adds optional `request_context` to copied tool schemas and strips it before invocation. A native argument with that name is preserved.
- `ResolveToolName = (tool, arguments) => arguments["tool"]?.GetValue<string>()` names the real tool behind a registered run tool; it is sent as `resolved_tool_name` on `mcp_tool_called`, while `tool_name` stays the registered tool. It runs once per call with a copy of the call's arguments as the client sent them, without the injected `request_context`, and never for unregistered tools or the injected tools. Names outside `[A-Za-z0-9_./-]{1,128}` or that masking would change are sent as `unknown`; null, empty or a throwing callback sends nothing ([fixture](../spec/fixtures/mcp-resolved-tool-name-v0.1.json)).
- `FeedbackRequests = new() { Capabilities = ["bulk_export"] }` adds `submit_feedback`, emitting `mcp_feedback_submitted`. A server's native tool wins. Invalid feedback is refused without an event. The deprecated `CapabilityRequests` adds `request_capability` instead; the two options cannot coexist. The package answers these tools in its incoming message filter, so request filters, authorization filters included, never run for them: require authentication on the MCP endpoint itself, for example `app.MapMcp("/mcp").RequireAuthorization()`.
- `EventRules = new Dictionary<string, ToolEventRule> { ["create_record"] = new("record_created") }` declares an event. `When` and `Properties` receive original arguments and the structured result, otherwise parsed text. Use `When` to exclude successful no-op writes. SDK-owned properties cannot be overridden.
- `McpEvents = true` enables the draft `TrackMcpEventSubscription` and `WrapMcpEventSender` helpers for your subscription handler and webhook sender. They record identities, IDs, names, timings, statuses and sizes, never payloads. They do not track resource subscriptions.

Use `server.ElicitWithRudderStackAsync(parameters, ct)` to include elicitation that the C# SDK rejects locally before sending. See the runnable [.NET 10 gateway](../examples/McpGateway).

### Elicitation

With `CaptureContent = true` (or `Default = true` in a `CaptureContentPolicy`; the per-kind keys do not turn it on), `mcp_elicitation_completed` carries `requested_fields`: the top-level property names of the elicitation's `RequestedSchema`, sorted by Unicode code point, each cut to 64 characters, deduplicated, at most 100. The server builds this schema at call time, so a name the built-in masking rules would change, whole or cut, is left out (only the built-in rules, with `Redact = false` too; [fixture](../spec/fixtures/mcp-requested-fields-v0.1.json)). The question, values, defaults, titles, descriptions and enum options are never sent. `requested_fields` is absent for a URL-mode elicitation, when no name is left, when capture is off by the time the elicitation completes, and for a 2026-07-28 retry this process has no pending elicitation for (another process, or over an hour later). Names come from the final question accepted by the transport, after outgoing filters, and are withheld for an hour after the SDK drops pending 2026-07-28 questions to stay within its memory limit. Overlapping calls that wait under one match key (the same tool without `requestState`, or the same `requestState`, from callers that resolve to the same identity or to none, in one session or none) can't tell their retries apart: a retry can carry the other call's `request_id`, and `requested_fields` is left out for them and for calls under that key until an hour passes with no new question under it. A retry another process asked, or one over an hour after its question, can still take a later call's entry under that key, names included. A unique `requestState` per call avoids this.

## Manual recording

Any other client is recorded by hand on the interaction:

```csharp
await RudderStackAI.RunInteractionAsync(new InteractionOptions { UserId = user.Id }, async interaction =>
{
    var reply = await myClient.CompleteAsync(prompt);
    interaction.RecordCall(new LlmCall
    {
        Provider = "anthropic", Model = reply.Model,
        InputTokens = reply.Usage.Input, OutputTokens = reply.Usage.Output, FinishReason = reply.StopReason,
    });
    interaction.RecordToolCall(new ToolCall { Id = "toolu_1", Name = "lookup_order" });
    interaction.RecordToolResult(new ToolResult { Id = "toolu_1", Result = order });
});
```

Follow the token convention in [events](events.md#totals-and-usage_breakdown). `LlmCall` also takes cache, service tier, server tool, timing, error and content fields (`InputMessages`, `OutputText`, `OutputToolCalls`). `RecordCall` returns false when the call was ignored: a repeated provider response ID, or the interaction already ended. These events carry `integration: manual`.

## Deduplication

A call reported twice, for example by a wrapper and by your own `RecordCall`, is ignored when it repeats a provider response ID. A repeat without a response ID counts again. Tool calls are de-duplicated by tool call ID; a repeat without one, or past `MaxCallsPerInteraction`, counts again. After a [pause](configuration.md#pauses-and-resumes), tool calls are still counted once by tool call ID, and model calls by response ID.

## Compatibility

- Target framework: net8.0. The packages run on later runtimes.
- `RudderAnalytics`: a range from 2.0.3, the tested floor, up to but not including 3.0.0. CI also tests 2.0.4. It is the only client the SDK drives, through the `IRudderAnalyticsClient` interface. A client that cannot do what the SDK asks reports `ErrorKind.ClientOutdated`.
- `RudderStack.AI.OpenAI` and `RudderStack.AI.Extensions.AI` depend on `RudderStack.AI` at exactly their own version, and on the provider package as a range with a tested floor: `OpenAI` from 2.1.0 up to but not including 3.0.0, `Microsoft.Extensions.AI` from 10.3.0 up to but not including 12.0.0. CI runs the tests against the floor and the newest tested version of each range (OpenAI 2.15.0, Microsoft.Extensions.AI 11.1.0).
- `RudderStack.AI.ModelContextProtocol` depends on core at exactly its own version and `ModelContextProtocol` from 2.0.0 up to but not including 3.0.0. CI also tests 2.4.1. Version 1.x bypasses outgoing filters for server requests, so native elicitation requires 2.x. The package requires the ASP.NET Core shared framework, including for stdio.
- The SDK is not trim or Native AOT compatible: captured values are serialized with reflection-based `System.Text.Json`.

## Platform limits

Every difference from the Node.js, Python and Go SDKs, with its reason.

| Difference | Reason |
| --- | --- |
| A span's `messageId` is a random GUID. | RudderAnalytics 2.0.3 for .NET has no way to set a message ID. |
| A full RudderAnalytics queue is not reported. | The client flushes instead of refusing when its queue is full, so the SDK cannot see it. Go has the same limit. |
| Options are typed: no string-to-boolean coercion, no unknown keys. | `CaptureContent` holds booleans and policies; invalid objects do not compile. |
| The `ProcessExit` flush is best effort. | The runtime bounds exit handlers and the client may already be disposed. Use `ShutdownAsync`. |
| Captured POCOs are converted with `System.Text.Json`. | Newtonsoft attributes such as `[JsonIgnore]` are ignored and public fields are dropped. A cyclic reference is left out and the other properties are kept. No polymorphism discriminator is written. |
| `long` values above 2^53 are kept as numbers; an unspecified `DateTime` is read as UTC. | JSON numbers have no integer type; `DateTimeKind.Unspecified` carries no zone. |
| Serializer descriptors for .NET are not defined. | The shared spec has none for .NET yet; the serializer-capture conformance cases are skipped. |
| Anthropic, Google Gen AI and Bedrock have no direct wrapper. | Not supported yet; use an `IChatClient` adapter (see the `AnthropicViaIChatClient` example) or [manual recording](#manual-recording). The conformance cases for these providers are skipped. |
| No LangChain, OpenAI Agents, Claude Agent SDK or Vercel AI SDK integrations; no framework span integrations. | No integration package exists for them (Vercel is Node.js only). The matching conformance cases are skipped. |
| No OpenTelemetry exporter. | Not supported yet. The SDK sends wrapper chat spans and manual spans (`EmitSpans`, `StartSpan`) only. The tracing, span-dedup and `spans` conformance cases are skipped. |
| MCP requests rejected before message filters run are not tracked. | Authentication, session and built-in metadata validation can reject a request before the package sees it. |
| MCP low-level list handlers may run after the triggering request has finished. | Read the caller from `RequestContext.User` rather than `IHttpContextAccessor`. |
| Malformed JSON-RPC IDs are not tracked. | The C# SDK deserializer accepts strings and Int64 IDs; fractional, overflowing and other-shaped IDs are rejected before filters. |
| The `inactivity` session map holds 10,000 entries per process; the oldest go first. | It sits beside the `mcp_client_seen` window map; an evicted key starts a new ID on its next request. |
| A 2026-07-28 request that waits for input and is answered 30 minutes or more later starts a new `inactivity` session. | The retry carries the new `mcp_session_id` and takes the next `call_index` in it, with no `retry_count`. |
| An `inactivity` session can split at the 30-minute edge when `IdentifyAsync` calls finish out of order. Each request gets its session when its `IdentifyAsync` completes, by its arrival time: one that arrives 30 minutes or more after the latest arrival already assigned for the same client and identity starts a new session, even if an earlier request whose `IdentifyAsync` is still running would have closed the gap. That earlier request then joins the current session for that client and identity. | Assigning sessions in arrival order would hold later requests' events behind a slow `IdentifyAsync`. |
| Stdio has no HTTP headers or HTTP claims. | Supply identity and client resolvers for stdio. User-Agent and client session-header fallback apply only to HTTP requests. |
| `IChatClient` limits. | See the [table above](#limits-of-the-ichatclient-path). |
| Three OpenAI-ecosystem exception types are not classified: Agents turn-limit, parse-helper length and content-filter errors. | .NET has no equivalent exceptions. Go skips them too. |
| Third-party exception types are matched by name. | There is no shared provider error base type across .NET libraries. |
| Time-bounded masking reads the SDK clock. | A clock that advances 100 ms or more per read times out every mask. This matters only when you replace the SDK clock in tests. |
| `End` racing `Pause` from another thread keeps whichever the interaction accepts first. | Same guard as the Node.js SDK; unusual in practice. |
