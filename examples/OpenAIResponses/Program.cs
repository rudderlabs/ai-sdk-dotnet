// The OpenAI Responses API through the same RudderStack pipeline policy as Chat Completions: AddRudderStack() on the
// client options reports each CreateResponse call as one model call. `--check` runs offline; `--live` calls OpenAI.
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI;
using OpenAI.Responses;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.OpenAI;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    // Content capture is opt-in: review prompts and answers for PII before enabling it in production.
    o.CaptureContent = CaptureContentPolicy.All;
});

host.ScriptRoute("openai.responses", """
    {"json":{"id":"resp_1","object":"response","created_at":1767225600,"status":"completed","model":"gpt-4.1-mini-2025-04-14",
      "output":[{"type":"message","id":"msg_1","status":"completed","role":"assistant",
        "content":[{"type":"output_text","text":"Order 1234 has shipped and arrives in 2 days.","annotations":[]}]}],
      "usage":{"input_tokens":64,"output_tokens":14,"total_tokens":78,"input_tokens_details":{"cached_tokens":0},"output_tokens_details":{"reasoning_tokens":0}}}}
    """);

var options = new OpenAIClientOptions { Endpoint = new Uri(host.BaseUrl), Transport = new HttpClientPipelineTransport(host.Http) }
    .AddRudderStack();
var client = new OpenAIResponseClient(host.Chat.Model, new ApiKeyCredential(host.ApiKey), options);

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
            Feature = "openai_responses_example",
            PromptText = question,
        },
        async _ =>
        {
            var response = (await client.CreateResponseAsync(question)).Value;
            return response.GetOutputText();
        });
    Console.WriteLine(answer);
    host.Check(answer.Contains("shipped", StringComparison.Ordinal), "the answer is the scripted reply");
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
    host.Check(response.Num("llm_call_count") == 1, "one model call");
    host.Check(response.Str("primary_provider") == "openai", "primary_provider is openai");
    host.Check(response.Num("total_input_tokens") == 64 && response.Num("total_output_tokens") == 14, "usage is read from the Responses shape: 64 in, 14 out");
}
host.Check(host.Requests.Count == 1 && host.Requests[0].Path.EndsWith("/responses", StringComparison.Ordinal), "one request to /responses");

return host.Finish(exitCode);
