# Examples

Console apps that use `RudderStack.AI` as an app would, one per scenario. They mirror the Node SDK's `examples/` where the
scenario needs only the core API; the provider examples are added on top of these.

Every example has two modes, chosen by its first argument:

- `--check` (the default) runs offline. A scripted mock stands in for the model, a `Recorder` keeps the events, and the run
  asserts the scenario's key facts and validates every event against `spec/ai-events-v0.4.schema.json`. It exits non-zero on
  any failure. `wrapperLibrary.version` is compared with the SDK's own version, never with a fixed string, so release PRs
  do not break it. CI runs every example this way.
- `--live` calls OpenAI over a plain `HttpClient` and sends the events through a real RudderAnalytics client.

| Example                                    | Shows                                                                                  |
| ------------------------------------------ | -------------------------------------------------------------------------------------- |
| [`ManualInteraction`](ManualInteraction)   | `StartInteraction`, `RecordCall`, `RecordToolCall`, `RecordToolResult` around plain HTTP |
| [`RecordCall`](RecordCall)                 | One model call reported with `RecordCall` and priced with `RegisterPrice`               |
| [`ApprovalLoop`](ApprovalLoop)             | A task that pauses twice for approval and resumes from saved JSON                       |
| [`BackgroundAgent`](BackgroundAgent)       | A scheduled `RunTaskAsync` with a chained sub-task and automatic flush                  |
| [`ScoresEvaluator`](ScoresEvaluator)       | A code check and an LLM judge through the evaluator, and a human review with `TrackScore` |
| [`CostEstimation`](CostEstimation)         | Registered prices, `total_cost_usd` and an `EstimateCost` what-if                       |
| [`CookielessBot`](CookielessBot)           | A Slack mention and a daily digest with explicit identity and no cookies                |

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
