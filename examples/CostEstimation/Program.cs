// Cost: register your model prices once, and every ai_response_received carries total_cost_usd. EstimateCost prices the
// same usage yourself, for budgets or a what-if on another model. `--check` replays a fixed reply; `--live` calls OpenAI.
using System.Globalization;
using System.Text.Json.Nodes;
using RudderStack.AI;
using RudderStack.AI.Examples;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o => o.Analytics = host.Client);

// No prices ship with the package: use your own (USD per million tokens). A name also prices its dated versions
// (gpt-4.1-mini prices gpt-4.1-mini-2025-04-14), never a longer model name.
RudderStackAI.RegisterPrices(new Dictionary<string, ModelPrice>
{
    ["gpt-4.1-mini"] = new(0.4m, 1.6m, CacheReadPerMillion: 0.1m) { Provider = "openai" },
    ["gpt-4.1"] = new(2m, 8m, CacheReadPerMillion: 0.5m) { Provider = "openai" },
});
host.Script(Replies.Text("chatcmpl-1", "Standard shipping usually takes 3 to 5 business days.", 1000, 200, cached: 400));

static string Usd(double? cost) => cost is null ? "unpriced" : "$" + cost.Value.ToString("F8", CultureInfo.InvariantCulture);

double? cost = null, whatIf = null;
var exitCode = 0;
try
{
    var result = await RudderStackAI.RunInteractionAsync(
        new InteractionOptions { UserId = "user_42", AnonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c", ConversationId = Guid.NewGuid().ToString(), Feature = "cost_example" },
        async interaction =>
        {
            var chat = await host.Chat.CompleteAsync(new JsonArray(ChatApi.Message("user", "How long does standard shipping usually take?")));
            interaction.RecordCall(chat.ToLlmCall());
            interaction.End();
            return chat;
        });
    Console.WriteLine(result.Text);
    var call = result.ToLlmCall();
    // The same price lookup the SDK did for total_cost_usd.
    cost = RudderStackAI.EstimateCost(new CostInput { Provider = "openai", Model = call.Model, InputTokens = call.InputTokens, OutputTokens = call.OutputTokens, CachedInputTokens = call.CachedInputTokens });
    // What the same tokens would cost on a larger model.
    whatIf = RudderStackAI.EstimateCost(new CostInput { Provider = "openai", Model = "gpt-4.1", InputTokens = call.InputTokens, OutputTokens = call.OutputTokens, CachedInputTokens = call.CachedInputTokens });
    Console.WriteLine($"Cost on {call.Model}: {Usd(cost)}");
    Console.WriteLine($"Same tokens on gpt-4.1: {Usd(whatIf)}");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();
if (host.Live && exitCode == 0) Console.WriteLine("Sent ai_response_received with total_cost_usd");

var responses = host.EventsNamed("ai_response_received");
host.Check(responses.Count == 1, "one response event");
// 600 uncached input at 0.4, 400 cached at 0.1, 200 output at 1.6, per million; the same tokens on gpt-4.1: 2, 0.5 and 8.
host.Check(cost is { } c && Math.Abs(c - 0.0006) < 1e-12, $"EstimateCost on the served model is $0.0006, got {Usd(cost)}");
host.Check(whatIf is { } w && Math.Abs(w - 0.003) < 1e-12, $"the what-if on gpt-4.1 is $0.003, got {Usd(whatIf)}");
host.Check(responses.Count == 1 && cost is not null && Math.Abs((responses[0].Num("total_cost_usd") ?? -1) - cost.Value) < 1e-12, "total_cost_usd equals EstimateCost");
return host.Finish(exitCode);
