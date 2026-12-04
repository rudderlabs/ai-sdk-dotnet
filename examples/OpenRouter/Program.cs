// OpenRouter through the OpenAI .NET client: the client's endpoint is OpenRouter and AddRudderStack names the gateway
// provider. The streamed call is reported under the served model's vendor with OpenRouter's own usage.cost as its cost.
// `--check` runs offline; `--live` needs OPENROUTER_API_KEY (OPENROUTER_MODEL overrides the model).
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json.Nodes;
using OpenAI;
using OpenAI.Chat;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.OpenAI;

using var host = ExampleHost.Create(args, needsOpenAI: false);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.EmitLlmCalls = true; // also sends ai_llm_response_received, which carries requested_model
});

// The router picks the model: the request names openrouter/auto, the stream says which model served it.
static string Chunk(string text, string? finish) =>
    new JsonObject
    {
        ["id"] = "gen-1",
        ["model"] = "openai/gpt-4o-2024-08-06",
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = text }, ["finish_reason"] = finish }),
    }.ToJsonString();
const string usage = """{"id":"gen-1","model":"openai/gpt-4o-2024-08-06","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":100,"total_tokens":1100,"cost":0.00042}}""";
host.ScriptRoute("openai.chat",
    "{\"sse\":[" + string.Join(',', new[] { Chunk("Your refund ", null), Chunk("was issued.", null), Chunk("", "stop"), usage }.Select(d => "{\"data\":" + d + "}")) + ",{\"data\":\"[DONE]\"}]}");

var model = host.Live ? Environment.GetEnvironmentVariable("OPENROUTER_MODEL") ?? "openrouter/auto" : "openrouter/auto";
var options = new OpenAIClientOptions { Endpoint = new Uri("https://openrouter.ai/api/v1"), Transport = new HttpClientPipelineTransport(host.Http) }
    .AddRudderStack(new RudderStackOpenAIOptions(Provider: "openrouter"));
var client = new ChatClient(model, new ApiKeyCredential(host.Live ? ExampleHost.Require("OPENROUTER_API_KEY") : "mock-key"), options);

const string question = "Where is my refund?";
var exitCode = 0;
try
{
    var answer = await RudderStackAI.RunInteractionAsync(
        new InteractionOptions
        {
            UserId = "user_42",
            AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c",
            ConversationId = Guid.NewGuid().ToString(),
            Feature = "openrouter_example",
            PromptText = question,
        },
        async _ =>
        {
            var text = new StringBuilder();
            await foreach (var update in client.CompleteChatStreamingAsync([new UserChatMessage(question)]))
            {
                foreach (var part in update.ContentUpdate) text.Append(part.Text);
            }
            return text.ToString();
        });
    Console.WriteLine(answer);
    host.Check(answer == "Your refund was issued.", "the streamed text reaches the app unchanged");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();

var response = host.EventsNamed("ai_response_received").SingleOrDefault();
var call = host.EventsNamed("ai_llm_response_received").SingleOrDefault();
host.Check(response is not null && call is not null, "one ai_response_received and one ai_llm_response_received");
if (response is not null && call is not null)
{
    host.Check(response.Str("response_status") == "success", "response_status is success");
    host.Check(response.Str("primary_provider") == "openai", "primary_provider is the served model's vendor, openai");
    host.Check(response.Str("primary_model") == "openai/gpt-4o-2024-08-06", "primary_model is the served model");
    host.Check(call.Str("requested_model") == "openrouter/auto", "requested_model is the router model the app asked for");
    host.Check(response.Num("total_cost_usd") == 0.00042, "total_cost_usd is OpenRouter's usage.cost");
    host.Check(response.Num("total_input_tokens") == 1000 && response.Num("total_output_tokens") == 100, "usage comes from the final usage chunk: 1000 in, 100 out");
}
host.Check(host.Requests.Count == 1 && host.Requests[0].Path.EndsWith("/chat/completions", StringComparison.Ordinal), "one streamed request");

return host.Finish(exitCode);
