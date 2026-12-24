# RudderStack AI SDK for .NET

[![CI](https://github.com/rudderlabs/ai-sdk-dotnet/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/rudderlabs/ai-sdk-dotnet/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/RudderStack.AI)](https://www.nuget.org/packages/RudderStack.AI)

## What it is

AI product events for .NET services, sent through your [RudderAnalytics](https://www.nuget.org/packages/RudderAnalytics) client using the [AI events spec v0.4](spec/ai-events-v0.4.schema.json):

- Each user turn reports the prompt and answer (models, tokens, cost, latency, status), across all its model calls; your app can report feedback with `TrackAction` and scores through an evaluator or `TrackScore`.
- Background tasks report answers and evaluator scores; your app can report feedback with `TrackAction` and scores with `TrackScore`.
- MCP servers report clients, tools, resources and prompts independently of LLM calls.

```
your app ─ provider client + integration ─ RunInteractionAsync ─ RudderAnalytics ─ RudderStack ─ warehouse, destinations
```

It puts AI usage next to the rest of your customer data and complements your tracing tool. Content capture is off by default; see [privacy](docs/privacy.md).

Other language SDKs: [Node.js](https://github.com/rudderlabs/ai-sdk-node), [Python](https://github.com/rudderlabs/ai-sdk-python) and [Go](https://github.com/rudderlabs/ai-sdk-go).

## Install

Targets .NET 8 and later.

```sh
dotnet add package RudderStack.AI
dotnet add package RudderStack.AI.OpenAI        # OpenAI client integration
dotnet add package RudderStack.AI.Extensions.AI # Microsoft.Extensions.AI integration
dotnet add package RudderStack.AI.ModelContextProtocol # Official MCP server integration
```

Install the integration package for each client you use. The core package pulls in `RudderAnalytics`; see [compatibility](docs/integrations.md#compatibility).

## Quickstart

```csharp
using System.ClientModel;
using OpenAI;
using OpenAI.Chat;
using RudderStack;
using RudderStack.AI;
using RudderStack.AI.OpenAI;

var analytics = new RudderClient(writeKey, new RudderConfig(dataPlaneUrl));
RudderStackAI.Configure(o => o.Analytics = analytics);

var chat = new ChatClient("gpt-4.1-mini", new ApiKeyCredential(openAiKey), new OpenAIClientOptions().AddRudderStack());

// One interaction per user turn: every model call inside it adds up into one answer.
var completion = await RudderStackAI.RunInteractionAsync(
    new InteractionOptions { UserId = "user_42", Feature = "support_bot" },
    _ => chat.CompleteChatAsync(new UserChatMessage("Where is my order?")));

// On shutdown: end open interactions and send what is queued.
await RudderStackAI.ShutdownAsync();
```

This sends `ai_user_prompt_created` when the first model call starts and `ai_response_received` when the turn ends. Without `RunInteractionAsync`, each model call is its own answer. Add `UseContext` to carry identity across a request; see [configuration](docs/configuration.md).

## Microsoft.Extensions.AI

```csharp
using Microsoft.Extensions.AI;
using RudderStack.AI.Extensions.AI;

IChatClient client = inner
    .AsBuilder()
    .UseFunctionInvocation()
    .UseRudderStack()   // after UseFunctionInvocation: it sees every model call of the tool loop
    .Build();

var response = await RudderStackAI.RunInteractionAsync(
    new InteractionOptions { UserId = "user_42" },
    _ => client.GetResponseAsync("Where is my order?"));
```

`UseRudderStack` takes an optional `Action<RudderStackChatClientOptions>` (`Provider`, `Analytics`, `CallPurpose`, `FallbackUsed`, `Byok`). Placed outside `UseFunctionInvocation()`, it records the whole tool loop as one call, and a wrapped client called from a tool runs untracked.

To label each answer with a model, use `ClassifierOptions.FromChatClient(client, "model-name", intents: [...])` as `AIOptions.Classifier`.

## Integrations and limits

| Integration | Package | Entry point |
| --- | --- | --- |
| OpenAI (Chat Completions, Responses; Azure OpenAI, OpenRouter, LiteLLM through `Provider`) | `RudderStack.AI.OpenAI` | `AddRudderStack` on the client options |
| Microsoft.Extensions.AI `IChatClient` | `RudderStack.AI.Extensions.AI` | `UseRudderStack` on a `ChatClientBuilder` |
| MCP servers | `RudderStack.AI.ModelContextProtocol` | `WithRudderStack` on an `IMcpServerBuilder` |
| Anything else | `RudderStack.AI` | `RecordCall` and `RecordToolCall` on the interaction |

Use `interaction.GetUsage()` to read the current segment's [usage and cost](docs/configuration.md#read-usage-mid-turn) without emitting an event.

Anthropic, Google Gen AI and Bedrock have no direct wrapper: not supported yet; use an `IChatClient` adapter. There are also no LangChain, OpenAI Agents or Claude Agent SDK integrations and no OpenTelemetry exporter. Other limits, each with its reason, are in [integrations](docs/integrations.md#platform-limits). Two matter most:

- The SDK is not trim or Native AOT compatible. It uses reflection-based JSON serialization of captured values.
- A span event's `messageId` is a random GUID, not the `<trace_id>-<span_id>` of the other SDKs, because RudderAnalytics for .NET cannot set a message ID.

## Examples

Seventeen runnable apps are listed in [`examples/README.md`](examples/README.md): core API, OpenAI, Azure OpenAI, OpenRouter, `IChatClient`, streaming failures, retries, ASP.NET Core and an MCP gateway.

## MCP servers

```csharp
using RudderStack.AI.ModelContextProtocol;

builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithTools<GatewayTools>()
    .WithRudderStack();
app.MapMcp("/mcp");
```

Configure the RudderStack client as above and call `ShutdownAsync` after requests drain. This emits MCP events with no LLM calls. See [MCP options and limits](docs/integrations.md#mcp-servers) and the [.NET 10 gateway](examples/McpGateway).

## Verify events

Check a JSONL capture against the bundled AI events and browser schemas with the .NET 10 SDK; no tool installation is needed:

```sh
dnx RudderStack.AI.Check check events.jsonl
dnx RudderStack.AI.Check what-changes before.jsonl after.jsonl
```

`check` validates events, content capture, identity, legacy sends and client/server joins. `what-changes` prints a redacted event table and before/after pairs. See [verifying events](docs/events.md#verify-a-capture) for flags, exit codes and the .NET 8/9 fallback.

## Docs

- [Configuration](docs/configuration.md): client, options, identity, flush and shutdown, pauses, pricing.
- [Events](docs/events.md): payloads, size limits, status, cost, error types.
- [Integrations](docs/integrations.md): OpenAI, Microsoft.Extensions.AI, MCP servers, manual recording, platform limits.
- [Privacy](docs/privacy.md): content capture, masking, snapshots.

Contributing: [CONTRIBUTING.md](CONTRIBUTING.md). Security: [SECURITY.md](SECURITY.md). License: [LICENSE.md](LICENSE.md).
