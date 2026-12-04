// Microsoft.Extensions.AI: an IChatClient from the OpenAI client, with function invocation and RudderStack in the
// pipeline. UseRudderStack() sits below UseFunctionInvocation(), so every model call of the tool loop is reported.
// `--check` runs offline; `--live` calls OpenAI, or a local Ollama through its OpenAI-compatible endpoint:
//   OPENAI_BASE_URL=http://localhost:11434/v1 OPENAI_API_KEY=ollama OPENAI_MODEL=llama3.2 OPENAI_PROVIDER=ollama
using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.Extensions.AI;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    // Content capture is opt-in: review prompts and answers for PII before enabling it in production.
    o.CaptureContent = CaptureContentPolicy.All;
});

host.Script(
    Replies.ToolCall("chatcmpl-1", "call_1", "lookup_order", """{"orderId":"1234"}""", 80, 20),
    Replies.Text("chatcmpl-2", "Order 1234 has shipped and arrives in 2 days.", 120, 15));

// A plain OpenAI client: tracking happens in the IChatClient pipeline (AddRudderStack here too would count each call twice).
var openAI = new ChatClient(host.Chat.Model, new ApiKeyCredential(host.ApiKey),
    new OpenAIClientOptions { Endpoint = new Uri(host.BaseUrl), Transport = new HttpClientPipelineTransport(host.Http) });
// Only --live reads OPENAI_PROVIDER: --check stays deterministic whatever the environment holds.
var provider = host.Live ? Environment.GetEnvironmentVariable("OPENAI_PROVIDER") ?? "openai" : "openai";

var chat = openAI.AsIChatClient()
    .AsBuilder()
    .UseFunctionInvocation()
    .UseRudderStack(o => o.Provider = provider)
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
            Feature = "extensions_ai_example",
            PromptText = question,
        },
        async _ =>
        {
            var reply = await chat.GetResponseAsync(
                [new ChatMessage(ChatRole.System, "You are a concise support assistant. Use lookup_order."), new ChatMessage(ChatRole.User, question)],
                new ChatOptions { Tools = [lookupOrder] });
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
host.Check(host.EventsNamed("ai_user_prompt_created").Count == 1, "one ai_user_prompt_created");
host.Check(response is not null, "one ai_response_received");
if (response is not null)
{
    host.Check(response.Str("response_status") == "success", "response_status is success");
    host.Check(response.Num("llm_call_count") == 2, "two model calls: the tool round and the answer");
    host.Check(response.Num("tool_call_count") == 1, "one tool call, read from the model's answer");
    host.Check(response.Str("primary_provider") == "openai", "primary_provider is the configured provider");
    host.Check(response.Num("total_input_tokens") == 200 && response.Num("total_output_tokens") == 35, "tokens are summed: 200 in, 35 out");
}
host.Check(host.Requests.Count == 2, "the mock saw two requests");

return host.Finish(exitCode);
