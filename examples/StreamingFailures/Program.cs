// Streams that do not finish. Three interactions stream the same answer, in which the model calls two tools in parallel:
//   1. the user presses stop while the second tool call streams in (the app leaves the loop): cancelled
//   2. the provider sends an `error` event mid-stream: error
//   3. the app's CancellationToken fires mid-stream: cancelled
// ai_response_received keeps what was seen before the failure and never prices partial usage.
// `--check` runs offline against scripted streams; `--live` runs scenario 1 against OpenAI (a provider cannot be made to fail on demand).
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json.Nodes;
using OpenAI;
using OpenAI.Chat;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.OpenAI;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.CaptureContent = CaptureContentPolicy.All;
    o.ToolBreakdown = true;
});
// A cancelled or failed call is never priced: its usage is partial, not what the provider bills.
RudderStackAI.RegisterPrice(host.Chat.Model, new ModelPrice(0.4m, 1.6m) { Provider = "openai" });

static string Delta(JsonObject delta, string? finish = null) =>
    new JsonObject
    {
        ["id"] = "chatcmpl-1",
        ["model"] = "gpt-4.1-mini-2025-04-14",
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
    }.ToJsonString();

static JsonObject ToolStart(int index, string id, string name, string arguments) =>
    new() { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = index, ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments } }) };

static JsonObject ToolMore(int index, string arguments) =>
    new() { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = index, ["function"] = new JsonObject { ["arguments"] = arguments } }) };

static string Sse(IEnumerable<string> data, string? tail = null, bool hangAfter = false) =>
    "{\"sse\":[" + string.Join(',', data.Select(d => "{\"data\":" + d + "}")) + (tail is null ? "" : "," + tail) + "]" + (hangAfter ? ",\"hang_after\":true" : "") + "}";

// The head of the answer: both tools start, the second one is still streaming its arguments.
string[] head =
[
    Delta(new JsonObject { ["role"] = "assistant", ["content"] = "" }),
    Delta(ToolStart(0, "call_1", "lookup_customer", """{"customer_id":""")),
    Delta(ToolMore(0, "\"C-42\"}")),
    Delta(ToolStart(1, "call_2", "lookup_order", """{"order_id":""")),
    Delta(ToolMore(1, "\"1234\"")),
];
const string providerError = """{"data":{"error":{"type":"server_error","message":"The server had an error"}}}""";
host.ScriptRoute("openai.chat",
    Sse(head, hangAfter: true), // 1: the user stops: the app never reads to the end
    Sse(head, providerError), // 2: the provider fails
    Sse(head, hangAfter: true)); // 3: the connection stalls until the app's token fires

var client = new ChatClient(host.Chat.Model, new ApiKeyCredential(host.ApiKey),
    new OpenAIClientOptions { Endpoint = new Uri(host.BaseUrl), Transport = new HttpClientPipelineTransport(host.Http), RetryPolicy = new ClientRetryPolicy(0) }
        .AddRudderStack());
var completion = new ChatCompletionOptions { AllowParallelToolCalls = true };
completion.Tools.Add(ChatTool.CreateFunctionTool("lookup_customer", "Look up a customer by ID.", BinaryData.FromString("""{"type":"object","properties":{"customer_id":{"type":"string"}},"required":["customer_id"]}""")));
completion.Tools.Add(ChatTool.CreateFunctionTool("lookup_order", "Look up an order by ID.", BinaryData.FromString("""{"type":"object","properties":{"order_id":{"type":"string"}},"required":["order_id"]}""")));

const string question = "Customer C-42 asks where order 1234 is. Look up the customer and the order.";
InteractionOptions Options(string scenario) => new()
{
    UserId = "user_42",
    AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c",
    ConversationId = Guid.NewGuid().ToString(),
    Feature = "streaming_failures_" + scenario,
    PromptText = question,
};

var exitCode = 0;
async Task<string> Run(string scenario, Func<IAsyncEnumerable<StreamingChatCompletionUpdate>, Task> consume, CancellationToken ct = default)
{
    try
    {
        await RudderStackAI.RunInteractionAsync(Options(scenario), async _ =>
            await consume(client.CompleteChatStreamingAsync([new SystemChatMessage("Call independent tools in parallel, in one turn."), new UserChatMessage(question)], completion, ct)));
        return "finished";
    }
    catch (Exception ex)
    {
        return ex.GetType().Name;
    }
}
// Only scenario 1 runs under --live and it ends by leaving the loop, so an exception there is a real failure.

// 1. The user presses stop while the second tool call streams in: leaving the loop disposes the stream.
var stopped = await Run("stop", async stream =>
{
    var tools = new HashSet<int>();
    await foreach (var update in stream)
    {
        foreach (var call in update.ToolCallUpdates) tools.Add(call.Index);
        if (tools.Count >= 2 && update.ToolCallUpdates.Any(c => c.Index == 1 && c.FunctionArgumentsUpdate.ToString().Length > 0)) break;
    }
});
Console.WriteLine($"stop: {stopped}");
if (host.Live)
{
    await host.FlushAsync();
    return host.Finish(stopped == "finished" ? exitCode : 1);
}

// 2. The provider sends an error event mid-stream. The OpenAI .NET client ignores SSE error events, so the app sees a normal end
//    (the line below prints "finished"); the SDK still records the call as an error.
var failed = await Run("provider_error", async stream => { await foreach (var _ in stream) { } });
Console.WriteLine($"provider error: {failed}");

// 3. The app's own token fires while the stream stalls.
using var cts = new CancellationTokenSource();
var cancelled = await Run("cancel", async stream =>
{
    var seen = 0;
    await foreach (var _ in stream)
    {
        if (++seen == head.Length) cts.CancelAfter(50);
    }
}, cts.Token);
Console.WriteLine($"cancel: {cancelled}");

host.Check(cancelled == nameof(TaskCanceledException), "the app's cancelled stream raises a cancellation exception");
await host.FlushAsync();

// What the SDK recorded for each scenario: the tokens and tool calls seen before the failure, never a price.
void Expect(string scenario, string status, Func<string?, bool> errorType)
{
    var response = host.EventsNamed("ai_response_received").SingleOrDefault(e => e.Str("feature") == "streaming_failures_" + scenario);
    if (response is null)
    {
        host.Check(false, $"{scenario}: one ai_response_received");
        return;
    }
    host.Check(response.Str("response_status") == status, $"{scenario}: response_status is {status}");
    host.Check(errorType(response.Str("error_type")), $"{scenario}: error_type is {response.Str("error_type")}");
    host.Check(response.Num("llm_call_count") == 1, $"{scenario}: one model call");
    host.Check(response.Num("tool_call_count") == 2, $"{scenario}: both parallel tool calls were seen");
    host.Check(response.Properties["tool_breakdown"] is JsonArray tools && tools.Count == 2, $"{scenario}: tool_breakdown names both tools");
    host.Check(response.Properties["total_cost_usd"] is null, $"{scenario}: partial usage is never priced");
}
Expect("stop", "cancelled", e => e == "cancelled");
Expect("provider_error", "error", e => e is not (null or "cancelled"));
Expect("cancel", "cancelled", e => e == "cancelled");
host.Check(host.EventsNamed("ai_user_prompt_created").Count == 3, "one ai_user_prompt_created per scenario");

return host.Finish(exitCode);
