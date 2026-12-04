# Integrations

- [OpenAI](#openai)
- [Microsoft.Extensions.AI](#microsoftextensionsai)
- [Manual recording](#manual-recording)
- [Deduplication](#deduplication)
- [Compatibility](#compatibility)
- [Platform limits](#platform-limits)

An integration records each model call (provider, model, tokens, timing, finish reason, tool calls and results, errors) into the current interaction. It never changes the request or the response your code sees, apart from the OpenAI `stream_options` injection below. Wrap the turn in `RunInteractionAsync` so the calls of one turn become one answer.

## OpenAI

Package `RudderStack.AI.OpenAI`. `AddRudderStack` adds a pipeline policy to any `System.ClientModel` client options:

```csharp
var options = new OpenAIClientOptions().AddRudderStack(new RudderStackOpenAIOptions(Provider: "openrouter"));
var chat = new ChatClient("gpt-4.1-mini", new ApiKeyCredential(key), options);
```

`RudderStackOpenAIOptions(Provider, Analytics, CallPurpose, FallbackUsed, Byok, StreamUsage)`; every argument is optional.

- Tracked: POST requests whose path ends in `/chat/completions` or `/responses`. Everything else passes through. Non-streamed Responses with `background: true` are not tracked.
- The policy sits at the per-call position, so one SDK method is one call and a successful retry is not counted. Applying `AddRudderStack` twice still tracks each call once.
- `Provider` defaults to `openai`. A `*.openai.azure.com` host means `azure.ai.openai`, priced through `AzureDeploymentModels`. Set `Provider` for `openrouter`, `litellm` or another OpenAI-compatible endpoint. A reported `usage.cost` or `x-litellm-*` header wins over registered prices.
- Streaming: the response stream is wrapped and the call is recorded when it ends. Stopping early or a cancelled token before the terminal event records `cancelled` (tokens seen are kept, unpriced); a deadline records `timeout`; a provider or read error records the mapped error with the tokens seen. A Responses stream without a terminal event is `api_error`; a Chat Completions stream that ends without `[DONE]` is not. If the interaction ends while a stream is open, the call is `cancelled` unless the terminal event was already seen.
- Streamed Chat Completions need `stream_options.include_usage` for token counts. By default the policy adds it unless you set it, removes the usage-only chunk it caused from what your code reads, and resends once without it only when the endpoint rejects the parameter with a 400 or 422 that names it or carries no error code. The rejection is remembered per host. `StreamUsage = true` always injects and never resends; `false` never injects.
- A stream created outside an interaction and first read inside one belongs to the interaction current at the first read.
- Tool calls come from `tool_calls` of every choice and Responses `*_call` items (`mcp_call` with its server). Results are matched from the next request by ID. OpenAI reports no tool error flag, so the status stays `unknown`, except a Responses output with `successful: false`, which is `api_error`. Server tools are counted by kind. A request that forces one named function marks its response tool call as a structured-output candidate: with no result and no event rule it is not counted at the end.
- A `refusal` finish reason stays a `success`.

## Microsoft.Extensions.AI

Package `RudderStack.AI.Extensions.AI`. `UseRudderStack` wraps an `IChatClient`. Add it after `UseFunctionInvocation()`, so it sits next to the provider and sees every model call of the tool loop:

```csharp
IChatClient client = inner.AsBuilder().UseFunctionInvocation().UseRudderStack().Build();
```

Placed before `UseFunctionInvocation()`, it records one call for the whole loop. Options are `Provider`, `Analytics`, `CallPurpose`, `FallbackUsed` and `Byok`.

- Provider is the option, else the client's `ChatClientMetadata.ProviderName`, normalised. Model is the response's `ModelId`, else `ChatOptions.ModelId`, else the metadata default; `requested_model` is `ChatOptions.ModelId`.
- Usage comes from `UsageDetails`. Cached input tokens are a subset of input and reasoning tokens a subset of output; neither is added again. Without usage the call is unpriced and has no `cost_usd`.
- `finish_reason` maps `stop`, `length`, `tool_calls` and `content_filter`. `ContentFilter` fails the answer with `error_type: content_filter`; `Length` leaves it `incomplete`.
- Tool calls come from `FunctionCallContent` in the response, results from `FunctionResultContent` in the next request, matched by `CallId`. `ChatToolMode.RequireSpecific(name)` marks matching calls as structured-output candidates.
- Streaming wraps the update stream, takes time to first token from the first update and aggregates at the end. Endings follow the OpenAI rules above. Cancellation of the request token is `cancelled`.
- Do not stack `UseRudderStack` over a client that already has `AddRudderStack` on its options: both would record the call.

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

A call reported twice, for example by a wrapper and by your own `RecordCall`, is ignored when it repeats a provider response ID. A repeat without a response ID counts again. Tool calls are de-duplicated by tool call ID; a repeat without one, or past `MaxCallsPerInteraction`, counts again. After a [pause](configuration.md#pauses-and-resumes), counting is exactly once only when both reports carry the same response ID.

## Compatibility

- Target framework: net8.0. The packages run on later runtimes.
- `RudderAnalytics`: a range from 2.0.3, the tested floor, up to but not including 3.0.0. It is the only client the SDK drives, through the `IRudderAnalyticsClient` interface. A client that cannot do what the SDK asks reports `ErrorKind.ClientOutdated`.
- `RudderStack.AI.OpenAI` and `RudderStack.AI.Extensions.AI` depend on `RudderStack.AI` at exactly their own version, and on the provider package (`OpenAI`, `Microsoft.Extensions.AI.Abstractions`) as a range with a tested floor. CI runs the tests against the floor and the newest tested version of each range.
- The SDK is not trim or Native AOT compatible: captured values are serialized with reflection-based `System.Text.Json`.

## Platform limits

Every difference from the Node.js, Python and Go SDKs is a limit of the .NET platform or of a dependency, listed with its reason.

| Difference | Reason |
| --- | --- |
| A span's `messageId` is a random GUID. | RudderAnalytics 2.0.3 for .NET has no way to set a message ID. |
| A full RudderAnalytics queue is not reported. | The client flushes instead of refusing when its queue is full, so the SDK cannot see it. Go has the same limit. |
| Options are typed: no string-to-boolean coercion, no unknown keys. | `CaptureContent` holds booleans and policies; invalid objects do not compile. |
| The `ProcessExit` flush is best effort. | The runtime bounds exit handlers and the client may already be disposed. Use `ShutdownAsync`. |
| Captured POCOs are converted with `System.Text.Json`. | Newtonsoft attributes such as `[JsonIgnore]` are ignored and public fields are dropped. A cyclic POCO drops the whole key. No polymorphism discriminator is written. |
| `long` values above 2^53 are kept as numbers; an unspecified `DateTime` is read as UTC. | JSON numbers have no integer type; `DateTimeKind.Unspecified` carries no zone. |
| Serializer descriptors for .NET are not defined. | The shared spec has none for .NET yet; the serializer-capture conformance cases are skipped. |
| No OpenTelemetry exporter. | The .NET SDK builds wrapper chat spans and manual spans (`EmitSpans`, `StartSpan`) only; OpenTelemetry span bridging is not part of it. |
| No wrappers for Anthropic, Google Gen AI, Bedrock, LangChain, OpenAI Agents, the Claude Agent SDK or the Vercel AI SDK; no MCP server wrapper. | Each needs a client or framework .NET does not have in this package set (Vercel is Node.js only). Use `IChatClient` where the provider has one, or [manual recording](#manual-recording). |
| Three OpenAI-ecosystem exception types are not classified: Agents turn-limit, parse-helper length and content-filter errors. | .NET has no equivalent exceptions. Go skips them too. |
| Third-party exception types are matched by name. | There is no shared provider error base type across .NET libraries. |
| Time-bounded masking reads the SDK clock. | A clock that advances 100 ms or more per read times out every mask. This matters only when you replace the SDK clock in tests. |
| `End` racing `Pause` from another thread keeps whichever the interaction accepts first. | Same guard as the Node.js SDK; unusual in practice. |
