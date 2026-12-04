// The OpenAI .NET client with the RudderStack pipeline policy: a tool round inside RunInteractionAsync.
// AddRudderStack() on the client options is the only change to the app's own OpenAI code; every Chat Completions call
// is reported as one model call of the surrounding interaction. `--check` runs offline; `--live` calls OpenAI.
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI;
using OpenAI.Chat;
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

host.Script(
    Replies.ToolCall("chatcmpl-1", "call_1", "lookup_order", """{"orderId":"1234"}""", 80, 20),
    Replies.Text("chatcmpl-2", "Order 1234 has shipped and arrives in 2 days.", 120, 15));

var options = new OpenAIClientOptions { Endpoint = new Uri(host.BaseUrl), Transport = new HttpClientPipelineTransport(host.Http) }
    .AddRudderStack();
var client = new ChatClient(host.Chat.Model, new ApiKeyCredential(host.ApiKey), options);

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
            Feature = "openai_example",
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
                    // The tool calls the model asked for are counted from its answer; the result is yours to report.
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
host.Check(host.EventsNamed("ai_user_prompt_created").Count == 1, "one ai_user_prompt_created");
host.Check(response is not null, "one ai_response_received");
if (response is not null)
{
    host.Check(response.Str("response_status") == "success", "response_status is success");
    host.Check(response.Num("llm_call_count") == 2, "two model calls (the tool round and the answer)");
    host.Check(response.Num("tool_call_count") == 1, "one tool call");
    host.Check(response.Str("primary_provider") == "openai", "primary_provider is openai");
    host.Check(response.Num("total_input_tokens") == 200 && response.Num("total_output_tokens") == 35, "tokens are summed over both calls: 200 in, 35 out");
}
host.Check(host.Requests.Count == 2, "the mock saw two requests");

return host.Finish(exitCode);
