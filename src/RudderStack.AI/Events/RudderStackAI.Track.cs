namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>
    /// Sends <c>ai_user_action</c> for something a user did with an answer, typically from a feedback endpoint. Never
    /// throws: an event with no <see cref="TrackActionOptions.InteractionId"/> or conversation ID is dropped with a warning.
    /// Sends nothing with <see cref="AIOptions.ServerFeedback"/> off. Never sets <c>source</c>: a server copy has none.
    /// </summary>
    /// <example>
    /// <code>
    /// RudderStackAI.TrackAction(new()
    /// {
    ///     UserId = userId, InteractionId = interactionId, ConversationId = conversationId,
    ///     ActionType = ActionTypes.FeedbackGiven,
    ///     ActionDetails = new Dictionary&lt;string, object?&gt; { ["feedback_type"] = "thumbs", ["feedback_value"] = 1 },
    /// });
    /// </code>
    /// </example>
    /// <param name="o">The action.</param>
    public static void TrackAction(TrackActionOptions o) => TrackEvents.Action(o);

    /// <summary>
    /// Sends <c>ai_interaction_scored</c> for a score from elsewhere: a human review, an offline judge. Never throws: a
    /// score that cannot be made conformant (no interaction or conversation ID, no <see cref="Score.EvaluationName"/>, an
    /// invalid <see cref="Score.Evaluator"/>, or neither value nor label) is dropped with a warning.
    /// </summary>
    /// <example>
    /// <code>
    /// RudderStackAI.TrackScore(new()
    /// {
    ///     InteractionId = interactionId, ConversationId = conversationId,
    ///     EvaluationName = "helpfulness", ScoreValue = 4, Evaluator = "human",
    /// });
    /// </code>
    /// </example>
    /// <param name="o">The score.</param>
    public static void TrackScore(TrackScoreOptions o) => TrackEvents.Score(o);

    /// <summary>
    /// Sends <c>ai_interaction_classified</c> from your own pipeline, for any interaction, including ended, errored or
    /// cancelled ones. No open interaction or <see cref="AIOptions.Classifier"/> is needed. Never throws: missing IDs, an
    /// empty intent or no outcome drop the event with a one-time warning.
    /// </summary>
    /// <example>
    /// <code>
    /// RudderStackAI.TrackClassification(new()
    /// {
    ///     InteractionId = interactionId, ConversationId = conversationId, Intent = "refund_request", Outcome = Outcomes.Resolved,
    /// });
    /// </code>
    /// </example>
    /// <param name="o">The classification.</param>
    public static void TrackClassification(TrackClassificationOptions o) => TrackEvents.Classification(o);

    /// <summary>
    /// Sends <c>ai_limit_reached</c> when a user or account hits a usage limit of your AI feature (credits, messages, a
    /// rate limit you enforce). Never throws: without <see cref="TrackLimitReachedOptions.LimitType"/> the event is dropped
    /// with a warning. Provider rate limits are not this event: they are <c>error_type: rate_limit</c> on the answer.
    /// </summary>
    /// <example>
    /// <code>
    /// RudderStackAI.TrackLimitReached(new() { UserId = userId, AccountId = accountId, LimitType = "credits", Feature = "support_bot" });
    /// </code>
    /// </example>
    /// <param name="o">The limit.</param>
    public static void TrackLimitReached(TrackLimitReachedOptions o) => TrackEvents.LimitReached(o);
}
