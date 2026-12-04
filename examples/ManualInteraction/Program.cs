// Manual tracking with StartInteraction for a client the SDK has no wrapper for: plain HttpClient against an
// OpenAI-compatible Chat Completions endpoint (an in-house gateway, say). You report each model call and tool call
// yourself, then end the interaction. `--check` replays fixed replies offline; `--live` calls OpenAI.
using System.Diagnostics;
using System.Text.Json.Nodes;
using RudderStack.AI;
using RudderStack.AI.Examples;

using var host = ExampleHost.Create(args);
// Content capture is opt-in: review prompts and answers for PII before enabling it in production.
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.CaptureContent = CaptureContentPolicy.All;
});

host.Script(
    Replies.ToolCall("chatcmpl-1", "call_1", "lookup_order", """{"orderId":"1234"}""", 80, 20),
    Replies.Text("chatcmpl-2", "Order 1234 has shipped and arrives in 2 days.", 120, 15));

var tools = new JsonArray(new JsonObject
{
    ["type"] = "function",
    ["function"] = new JsonObject
    {
        ["name"] = "lookup_order",
        ["description"] = "Look up the status of an order by its number",
        ["parameters"] = JsonNode.Parse("""{"type":"object","properties":{"orderId":{"type":"string"}},"required":["orderId"]}"""),
    },
});

const string question = "Where is my order 1234?";
// Emits ai_user_prompt_created (held until the first recorded call). Identity: your user ID plus the anonymousId
// your browser SDK sent (placeholder values here).
var interaction = RudderStackAI.StartInteraction(new InteractionOptions
{
    UserId = "user_42",
    AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c",
    ConversationId = Guid.NewGuid().ToString(),
    Feature = "manual_example",
    Intent = "order_status",
    PromptText = question,
});

var exitCode = 0;
try
{
    var messages = new JsonArray(
        ChatApi.Message("system", "You are a concise support assistant. Use lookup_order."),
        ChatApi.Message("user", question));
    var reply = await host.Chat.CompleteAsync(messages, tools);
    interaction.RecordCall(reply.ToLlmCall());
    if (reply.ToolCalls.Count > 0)
    {
        messages.Add(reply.Message.DeepClone());
        // Tool calls are counted by ID, so a call reported twice is counted once.
        foreach (var call in reply.ToolCalls)
        {
            interaction.RecordToolCall(new ToolCall { Id = call["id"]!.GetValue<string>(), Name = call["function"]!["name"]!.GetValue<string>() });
        }
        foreach (var call in reply.ToolCalls)
        {
            var started = Stopwatch.GetTimestamp();
            var orderId = JsonNode.Parse(call["function"]!["arguments"]!.GetValue<string>())!["orderId"]!.GetValue<string>();
            var result = new JsonObject { ["orderId"] = orderId, ["status"] = "shipped", ["eta"] = "in 2 days" };
            interaction.RecordToolResult(new ToolResult { Id = call["id"]!.GetValue<string>(), DurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call["id"]!.DeepClone(), ["content"] = result.ToJsonString() });
        }
        reply = await host.Chat.CompleteAsync(messages, tools);
        interaction.RecordCall(reply.ToLlmCall());
    }
    Console.WriteLine(reply.Text);
    interaction.SetOutcome("answered");
    // Emits ai_response_received with the usage, latency and tool counts recorded above.
    interaction.End(new EndOptions { ResponseText = reply.Text });
}
catch (Exception ex)
{
    // Without a wrapper, the failure is yours to record: end with the matching status and type.
    interaction.End(new EndOptions { Status = RudderStackAI.StatusForError(ex), ErrorType = RudderStackAI.ErrorTypeForError(ex) });
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();
if (host.Live) Console.WriteLine($"Sent ai_user_prompt_created and ai_response_received for {interaction.Id}");

var prompts = host.EventsNamed("ai_user_prompt_created");
var responses = host.EventsNamed("ai_response_received");
host.Check(prompts.Count == 1 && responses.Count == 1, $"one prompt and one response event, got {prompts.Count} and {responses.Count}");
if (responses.Count == 1)
{
    var r = responses[0];
    host.Check(r.Str("response_status") == "success", "response_status is success");
    host.Check(r.Num("llm_call_count") == 2, "two model calls");
    host.Check(r.Num("tool_call_count") == 1, "one tool call, counted once by ID");
    host.Check(r.Num("total_input_tokens") == 200 && r.Num("total_output_tokens") == 35, "usage is summed over both calls");
    host.Check(r.Str("outcome") == "answered" && r.Str("intent") == "order_status", "outcome and intent are set");
    host.Check(r.Str("response_text") == "Order 1234 has shipped and arrives in 2 days.", "the answer text is captured");
}
return host.Finish(exitCode);
