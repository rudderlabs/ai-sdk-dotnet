using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>Production evaluation after an answer (Node <c>score.ts</c>): the job, and the score as sent.</summary>
internal static class EvaluatorRunner
{
    internal const int ExplanationChars = 280;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly string[] EvaluatorKinds = ["model", "code", "human"];

    /// <summary>Queues the evaluation of a successful answer; the returned task settles when it is done (null: not queued).</summary>
    internal static Task? Schedule(Interaction interaction, TurnSnapshot snapshot, EvaluatorOptions config)
    {
        var built = ClassifierRunner.Build(snapshot);
        var turn = new EvaluationTurn
        {
            InteractionId = interaction.Id,
            ConversationId = interaction.ConversationId,
            Prompt = built.Prompt,
            Answer = built.Answer,
            ToolNames = built.ToolNames,
            History = built.History,
        };
        return BackgroundRunner.Enqueue(() => Run(interaction, turn, config));
    }

    /// <summary>The score's properties, or null with the reason it cannot be sent.</summary>
    internal static JsonObject? Properties(Score? score, bool captureExplanation, out string? reason)
    {
        reason = null;
        if (string.IsNullOrEmpty(score?.EvaluationName))
        {
            reason = "EvaluationName is required";
            return null;
        }
        if (score.Evaluator is null || !EvaluatorKinds.Contains(score.Evaluator))
        {
            reason = "Evaluator must be model, code or human";
            return null;
        }
        double? value = score.ScoreValue is { } v && double.IsFinite(v) ? v : null;
        var label = string.IsNullOrEmpty(score.ScoreLabel) ? null : score.ScoreLabel;
        if (value is null && label is null)
        {
            reason = "ScoreValue or ScoreLabel is required";
            return null;
        }
        var p = new JsonObject { ["evaluation_name"] = score.EvaluationName };
        if (value is { } number) p["score_value"] = number;
        if (label is not null) p["score_label"] = label;
        p["evaluator"] = score.Evaluator;
        if (score.Sampled is { } sampled) p["sampled"] = sampled;
        if (captureExplanation && ExplanationOf(score.Explanation) is { } explanation) p["explanation"] = explanation;
        return p;
    }

    // Masked, then capped at 280 code points; null when masking withholds it.
    private static string? ExplanationOf(string? raw)
    {
        if (raw is null || EventBuilder.Mask(raw) is not { } masked) return null;
        var text = ClassifierRunner.FirstCodePoints(masked.Trim(), ExplanationChars).Trim();
        return text.Length == 0 ? null : text;
    }

    private static async Task Run(Interaction interaction, EvaluationTurn turn, EvaluatorOptions config)
    {
        IReadOnlyList<Score>? scores;
        try
        {
            scores = await BackgroundRunner.WithTimeout(ct => config.Evaluate(turn, ct), Timeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.UserCallback, "evaluation", ex);
            return;
        }
        foreach (var score in scores ?? [])
        {
            if (Properties(score, interaction.Capture.ScoreExplanation, out var reason) is { } p) interaction.SendEvent("ai_interaction_scored", p);
            else Warnings.Write($"ai_interaction_scored dropped: {reason}");
        }
    }
}
