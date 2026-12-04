# Integrations

## Microsoft.Extensions.AI (`RudderStack.AI.Extensions.AI`)

`UseRudderStack()` is `IChatClient` middleware (integration `microsoft-extensions-ai`). Place it after `UseFunctionInvocation()`: `inner.AsBuilder().UseFunctionInvocation().UseRudderStack().Build()`.

### Limits

The shared `openai.chat` conformance cases run through the real OpenAI client's `AsIChatClient()` and `UseRudderStack()`. The cases that cannot pass, because `IChatClient` or the OpenAI .NET client does not expose a field, are listed with the field and the reason in [`tests/RudderStack.AI.Extensions.AI.Tests/meai-limits.json`](../tests/RudderStack.AI.Extensions.AI.Tests/meai-limits.json); the test fails when a listed case starts to pass. In short:

- Gateway headers (`x-litellm-*`): `IChatClient` does not expose response headers, so the cost and served model a gateway reports there are lost. `usage.cost` in the body is read, so a gateway that reports cost in the body is priced.
- A rejected `stream_options.include_usage`: the OpenAI wrapper retries without it, but the Microsoft.Extensions.AI OpenAI adapter always sends it and has no such retry, so the 400 reaches the app.
- A custom (non-function) tool call: the OpenAI .NET client throws, so the response never reaches the middleware.
- A streamed tool call without an ID: the Microsoft.Extensions.AI OpenAI adapter throws (`FunctionCallContent` needs a call ID).
- Cut-off streamed tool arguments (invalid JSON): the adapter parses them itself, so they reach the middleware as no arguments.

Raw SSE `error` events, refusals and tool calls from additional choices are read from the raw OpenAI chunks and recorded.
