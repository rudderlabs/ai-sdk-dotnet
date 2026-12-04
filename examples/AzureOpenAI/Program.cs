// Azure OpenAI through Azure.AI.OpenAI: AddRudderStack() on AzureOpenAIClientOptions reports each call. The provider is
// azure.ai.openai, taken from the *.openai.azure.com host. `--check` runs offline; `--live` needs AZURE_OPENAI_ENDPOINT,
// AZURE_OPENAI_API_KEY and AZURE_OPENAI_DEPLOYMENT (plus the RudderStack variables, see examples/README.md).
using System.ClientModel;
using System.ClientModel.Primitives;
using Azure.AI.OpenAI;
using OpenAI.Chat;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.OpenAI;

using var host = ExampleHost.Create(args, needsOpenAI: false);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    // Content capture is opt-in: review prompts and answers for PII before enabling it in production.
    o.CaptureContent = CaptureContentPolicy.All;
});

host.Script(
    Replies.ToolCall("chatcmpl-1", "call_1", "lookup_order", """{"orderId":"1234"}""", 80, 20),
    Replies.Text("chatcmpl-2", "Order 1234 has shipped and arrives in 2 days.", 120, 15));

var endpoint = host.Live ? ExampleHost.Require("AZURE_OPENAI_ENDPOINT") : "https://example-resource.openai.azure.com/";
var key = host.Live ? ExampleHost.Require("AZURE_OPENAI_API_KEY") : "mock-key";
var deployment = host.Live ? ExampleHost.Require("AZURE_OPENAI_DEPLOYMENT") : "gpt-4.1-mini";

var options = new AzureOpenAIClientOptions { Transport = new HttpClientPipelineTransport(host.Http) }.AddRudderStack();
var client = new AzureOpenAIClient(new Uri(endpoint), new ApiKeyCredential(key), options).GetChatClient(deployment);

var completion = new ChatCompletionOptions();
completion.Tools.Add(ChatTool.CreateFunctionTool(
    "lookup_order",
    "Look up the status of an order by its number",
    BinaryData.FromString("""{"type":"object","properties":{"orderId":{"type":"string"}},"required":["orderId"]}""")));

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
            Feature = "azure_openai_example",
            PromptText = question,
        },
        async interaction =>
        {
            List<ChatMessage> messages = [new SystemChatMessage("You are a concise support assistant. Use lookup_order."), new UserChatMessage(question)];
            while (true)
            {
                var reply = (await client.CompleteChatAsync(messages, completion)).Value;
                if (reply.FinishReason != ChatFinishReason.ToolCalls) return reply.Content[0].Text;
                messages.Add(new AssistantChatMessage(reply));
                foreach (var call in reply.ToolCalls)
                {
                    interaction.RecordToolResult(new ToolResult { Id = call.Id });
                    messages.Add(new ToolChatMessage(call.Id, """{"status":"shipped","eta":"in 2 days"}"""));
                }
            }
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
    host.Check(response.Num("llm_call_count") == 2, "two model calls");
    host.Check(response.Num("tool_call_count") == 1, "one tool call");
    host.Check(response.Str("primary_provider") == "azure.ai.openai", "primary_provider is azure.ai.openai, from the Azure host");
    host.Check(response.Num("total_input_tokens") == 200 && response.Num("total_output_tokens") == 35, "tokens are summed: 200 in, 35 out");
}
host.Check(host.Requests.Count == 2 && host.Requests.All(r => r.Path.Contains("/openai/deployments/gpt-4.1-mini/chat/completions", StringComparison.Ordinal)), "both requests went to the deployment's Azure path");

return host.Finish(exitCode);
