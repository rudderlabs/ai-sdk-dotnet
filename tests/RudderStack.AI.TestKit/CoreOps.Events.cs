using System.Text.Json;

namespace RudderStack.AI.TestKit;

public static partial class CoreOps
{
    /// <summary>
    /// The <c>State</c> key of the most recently started interaction or task, as an <c>(Id, ConversationId)</c> tuple;
    /// <c>"$last"</c> in <c>track_*</c> options resolves to it.
    /// </summary>
    public const string LastKey = "core.last";

    private static void RegisterEvents(OpRegistry ops)
    {
        ops.Register("track_action", ["options"], Sync((ctx, s) =>
        {
            var o = Checked(s, "options", "action_type", "interaction_id", "conversation_id", "user_id", "anonymous_id", "action_details",
                "account_id", "on_behalf_of", "surface", "agent_version", "variant");
            RudderStackAI.TrackAction(new TrackActionOptions
            {
                ActionType = Text(o, "action_type"),
                InteractionId = Last(ctx, Text(o, "interaction_id"), conversation: false),
                ConversationId = Last(ctx, Text(o, "conversation_id"), conversation: true),
                ActionDetails = Map(o, "action_details"),
                UserId = Text(o, "user_id"),
                AnonymousId = Text(o, "anonymous_id"),
                AccountId = Text(o, "account_id"),
                OnBehalfOf = Text(o, "on_behalf_of"),
                Surface = Text(o, "surface"),
                AgentVersion = Text(o, "agent_version"),
                Variant = Text(o, "variant"),
            });
        }));
        ops.Register("track_score", ["options"], Sync((ctx, s) =>
        {
            var o = Checked(s, "options", "interaction_id", "conversation_id", "evaluation_name", "score_value", "score_label", "evaluator",
                "sampled", "explanation", "trigger", "user_id", "anonymous_id", "feature", "surface", "account_id", "on_behalf_of",
                "agent_version", "variant");
            RudderStackAI.TrackScore(new TrackScoreOptions
            {
                InteractionId = Last(ctx, Text(o, "interaction_id"), conversation: false),
                ConversationId = Last(ctx, Text(o, "conversation_id"), conversation: true),
                EvaluationName = Text(o, "evaluation_name"),
                ScoreValue = Number(o, "score_value"),
                ScoreLabel = Text(o, "score_label"),
                Evaluator = Text(o, "evaluator"),
                Sampled = Bool(o, "sampled"),
                Explanation = Text(o, "explanation"),
                Trigger = Text(o, "trigger"),
                UserId = Text(o, "user_id"),
                AnonymousId = Text(o, "anonymous_id"),
                Feature = Text(o, "feature"),
                Surface = Text(o, "surface"),
                AccountId = Text(o, "account_id"),
                OnBehalfOf = Text(o, "on_behalf_of"),
                AgentVersion = Text(o, "agent_version"),
                Variant = Text(o, "variant"),
            });
        }));
        ops.Register("track_limit_reached", ["options"], Sync((_, s) =>
        {
            var o = Checked(s, "options", "limit_type", "feature", "interaction_id", "conversation_id", "user_id", "anonymous_id",
                "account_id", "on_behalf_of", "surface", "agent_version", "variant");
            RudderStackAI.TrackLimitReached(new TrackLimitReachedOptions
            {
                LimitType = Text(o, "limit_type"),
                Feature = Text(o, "feature"),
                InteractionId = Text(o, "interaction_id"),
                ConversationId = Text(o, "conversation_id"),
                UserId = Text(o, "user_id"),
                AnonymousId = Text(o, "anonymous_id"),
                AccountId = Text(o, "account_id"),
                OnBehalfOf = Text(o, "on_behalf_of"),
                Surface = Text(o, "surface"),
                AgentVersion = Text(o, "agent_version"),
                Variant = Text(o, "variant"),
            });
        }));
    }

    // A fixture `classifier` config: `classify` is the fields it returns, or "throw"; `delay_ms` delays either.
    private static ClassifierOptions Classifier(JsonElement c)
    {
        var classify = c.GetProperty("classify");
        var delay = Int(c, "delay_ms") is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
        return new ClassifierOptions
        {
            Intents = c.TryGetProperty("intents", out var intents) ? [.. intents.EnumerateArray().Select(i => i.GetString()!)] : null,
            Outcomes = c.TryGetProperty("outcomes", out var outcomes) ? [.. outcomes.EnumerateArray().Select(i => i.GetString()!)] : null,
            Classify = async (_, ct) =>
            {
                if (delay is { } d) await Task.Delay(d, ct).ConfigureAwait(false);
                if (classify.ValueKind == JsonValueKind.String) throw new InvalidOperationException("classify failed");
                return new ClassifyResult { Intent = Text(classify, "intent"), Outcome = Text(classify, "outcome"), IntentSummary = Text(classify, "intent_summary") };
            },
        };
    }

    // A fixture `evaluator` config: the scores it returns for every turn, or "throw".
    private static EvaluatorOptions Evaluator(JsonElement e) => new()
    {
        Evaluate = (_, _) => e.ValueKind == JsonValueKind.String
            ? throw new InvalidOperationException("evaluate failed")
            : Task.FromResult<IReadOnlyList<Score>?>([.. e.GetProperty("scores").EnumerateArray().Select(s => new Score
            {
                EvaluationName = Text(s, "evaluation_name"),
                ScoreValue = Number(s, "score_value"),
                ScoreLabel = Text(s, "score_label"),
                Evaluator = Text(s, "evaluator"),
                Sampled = Bool(s, "sampled"),
                Explanation = Text(s, "explanation"),
            })]),
    };

    // The step's options object, refusing keys the driver does not map.
    private static JsonElement Checked(JsonElement step, string field, params string[] known)
    {
        var o = step.GetProperty(field);
        foreach (var p in o.EnumerateObject())
        {
            if (!known.Contains(p.Name)) throw new InvalidOperationException($"{field} key {p.Name} has no .NET driver");
        }
        return o;
    }

    // "$last": the ID (or conversation ID) of the most recently started interaction or task.
    private static string? Last(StepContext ctx, string? value, bool conversation) =>
        value != "$last" ? value
        : ctx.State.TryGetValue(LastKey, out var last) && last is ValueTuple<string, string> l
            ? conversation ? l.Item2 : l.Item1
            : throw new InvalidOperationException("$last needs an interaction or task started earlier in the case");
}
