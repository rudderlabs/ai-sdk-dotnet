// Where a retry happens decides how many calls are reported:
//   1. The OpenAI client retries a throttled call (429, then success) inside one CompleteChatAsync: the SDK sees one call,
//      with the usage and cost of the reply that answered.
//   2. The retries are used up (three 429s): one call, response_status error, error_type rate_limit.
//   3. The app's own retry loop calls the client twice (429, then success): two calls, and the last one decides the outcome.
//   4. Invalid credentials (401) fail immediately: one failed call, no app retry.
// `--check` runs offline with scripted 429s and a 401; `--live` calls OpenAI (a real run is
// usually not throttled, so no retry happens).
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
});
RudderStackAI.RegisterPrice(host.Chat.Model, new ModelPrice(0.4m, 1.6m) { Provider = "openai" });

// retry-after: 0 keeps the client's backoff short, so the example does not wait.
const string throttled = """{"status":429,"headers":{"retry-after":"0"},"json":{"error":{"message":"Rate limit reached","type":"requests","code":"rate_limit_exceeded"}}}""";
const string unauthorized = """{"status":401,"json":{"error":{"message":"Invalid API key","type":"invalid_request_error","code":"invalid_api_key"}}}""";
string Answer(string id) => $$"""{"json":{{Replies.Text(id, "Your refund was issued on 2 March.", 52, 11).ToJsonString()}}}""";
host.ScriptRoute("openai.chat",
    throttled, Answer("chatcmpl-1"), // 1: retried inside the client
    throttled, throttled, throttled, // 2: more 429s than the client retries
    throttled, Answer("chatcmpl-3"), // 3: the app retries
    unauthorized); // 4: the app does not retry invalid credentials

ChatClient Client(int maxRetries) => new(host.Chat.Model, new ApiKeyCredential(host.ApiKey),
    new OpenAIClientOptions { Endpoint = new Uri(host.BaseUrl), Transport = new HttpClientPipelineTransport(host.Http), RetryPolicy = new ClientRetryPolicy(maxRetries) }
        .AddRudderStack());

const string question = "Where is my refund?";
InteractionOptions Options(string scenario) => new()
{
    UserId = "user_42",
    AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c",
    ConversationId = Guid.NewGuid().ToString(),
    Feature = "provider_retries_" + scenario,
    PromptText = question,
};

var exitCode = 0;
async Task<string> Ask(string scenario, Func<Task<string>> call)
{
    try
    {
        return await RudderStackAI.RunInteractionAsync(Options(scenario), async _ => await call());
    }
    catch (Exception ex)
    {
        // Under --live nothing is throttled on purpose, so any failure (bad key, no connection) is a real one.
        // Under --check the scripted 429s and 401 are expected and verified from the recorded events instead.
        if (host.Live) exitCode = 1;
        return ex.GetType().Name;
    }
}

// 1. The client's own retries: two attempts on the wire, one call for the SDK.
var inClient = await Ask("client_retry", async () => (await Client(2).CompleteChatAsync(question)).Value.Content[0].Text);
Console.WriteLine($"client retry: {inClient}");

// 2. The retries run out: the error is the call's outcome.
var exhausted = await Ask("exhausted", async () => (await Client(2).CompleteChatAsync(question)).Value.Content[0].Text);
Console.WriteLine($"retries used up: {exhausted}");

// 3. The app retries: the client does not (maxRetries 0), so each attempt is its own call.
async Task<string> AppRetry()
{
    var client = Client(0);
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            return (await client.CompleteChatAsync(question)).Value.Content[0].Text;
        }
        // Retry throttling, server failures and timeouts; permanent errors (such as 401) fail immediately.
        catch (Exception ex) when (attempt < 3 &&
            (ex is ClientResultException { Status: 429 or (>= 500 and <= 599) } || RudderStackAI.ClassifyError(ex) == "timeout"))
        {
            await Task.Delay(1);
        }
    }
}
var inApp = await Ask("app_retry", AppRetry);
Console.WriteLine($"app retry: {inApp}");

// 4. Exercise the same loop with a permanent error, without an extra live call.
if (!host.Live)
{
    var invalidKey = await Ask("invalid_key", AppRetry);
    Console.WriteLine($"invalid key: {invalidKey}");
}

await host.FlushAsync();

var responses = host.EventsNamed("ai_response_received").ToDictionary(e => e.Str("feature")!);
var retried = responses.GetValueOrDefault("provider_retries_client_retry");
var used = responses.GetValueOrDefault("provider_retries_exhausted");
var loop = responses.GetValueOrDefault("provider_retries_app_retry");
host.Check(retried is not null && used is not null && loop is not null, "one ai_response_received per scenario");
if (retried is not null && used is not null && loop is not null)
{
    // 1. One call, the answering reply's usage, priced once: 52 x 0.4 + 11 x 1.6 per million.
    host.Check(retried.Str("response_status") == "success" && retried.Num("llm_call_count") == 1, "client retry: success, one call");
    host.Check(retried.Num("total_input_tokens") == 52 && retried.Num("total_output_tokens") == 11, "client retry: the answering reply's tokens");
    host.Check(retried.Num("total_cost_usd") == 0.0000384, "client retry: priced once");
    // 2. The 429 that ended the retries is the outcome.
    host.Check(used.Str("response_status") == "error" && used.Str("error_type") == "rate_limit" && used.Num("llm_call_count") == 1, "retries used up: error rate_limit, one call");
    host.Check(used.Properties["total_cost_usd"] is null, "retries used up: nothing priced");
    // 3. Two calls; the last one decides, the failed first one stays in usage_breakdown as an error.
    host.Check(loop.Str("response_status") == "success" && loop.Num("llm_call_count") == 2, "app retry: success, two calls");
    host.Check(loop.Properties["usage_breakdown"] is JsonArray breakdown && breakdown.Sum(b => b!["error_count"]!.GetValue<int>()) == 1, "app retry: the first attempt is one error in usage_breakdown");
    host.Check(loop.Num("total_cost_usd") == 0.0000384, "app retry: only the answering call is priced");
}
var rejected = responses.GetValueOrDefault("provider_retries_invalid_key");
host.Check(rejected is not null && rejected.Str("response_status") == "error" && rejected.Str("error_type") == "auth_error" && rejected.Num("llm_call_count") == 1, "invalid key: auth_error, one call, no retry");
host.Check(host.Requests.Count == 8, $"eight requests on the wire, got {host.Requests.Count}");

return host.Finish(exitCode);
