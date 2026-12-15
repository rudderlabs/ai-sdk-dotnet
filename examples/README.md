# Examples

Console apps that use `RudderStack.AI` as an app would, one per scenario. They mirror the Node SDK's `examples/` where the
scenario needs only the core API, and add the provider scenarios (OpenAI, Azure OpenAI, OpenRouter, Microsoft.Extensions.AI,
Anthropic, streaming failures, retries, ASP.NET Core) on top of these.

Every example has two modes, chosen by its first argument:

- `--check` (the default) runs offline. A scripted mock stands in for the model, a `Recorder` keeps the events, and the run
  asserts the scenario's key facts and validates every event against `spec/ai-events-v0.4.schema.json`. It exits non-zero on
  any failure. `wrapperLibrary.version` is compared with the SDK's own version, never with a fixed string, so release PRs
  do not break it. CI runs every example this way.
- `--live` calls OpenAI over a plain `HttpClient` and sends the events through a real RudderAnalytics client.

| Example                                    | Shows                                                                                  |
| ------------------------------------------ | -------------------------------------------------------------------------------------- |
| [`ManualInteraction`](ManualInteraction)   | `StartInteraction`, `RecordCall`, `RecordToolCall`, `RecordToolResult` around plain HTTP |
| [`RecordCall`](RecordCall)                 | One model call reported with `RecordCall` and a `RegisterPrice` override                 |
| [`ApprovalLoop`](ApprovalLoop)             | A task that pauses twice for approval and resumes from saved JSON                       |
| [`BackgroundAgent`](BackgroundAgent)       | A scheduled `RunTaskAsync` with a chained sub-task and automatic flush                  |
| [`ScoresEvaluator`](ScoresEvaluator)       | A code check and an LLM judge through the evaluator, and a human review with `TrackScore` |
| [`CostEstimation`](CostEstimation)         | Override default prices, inspect `total_cost_usd` and try an `EstimateCost` what-if      |
| [`CookielessBot`](CookielessBot)           | A Slack mention and a daily digest with explicit identity and no cookies                |
| [`OpenAIChat`](OpenAIChat)                 | `ChatClient` with `AddRudderStack()`: a tool round inside `RunInteractionAsync`          |
| [`OpenAIResponses`](OpenAIResponses)       | The Responses API through the same pipeline policy                                      |
| [`AzureOpenAI`](AzureOpenAI)               | `AzureOpenAIClient` with `AddRudderStack()`; the provider comes from the Azure host     |
| [`OpenRouter`](OpenRouter)                 | The OpenAI client on OpenRouter: a streamed call, the served vendor and `usage.cost`    |
| [`ExtensionsAI`](ExtensionsAI)             | An `IChatClient` with `UseFunctionInvocation().UseRudderStack()`; also runs on Ollama   |
| [`AnthropicViaIChatClient`](AnthropicViaIChatClient) | Anthropic's official SDK as an `IChatClient` under `UseRudderStack()`          |
| [`StreamingFailures`](StreamingFailures)   | A stream stopped by the user, a stream that errors mid-way and a cancelled stream       |
| [`ProviderRetries`](ProviderRetries)       | The client's own retries (one call) against an app retry loop (two calls)               |
| [`McpGateway`](McpGateway) | .NET 10 ASP.NET Streamable HTTP MCP server: tools, a resource and a prompt, zero LLM calls |
| [`AspNetChat`](AspNetChat)                 | One interaction per request, identity from the request, `ShutdownAsync` after requests drain (`ApplicationStopped`)         |

`McpGateway` targets .NET 10; its `--live` mode serves `/mcp` and requires only the RudderStack environment variables. Its `--check` mode uses a real MCP client against a loopback server.

## Run

From the repository root (.NET SDK from `global.json`):

```sh
dotnet run --project examples/ManualInteraction -- --check
dotnet run --project examples/ManualInteraction -- --live
```

Replace `ManualInteraction` with any example. To run all of them with `--check`:

```sh
for d in examples/*/; do [ "$d" = examples/Shared/ ] || dotnet run --project "$d" -- --check || break; done
```

## Environment (`--live`)

| Variable                      | Used for                                                  |
| ----------------------------- | --------------------------------------------------------- |
| `RUDDERSTACK_WRITE_KEY`       | The source's write key (required)                         |
| `RUDDERSTACK_DATA_PLANE_URL`  | Your data plane URL (required)                            |
| `OPENAI_API_KEY`              | OpenAI credentials (required)                             |
| `OPENAI_BASE_URL`             | An OpenAI-compatible endpoint; default `https://api.openai.com/v1` |
| `OPENAI_MODEL`                | The model; default `gpt-4.1-mini`                         |

Other variables, per example:

| Variable                                             | Example                 | Used for                                                              |
| ---------------------------------------------------- | ----------------------- | --------------------------------------------------------------------- |
| `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_API_KEY`, `AZURE_OPENAI_DEPLOYMENT` | `AzureOpenAI` | The Azure resource, its key and the deployment name (no `OPENAI_API_KEY`) |
| `OPENROUTER_API_KEY`, `OPENROUTER_MODEL`             | `OpenRouter`            | OpenRouter credentials; the model (default `openrouter/auto`)         |
| `ANTHROPIC_API_KEY`, `ANTHROPIC_MODEL`, `ANTHROPIC_BASE_URL` | `AnthropicViaIChatClient` | Anthropic credentials; model default `claude-haiku-4-5`; another endpoint |
| `OPENAI_PROVIDER`                                    | `ExtensionsAI`          | The `provider` label sent with the calls (default `openai`)           |
| `ASPNETCORE_URLS`                                    | `AspNetChat`            | Where `--live` listens (default `http://localhost:5080`)              |

`ExtensionsAI` also runs against a local [Ollama](https://ollama.com) through its OpenAI-compatible endpoint:

```sh
OPENAI_BASE_URL=http://localhost:11434/v1 OPENAI_API_KEY=ollama OPENAI_MODEL=llama3.2 OPENAI_PROVIDER=ollama \
  dotnet run --project examples/ExtensionsAI -- --live
```

A missing variable exits with code 2. The examples do not need these variables for `--check`.

Content capture is off by default in the SDK. Examples that turn it on (`CaptureContent = CaptureContentPolicy.All`) send prompt
and answer text; review for PII before doing the same in production. The simple examples use a placeholder `anonymousId`:
in your app, forward the browser SDK's `rudderanalytics.getAnonymousId()`.

## Shared helper

`examples/Shared` (`Examples.Shared`) holds what every example repeats; the provider examples reuse it.

- `ExampleHost.Create(args)`: parses `--check` / `--live`. `Client` is the `Recorder` or the RudderAnalytics client, `Chat`
  an OpenAI Chat Completions caller, `Script(...)` queues the fixed replies for `--check` (`Replies.Text`, `Replies.ToolCall`).
- `host.FlushAsync()`, then `host.EventsNamed(name)` and `host.Check(condition, what)` (a no-op under `--live`), then
  `return host.Finish(exitCode)`, which schema-validates every event in `--check`.
- The provider examples also use `host.BaseUrl`, `host.ApiKey` and `host.Http` (the mock-backed `HttpClient`, which they hand to the
  provider client as its transport), `host.ScriptRoute(route, json)` for other mock routes (Responses, Anthropic, SSE, 429s) and
  `ExampleHost.Create(args, needsOpenAI: false)` for examples that need other credentials.

## Notes on the provider examples

- Example names avoid the package names (`OpenAIChat`, not `OpenAI`): a project named like a package it references is a restore cycle.
- `AzureOpenAI` pins `Azure.AI.OpenAI` 2.1.0, the newest stable, and runs on OpenAI 2.1.0, the floor of `RudderStack.AI.OpenAI`.
  That `Azure.AI.OpenAI` throws `MissingMethodException` next to OpenAI 2.6+.
- `OpenAIResponses` pins OpenAI 2.6.0: `OpenAIResponseClient` is newer than the floor and is `ResponsesClient` by 2.15.0.
- `AspNetChat` is a web project: running it needs the ASP.NET Core runtime (the SDK installs it).
- `StreamingFailures`: the OpenAI .NET client ignores an SSE `error` event, so the app sees a normal end while the SDK still records
  the call as an error (`error_type` `api_error`).
