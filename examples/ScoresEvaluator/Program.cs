// Evaluation scores: an evaluator configured once scores every successful answer (a code check and an LLM judge), and
// TrackScore sends a score given later, here a human review. Each score is one ai_interaction_scored event.
// `--check` replays fixed replies; `--live` calls OpenAI.
using System.Text.Json.Nodes;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.TestKit;

using var host = ExampleHost.Create(args);

// Runs after each successful answer is out; nothing waits for it. The judge's call goes straight over HttpClient, so
// it is never tracked as an interaction call.
var evaluator = new EvaluatorOptions
{
    Evaluate = async (turn, ct) =>
    {
        var answer = turn.Answer ?? "";
        var concise = new Score
        {
            EvaluationName = "concise",
            ScoreLabel = answer.Length <= 300 ? "pass" : "fail",
            ScoreValue = answer.Length,
            Evaluator = "code",
        };
        var verdict = await host.Chat.CompleteAsync(
            new JsonArray(ChatApi.Message("user", $"Is this answer to a shop customer helpful? Reply with exactly one of: unhelpful, helpful.\nMessage: {answer}")),
            ct: ct);
        var helpful = new Score
        {
            EvaluationName = "helpfulness",
            ScoreLabel = verdict.Text.Contains("unhelpful", StringComparison.OrdinalIgnoreCase) ? "unhelpful" : "helpful",
            Evaluator = "model",
        };
        return [concise, helpful];
    },
};
// Content capture is opt-in: with it on, a score's `explanation` is sent too. Review for PII before enabling it in production.
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.CaptureContent = CaptureContentPolicy.All;
    o.Evaluator = evaluator;
});
host.Script(
    Replies.Text("chatcmpl-1", "Standard shipping usually takes 3 to 5 business days.", 30, 12),
    Replies.Text("chatcmpl-judge", "helpful", 40, 2));

const string userId = "user_42";
const string anonymousId = "3f2b8c1e-7a4d-4e9b-b6c5-0d1e2f3a4b5c";
var conversationId = Guid.NewGuid().ToString();
const string question = "How long does standard shipping usually take?";
var exitCode = 0;
try
{
    var interactionId = await RudderStackAI.RunInteractionAsync(
        new InteractionOptions { UserId = userId, AnonymousId = anonymousId, ConversationId = conversationId, Feature = "scores_example", PromptText = question },
        async interaction =>
        {
            var result = await host.Chat.CompleteAsync(new JsonArray(ChatApi.Message("user", question)));
            interaction.RecordCall(result.ToLlmCall());
            Console.WriteLine(result.Text);
            interaction.End(new EndOptions { ResponseText = result.Text });
            return interaction.Id;
        });

    // Later, from your review tool: a support agent rates the answer 4 of 5.
    RudderStackAI.TrackScore(new TrackScoreOptions
    {
        InteractionId = interactionId,
        ConversationId = conversationId,
        UserId = userId,
        AnonymousId = anonymousId,
        Feature = "scores_example",
        EvaluationName = "agent_review",
        ScoreValue = 4,
        Evaluator = "human",
        Explanation = "Correct, but could link the shipping policy.",
    });
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

// FlushAsync waits for the evaluator, then flushes the RudderStack client. It never throws.
await host.FlushAsync();

var scores = host.EventsNamed("ai_interaction_scored");
var answerEvent = host.EventsNamed("ai_response_received");
host.Check(answerEvent.Count == 1, "one response event");
host.Check(scores.Count == 3, $"three scores (concise, helpfulness, agent_review), got {scores.Count}");
host.Check(host.Requests.Count == 2, "two model requests: the answer and the judge");
RecordedTrack? Score(string name) => scores.FirstOrDefault(s => s.Str("evaluation_name") == name);
host.Check(Score("concise") is { } c && c.Str("score_label") == "pass" && c.Str("evaluator") == "code" && c.Num("score_value") == 53, "concise: pass, code, length 53");
host.Check(Score("helpfulness") is { } h && h.Str("score_label") == "helpful" && h.Str("evaluator") == "model", "helpfulness: helpful, model");
host.Check(Score("agent_review") is { } a && a.Num("score_value") == 4 && a.Str("evaluator") == "human" && a.Str("explanation") is not null, "agent_review: 4, human, explanation captured");
host.Check(answerEvent.Count != 1 || scores.All(s => s.Str("interaction_id") == answerEvent[0].Str("interaction_id")), "every score joins the answer's interaction_id");
return host.Finish(exitCode);
