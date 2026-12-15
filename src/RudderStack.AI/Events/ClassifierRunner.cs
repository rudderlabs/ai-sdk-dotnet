using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>What an interaction kept of its turn for classification and evaluation (never sent).</summary>
/// <param name="Prompt">The prompt, if known.</param>
/// <param name="Answer">The answer text, if known.</param>
/// <param name="Messages">The latest request's messages, in any provider shape.</param>
/// <param name="ToolNames">The names of the tools called.</param>
internal sealed record TurnSnapshot(string? Prompt, string? Answer, object? Messages, IReadOnlyList<string> ToolNames);

/// <summary>The turn built for a classifier or evaluator.</summary>
internal sealed record BuiltTurn(string? Prompt, string? Answer, IReadOnlyList<string> ToolNames, IReadOnlyList<TurnMessage> History);

/// <summary>Intent classification after an answer (Node <c>classify.ts</c>): the turn, the labels, the summary and the job.</summary>
internal static partial class ClassifierRunner
{
    /// <summary>Turn text sent to the classifier, whatever the conversation's length.</summary>
    internal const int TurnCharCap = 12_000;
    internal const int SummaryWords = 25;
    internal const int SummaryChars = 280;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Queues the classification of a successful answer; the returned task settles when it is done (null: not queued).</summary>
    internal static Task? Schedule(Interaction interaction, TurnSnapshot snapshot, ClassifierOptions config)
    {
        var turn = Build(snapshot);
        if (string.IsNullOrEmpty(turn.Prompt) && string.IsNullOrEmpty(turn.Answer))
        {
            Warnings.Once(
                "classify-no-text",
                "intent classification needs prompt or answer text (PromptText, or a recorded answer); interactions without either are left unclassified",
                BackgroundRunner.DropWarningEvery);
            return null;
        }
        var classify = new ClassifyTurn
        {
            InteractionId = interaction.Id,
            ConversationId = interaction.ConversationId,
            Prompt = turn.Prompt,
            Answer = turn.Answer,
            ToolNames = turn.ToolNames,
            History = turn.History,
            Intents = config.Intents,
            Outcomes = config.Outcomes ?? Outcomes.Defaults,
        };
        return BackgroundRunner.Enqueue(() => Run(interaction, classify, config));
    }

    /// <summary>The turn within <see cref="TurnCharCap"/>: prompt and answer first, then the most recent history.</summary>
    internal static BuiltTurn Build(TurnSnapshot snapshot)
    {
        var messages = TextMessages(snapshot.Messages);
        var promptIndex = messages.FindLastIndex(m => m.Role == "user");
        var prompt = snapshot.Prompt ?? (promptIndex >= 0 ? messages[promptIndex].Content : null);
        var earlier = (promptIndex >= 0 ? messages.Take(promptIndex) : messages).Where(m => m.Role != "system").ToList();
        var third = TurnCharCap / 3;
        var clippedPrompt = prompt is null ? null : Clip(prompt, third);
        var answer = snapshot.Answer is null ? null : Clip(snapshot.Answer, third);
        var budget = TurnCharCap - (clippedPrompt?.Length ?? 0) - (answer?.Length ?? 0);
        var history = new List<TurnMessage>();
        for (var i = earlier.Count - 1; i >= 0 && budget > 0; i--)
        {
            var content = Clip(earlier[i].Content, budget);
            history.Insert(0, earlier[i] with { Content = content });
            budget -= content.Length;
        }
        return new BuiltTurn(clippedPrompt, answer, [.. snapshot.ToolNames.Distinct(StringComparer.Ordinal)], history);
    }

    /// <summary>Keeps the start and the end of a long text.</summary>
    internal static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        var head = (int)Math.Ceiling((max - 1) / 2.0);
        return $"{text[..head]}…{text[(text.Length - (max - 1 - head))..]}";
    }

    /// <summary>
    /// The intent and outcome as sent: an intent outside the configured list is <c>other</c>, an outcome outside the
    /// outcomes <c>unclear</c>.
    /// </summary>
    internal static JsonObject Labels(string? intent, string? outcome, IReadOnlyList<string>? intents, IReadOnlyList<string>? outcomes) => new()
    {
        ["intent"] = !string.IsNullOrEmpty(intent) && (intents is null || intents.Contains(intent)) ? intent : "other",
        ["outcome"] = outcome is not null && (outcomes ?? Outcomes.Defaults).Contains(outcome) ? outcome : Outcomes.Unclear,
    };

    /// <summary>
    /// <c>intent_summary</c> as sent: one sentence of at most 25 words and 280 code points, masked, and withheld (null)
    /// when it still matches a sensitive pattern or masking fails.
    /// </summary>
    internal static string? SummaryOf(string? raw)
    {
        if (raw is null) return null;
        // Masked first, so a token longer than what it replaced cannot push the summary over the limit.
        if (EventBuilder.Mask(raw) is not { } masked) return null;
        var text = Whitespace().Replace(masked, " ").Trim();
        if (Sentence().Match(text) is { Success: true } sentence) text = sentence.Value;
        var words = text.Split(' ');
        if (words.Length > SummaryWords) text = string.Join(' ', words.Take(SummaryWords));
        text = FirstCodePoints(text, SummaryChars).Trim();
        return text.Length == 0 || HasSensitive(text) ? null : text;
    }

    /// <summary>The first <paramref name="max"/> code points of <paramref name="text"/> (the schema's maxLength counts code points).</summary>
    internal static string FirstCodePoints(string text, int max)
    {
        var builder = new StringBuilder();
        var n = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (n++ == max) break;
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }

    // Whether any built-in pattern matches; text that cannot be checked counts as sensitive.
    private static bool HasSensitive(string text) => Redactor.MaskWith(RedactionRules.BuiltIn, text) is not { } masked || masked != text;

    private static async Task Run(Interaction interaction, ClassifyTurn turn, ClassifierOptions config)
    {
        var started = RudderStackAI.Clock.GetTimestamp();
        ClassifyResult? result;
        try
        {
            result = await BackgroundRunner.WithTimeout(ct => config.Classify(turn, ct), config.Timeout ?? DefaultTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.UserCallback, "classification", ex);
            return;
        }
        if (result is null)
        {
            ErrorReporter.Report(ErrorKind.UserCallback, "classification", new InvalidOperationException("the classifier returned no result"));
            return;
        }
        var labels = Labels(result.Intent, result.Outcome, config.Intents, config.Outcomes);
        // Only an explicit CaptureContent.IntentSummary = false withholds it (unset: sent as before the policy).
        if (interaction.Capture.IntentSummary != false && SummaryOf(result.IntentSummary) is { } summary) labels["intent_summary"] = summary;
        labels["classifier"] = result.ModelBacked ? "model" : "custom";
        if (!string.IsNullOrEmpty(result.ClassifierModel)) labels["classifier_model"] = result.ClassifierModel;
        labels["classifier_duration_ms"] = (long)Math.Round(RudderStackAI.Clock.GetElapsedTime(started).TotalMilliseconds, MidpointRounding.AwayFromZero);
        if (result.ClassifierCost is { } cost)
        {
            labels["classifier_cost_usd"] = (double)cost.CostUsd;
            labels["classifier_cost_source"] = cost.Source.Wire();
        }
        interaction.SendEvent("ai_interaction_classified", labels);
    }

    // Chat messages as role + text, from OpenAI, Anthropic, Responses or AI-SDK style shapes. Tool messages and non-text parts are left out.
    private static List<TurnMessage> TextMessages(object? raw)
    {
        if (raw is string s) return s.Length == 0 ? [] : [new TurnMessage("user", s)];
        if (raw is null) return [];
        JsonNode? node;
        try
        {
            node = ValueCapture.Capture(raw, new CaptureBudget());
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "classification", ex);
            return [];
        }
        var messages = new List<TurnMessage>();
        if (node is not JsonArray array) return messages;
        foreach (var item in array)
        {
            if (item is not JsonObject m || m["role"] is not JsonValue r || !r.TryGetValue<string>(out var role) || role is "" or "tool" or "function") continue;
            role = role switch { "human" or "generic" => "user", "ai" => "assistant", _ => role };
            // GenAI messages ({ role, parts }) carry their text in `parts`, other shapes in `content`.
            var content = (m["content"] ?? m["parts"]) switch
            {
                JsonArray parts => string.Join('\n', parts.Select(PartText).Where(t => t.Length > 0)),
                JsonValue v when v.TryGetValue<string>(out var text) => text,
                _ => "",
            };
            if (content.Length > 0) messages.Add(new TurnMessage(role, content));
        }
        return messages;
    }

    // Text parts only: tool calls and tool results stay out of the classifier's input.
    private static string PartText(JsonNode? part)
    {
        if (part is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (part is not JsonObject o) return "";
        var type = o["type"] is JsonValue t && t.TryGetValue<string>(out var name) ? name : "";
        return (o["text"] ?? o["content"]) is JsonValue x && x.TryGetValue<string>(out var text) && !type.Contains("tool", StringComparison.Ordinal) && type != "reasoning" ? text : "";
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^.*?[.!?](?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex Sentence();
}
