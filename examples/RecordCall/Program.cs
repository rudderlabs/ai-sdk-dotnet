// Manual instrumentation for a provider the SDK does not wrap: a plain HttpClient call reported with
// interaction.RecordCall() and priced with RegisterPrice(). `--check` replays a fixed reply; `--live` calls OpenAI.
using RudderStack.AI;
using RudderStack.AI.Examples;
using System.Text.Json.Nodes;

using var host = ExampleHost.Create(args);
// Content capture is opt-in: review prompts and answers for PII before enabling it in production.
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.CaptureContent = CaptureContentPolicy.All;
});

const string provider = "openai"; // the name the SDKs use (spec/fixtures/providers-v0.1.json)
// No prices ship with the library: register your own (USD per million tokens).
RudderStackAI.RegisterPrice(host.Chat.Model, new ModelPrice(0.4m, 1.6m) { Provider = provider });

host.Script(Replies.Text("chatcmpl-1", "Standard shipping usually takes 3 to 5 business days.", 40, 12));

const string question = "How long does standard shipping usually take?";
var exitCode = 0;
try
{
    await RudderStackAI.RunInteractionAsync(
        new InteractionOptions
        {
            UserId = "user_42",
            AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c",
            ConversationId = Guid.NewGuid().ToString(),
            Feature = "record_call_example",
            PromptText = question,
        },
        async interaction =>
        {
            ChatResult result;
            try
            {
                result = await host.Chat.CompleteAsync(new JsonArray(
                    ChatApi.Message("system", "You are a concise support assistant for an online shop."),
                    ChatApi.Message("user", question)));
            }
            catch (Exception ex)
            {
                // A failed call is recorded too: it ends the answer as response_status: error.
                interaction.RecordCall(new LlmCall { Provider = provider, Model = host.Chat.Model, ErrorType = RudderStackAI.ErrorTypeForError(ex) });
                throw;
            }
            interaction.RecordCall(result.ToLlmCall(provider));
            Console.WriteLine(result.Text);
            interaction.End(new EndOptions { ResponseText = result.Text });
        });
}
catch (Exception ex)
{
    // The failure is already recorded: ai_response_received carries response_status and error_type.
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();
if (host.Live && exitCode == 0) Console.WriteLine("Sent ai_user_prompt_created and ai_response_received");

var responses = host.EventsNamed("ai_response_received");
host.Check(host.EventsNamed("ai_user_prompt_created").Count == 1 && responses.Count == 1, "one prompt and one response event");
if (responses.Count == 1)
{
    var r = responses[0];
    host.Check(r.Str("response_status") == "success", "response_status is success");
    host.Check(r.Str("primary_provider") == "openai", "the provider is the one recorded");
    host.Check(r.Num("llm_call_count") == 1 && r.Num("total_input_tokens") == 40 && r.Num("total_output_tokens") == 12, "usage is the recorded call's");
    // 40 * 0.4 / 1e6 + 12 * 1.6 / 1e6
    host.Check(Math.Abs((r.Num("total_cost_usd") ?? -1) - 0.0000352) < 1e-12, "total_cost_usd comes from the registered price");
}
return host.Finish(exitCode);
