using System.Text.Json.Nodes;

namespace RudderStack.AI;

// The turn an interaction keeps for the classifier and evaluator, and how their events are sent (Node's keepsText,
// keepPrompt/keepAnswer/keepMessages and the end of #end).
public sealed partial class Interaction
{
    // Kept in memory only while a classifier or evaluator is configured for this interaction; never sent.
    private string? keptPrompt;
    private string? keptAnswer;
    private object? keptMessages;

    /// <summary>The prompt, answer and messages kept for classification; all null unless <see cref="KeepsText"/> holds. For tests.</summary>
    internal (string? Prompt, string? Answer, object? Messages) KeptText
    {
        get
        {
            lock (gate) return (keptPrompt, keptAnswer, keptMessages);
        }
    }

    /// <summary>A classifier (for a classified interaction) or an evaluator is configured, and the interaction still collects text.</summary>
    internal bool KeepsText
    {
        get
        {
            lock (gate) return KeepsTextLocked();
        }
    }

    /// <summary>Sends <paramref name="labels"/> (a classification or score) as <paramref name="eventName"/> with this interaction's IDs and trigger. Never throws.</summary>
    internal void SendEvent(string eventName, JsonObject labels)
    {
        try
        {
            lock (gate)
            {
                if (Untracked) return;
                outbox.Enqueue(new Draft(eventName, RudderStackAI.Clock.GetUtcNow(), _ =>
                {
                    var p = EventBuilder.Base(info);
                    p["trigger"] = Trigger;
                    foreach (var (key, value) in labels.ToList())
                    {
                        labels.Remove(key);
                        p[key] = value;
                    }
                    return p;
                }));
                settled = true;
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, eventName, ex);
        }
        Drain();
    }

    // Under the lock, or on the constructor's only thread.
    private bool KeepsTextLocked()
    {
        if (ended || Untracked || pausedAt is not null) return false;
        var options = RudderStackAI.Options;
        return (Classify && options.Classifier is not null) || options.Evaluator is not null;
    }

    // The prompt: the first one wins.
    private void KeepPrompt(string? prompt)
    {
        if (prompt is null) return;
        lock (gate)
        {
            if (KeepsTextLocked()) keptPrompt ??= prompt;
        }
    }

    // A recorded call's messages (the latest wins) and answer text (the last non-empty one of a call that did not fail).
    private void KeepText(LlmCall call)
    {
        lock (gate)
        {
            if (!KeepsTextLocked()) return;
            if ((call.KeptMessages ?? call.InputMessages) is { } messages) keptMessages = messages;
            if (call.ErrorType is null && !string.IsNullOrEmpty(call.OutputText)) keptAnswer = call.OutputText;
        }
    }

    // Under the lock, at a final end: the turn to classify and score (successful answers only); nothing is kept afterwards.
    private TurnSnapshot? TakeText(bool success, string? responseText)
    {
        var options = RudderStackAI.Options;
        var snapshot = success && ((Classify && options.Classifier is not null) || options.Evaluator is not null)
            ? new TurnSnapshot(keptPrompt, responseText ?? keptAnswer, keptMessages, [.. tools.AllTools.Select(t => t.Name).OfType<string>().Where(n => n.Length > 0)])
            : null;
        DropText();
        return snapshot;
    }

    private void DropText()
    {
        keptPrompt = keptAnswer = null;
        keptMessages = null;
    }

    // After the answer is out: classification and evaluation run in the background (never blocking or throwing).
    private void ScheduleText(TurnSnapshot turn)
    {
        try
        {
            var options = RudderStackAI.Options;
            var queued = new List<Task>(2);
            if (Classify && options.Classifier is { } classifier && ClassifierRunner.Schedule(this, turn, classifier) is { } classified) queued.Add(classified);
            if (options.Evaluator is { } evaluator && EvaluatorRunner.Schedule(this, turn, evaluator) is { } evaluated) queued.Add(evaluated);
            if (queued.Count > 0) Volatile.Write(ref background, Task.WhenAll(queued));
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "classification", ex);
        }
    }
}
