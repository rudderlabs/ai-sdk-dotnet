// Anthropic's official .NET SDK (the Anthropic package) as an IChatClient, under UseRudderStack(): the SDK has no Anthropic
// wrapper of its own, the IChatClient middleware tracks it. `--check` runs offline; `--live` needs ANTHROPIC_API_KEY
// (ANTHROPIC_MODEL, ANTHROPIC_BASE_URL optional) plus the RudderStack variables (see examples/README.md).
using Anthropic;
using Microsoft.Extensions.AI;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.Extensions.AI;

using var host = ExampleHost.Create(args, needsOpenAI: false);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    // Content capture is opt-in: review prompts and answers for PII before enabling it in production.
    o.CaptureContent = CaptureContentPolicy.All;
});

host.ScriptRoute("anthropic.messages",
    """{"json":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-4-5-20251001","stop_reason":"tool_use","stop_sequence":null,"content":[{"type":"tool_use","id":"toolu_1","name":"lookup_order","input":{"orderId":"1234"}}],"usage":{"input_tokens":90,"output_tokens":25}}}""",
    """{"json":{"id":"msg_2","type":"message","role":"assistant","model":"claude-haiku-4-5-20251001","stop_reason":"end_turn","stop_sequence":null,"content":[{"type":"text","text":"Order 1234 has shipped and arrives in 2 days."}],"usage":{"input_tokens":140,"output_tokens":16}}}""");

var model = host.Live ? Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? "claude-haiku-4-5" : "claude-haiku-4-5";
var anthropic = new AnthropicClient
{
    ApiKey = host.Live ? ExampleHost.Require("ANTHROPIC_API_KEY") : "mock-key",
    BaseUrl = host.Live ? Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL") ?? "https://api.anthropic.com" : "http://mock.invalid",
    HttpClient = host.Http,
    MaxRetries = 0,
};

var chat = anthropic.AsIChatClient(model, 1024)
    .AsBuilder()
    .UseFunctionInvocation()
    .UseRudderStack(o => o.Provider = "anthropic")
    .Build();

var lookupOrder = AIFunctionFactory.Create(
    (string orderId) => new { orderId, status = "shipped", eta = "in 2 days" },
    "lookup_order",
    "Look up the status of an order by its number");

const string question = "Where is my order 1234?";
var exitCode = 0;
try
{
    var answer = await RudderStackAI.RunInteractionAsync(
        new InteractionOptions
        {
            UserId = "user_42",
            AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c",
            ConversationId = Guid.NewGuid().ToString(),
            Feature = "anthropic_ichatclient_example",
            PromptText = question,
        },
        async _ =>
        {
            var reply = await chat.GetResponseAsync(question, new ChatOptions { Tools = [lookupOrder] });
            return reply.Text;
        });
    Console.WriteLine(answer);
    host.Check(answer.Contains("shipped", StringComparison.Ordinal), "the final answer is the second reply");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();

var response = host.EventsNamed("ai_response_received").SingleOrDefault();
host.Check(response is not null, "one ai_response_received");
if (response is not null)
{
    host.Check(response.Str("response_status") == "success", "response_status is success");
    host.Check(response.Num("llm_call_count") == 2, "two model calls: the tool round and the answer");
    host.Check(response.Num("tool_call_count") == 1, "one tool call");
    host.Check(response.Str("primary_provider") == "anthropic", "primary_provider is anthropic");
    host.Check(response.Num("total_input_tokens") == 230 && response.Num("total_output_tokens") == 41, "tokens are summed: 230 in, 41 out");
}
host.Check(host.Requests.Count == 2 && host.Requests.All(r => r.Path.EndsWith("/messages", StringComparison.Ordinal)), "two requests to /messages");

return host.Finish(exitCode);
