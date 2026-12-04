# Integrations

## Microsoft.Extensions.AI (`RudderStack.AI.Extensions.AI`)

`UseRudderStack()` is `IChatClient` middleware (integration `microsoft-extensions-ai`). Place it after `UseFunctionInvocation()`: `inner.AsBuilder().UseFunctionInvocation().UseRudderStack().Build()`.

### Limits

The shared `openai.chat` conformance cases run through the real OpenAI client's `AsIChatClient()` and `UseRudderStack()`. The cases that cannot pass, because `IChatClient` or the OpenAI .NET client does not expose a field, are listed with the field and the reason in [`tests/RudderStack.AI.Extensions.AI.Tests/meai-limits.json`](../tests/RudderStack.AI.Extensions.AI.Tests/meai-limits.json); the test fails when a listed case starts to pass. In short:

- Gateway fields (the `x-litellm-*` headers, `usage.cost`, a served-model alias) are not exposed, so gateway calls keep the requested model and no reported cost.
- An SSE `error` event mid-stream is ignored by the OpenAI .NET client, so such a stream looks complete.
- A refusal finish reason, extra choices (`n > 1`) and a streamed refusal as first token are not exposed.
- A network timeout of the OpenAI .NET client is a plain cancellation: the call is recorded as `timeout`, the answer as `cancelled`.
