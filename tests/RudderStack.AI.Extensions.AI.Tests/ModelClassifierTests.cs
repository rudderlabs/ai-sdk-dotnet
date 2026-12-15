using System.Text.Json;
using Microsoft.Extensions.AI;
using RudderStack.AI.TestKit;
using Xunit;
using static RudderStack.AI.Extensions.AI.Tests.Harness;

namespace RudderStack.AI.Extensions.AI.Tests;

public sealed class ModelClassifierTests : IDisposable
{
    public ModelClassifierTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("registered")]
    [InlineData("default")]
    public async Task ModelClassifier_LabelsTurn_SendsModelCostAndStaysUntracked(string source)
    {
        using var llm = new MockLlmHandler();
        var tracked = OpenAiOver(llm).AsBuilder().UseRudderStack().Build();
        var recorder = Configure(o =>
        {
            o.Classifier = ClassifierOptions.FromChatClient(tracked, "gpt-4.1-mini", intents: ["refund_request", "order_status"], intentSummary: true);
        });
        if (source == "registered")
        {
            RudderStackAI.RegisterPrice("gpt-4.1-mini", new ModelPrice(1_000_000, 2_000_000));
        }
        else
        {
            using var defaults = JsonDocument.Parse("""[{"provider":"openai","model":"gpt-4.1-mini","input_per_mtok":1000000,"output_per_mtok":2000000}]""");
            PriceRegistry.SetDefaultPrices(defaults.RootElement);
        }
        llm.Script(
            "openai.chat",
            Text("c1", "Refund started."),
            Text(
                "c2",
                """{"intent":"refund_request","outcome":"resolved","intent_summary":"The user asked for a refund."}""",
                usage: """{"prompt_tokens":100,"completion_tokens":20,"total_tokens":120}"""));

        await RudderStackAI.RunInteractionAsync(
            new() { UserId = "u" },
            _ => tracked.GetResponseAsync(
                [new(ChatRole.User, "Where is my parcel?"), new(ChatRole.Assistant, "In transit."), new(ChatRole.User, "Refund my order please")],
                cancellationToken: Ct));
        await RudderStackAI.FlushAsync(ct: Ct);

        var labels = Assert.Single(recorder.Named("ai_interaction_classified"));
        Assert.Equal("refund_request", (string?)labels["intent"]);
        Assert.Equal("resolved", (string?)labels["outcome"]);
        Assert.Equal("model", (string?)labels["classifier"]);
        Assert.Equal("gpt-4.1-mini", (string?)labels["classifier_model"]);
        Assert.Equal(140, (double)labels["classifier_cost_usd"]!, 6);
        Assert.Equal(source, (string?)labels["classifier_cost_source"]);
        Assert.NotNull(labels["classifier_duration_ms"]);
        Assert.Equal("The user asked for a refund.", (string?)labels["intent_summary"]);
        // The classifier's own call is not part of the answer.
        Assert.Equal(1, (long)recorder.Response()["llm_call_count"]!);
        Assert.Equal(2, llm.Requests.Count);
        Assert.Contains("refund_request", llm.Requests[1].Body, StringComparison.Ordinal);
        // The prompt and the earlier messages come from the call's messages.
        Assert.Contains("<user_prompt>Refund my order please</user_prompt>", llm.Requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("[assistant] In transit.", llm.Requests[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelClassifier_WithoutIntentSummary_OmitsIt()
    {
        using var llm = new MockLlmHandler();
        var recorder = Configure(o => o.Classifier = ClassifierOptions.FromChatClient(OpenAiOver(llm), "gpt-4.1-mini", intents: ["refund_request"]));
        llm.Script(
            "openai.chat",
            Text("c1", "Refund started."),
            Text("c2", """{"intent":"refund_request","outcome":"resolved","intent_summary":"Not asked for."}"""));

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => OpenAiOver(llm).AsBuilder().UseRudderStack().Build().GetResponseAsync("Refund me", cancellationToken: Ct));
        await RudderStackAI.FlushAsync(ct: Ct);

        var labels = Assert.Single(recorder.Named("ai_interaction_classified"));
        Assert.Equal("refund_request", (string?)labels["intent"]);
        Assert.False(labels.ContainsKey("intent_summary"));
    }
}
