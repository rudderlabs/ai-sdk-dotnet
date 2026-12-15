extern alias Rudder;

using System.Text.Json.Nodes;
using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// The product events an app sends itself (Node <c>actions.ts</c>, <c>score.ts</c>, <c>classify.ts</c>). Each never
/// throws: an event that cannot be made conformant is dropped with a warning.
/// </summary>
internal static class TrackEvents
{
    private static readonly string[] StringDetails = ["feedback_type", "feedback_text", "card_kind", "target_type"];

    internal static void Action(TrackActionOptions? o) => Guard("track_action", () =>
    {
        if (!RudderStackAI.Options.ServerFeedback)
        {
            DebugLog.Write("ai_user_action not sent: ServerFeedback is off");
            return;
        }
        o ??= new TrackActionOptions();
        var ctx = RudderStackAI.CurrentContext;
        var conversationId = Pick(o.ConversationId, ctx?.ConversationId);
        if (string.IsNullOrEmpty(o.InteractionId) || conversationId is null)
        {
            Warnings.Write("ai_user_action dropped: InteractionId and ConversationId are required");
            return;
        }
        // Custom action types are sent (the schema lists the standard ones), with a warning.
        if (o.ActionType is null || !ActionTypes.Known.Contains(o.ActionType)) Warnings.Write("non-standard action_type; sent as given");
        var p = new JsonObject { ["conversation_id"] = conversationId, ["interaction_id"] = o.InteractionId };
        if (o.ActionType is not null) p["action_type"] = o.ActionType;
        Put(p, "account_id", Pick(o.AccountId, ctx?.AccountId));
        Put(p, "on_behalf_of", Pick(o.OnBehalfOf, ctx?.OnBehalfOf));
        Put(p, "surface", Interaction.SurfaceOf(o.Surface) ?? Interaction.SurfaceOf(ctx?.Surface));
        Versions(p, o.AgentVersion, o.Variant, ctx);
        var report = new CaptureReport();
        if (o.ActionDetails is { } details && ActionDetails(details, report) is { Count: > 0 } kept) p["action_details"] = kept;
        Send("ai_user_action", p, o.UserId, o.AnonymousId, o.Analytics, o.Context, ctx, report);
    });

    internal static void Score(TrackScoreOptions? o) => Guard("track_score", () =>
    {
        o ??= new TrackScoreOptions();
        var ctx = RudderStackAI.CurrentContext;
        var conversationId = Pick(o.ConversationId, ctx?.ConversationId);
        if (string.IsNullOrEmpty(o.InteractionId) || conversationId is null)
        {
            Warnings.Write("ai_interaction_scored dropped: InteractionId and ConversationId are required");
            return;
        }
        if (EvaluatorRunner.Properties(o, CurrentCapture().ScoreExplanation, out var reason) is not { } score)
        {
            Warnings.Write($"ai_interaction_scored dropped: {reason}");
            return;
        }
        var p = Envelope(o.InteractionId, conversationId, o.Feature, o.Surface, o.AccountId, o.OnBehalfOf, o.AgentVersion, o.Variant, o.Trigger, ctx);
        Merge(p, score);
        Send("ai_interaction_scored", p, o.UserId, o.AnonymousId, o.Analytics, o.Context, ctx);
    });

    internal static void Classification(TrackClassificationOptions? o) => Guard("track_classification", () =>
    {
        o ??= new TrackClassificationOptions();
        var ctx = RudderStackAI.CurrentContext;
        var conversationId = Pick(o.ConversationId, ctx?.ConversationId);
        if (string.IsNullOrEmpty(o.InteractionId) || conversationId is null)
        {
            Warnings.Once("track-classification-ids", "ai_interaction_classified dropped: InteractionId and ConversationId are required");
            return;
        }
        if (string.IsNullOrEmpty(o.Intent))
        {
            Warnings.Once("track-classification-intent", "ai_interaction_classified dropped: Intent is required");
            return;
        }
        if (o.Outcome is null)
        {
            Warnings.Once("track-classification-outcome", "ai_interaction_classified dropped: Outcome is required");
            return;
        }
        var config = RudderStackAI.Options.Classifier;
        var labels = ClassifierRunner.Labels(o.Intent, o.Outcome, config?.Intents, config?.Outcomes);
        if (CurrentCapture().IntentSummary != false && ClassifierRunner.SummaryOf(o.IntentSummary) is { } summary) labels["intent_summary"] = summary;
        labels["classifier"] = o.Classifier == "custom" ? "custom" : "model";
        if (o.Classifier is not (null or "model" or "custom"))
        {
            Warnings.Once("track-classification-classifier", "ai_interaction_classified: invalid classifier dropped; using model");
        }
        Put(labels, "classifier_model", Pick(o.ClassifierModel, null));
        if (NonNegative(o.ClassifierDurationMs, "classifier_duration_ms") is { } duration) labels["classifier_duration_ms"] = (long)Math.Round(duration, MidpointRounding.AwayFromZero);
        if (NonNegative(o.ClassifierCostUsd, "classifier_cost_usd") is { } cost)
        {
            labels["classifier_cost_usd"] = cost;
            labels["classifier_cost_source"] = CostSource.Reported.Wire();
        }
        var p = Envelope(o.InteractionId, conversationId, o.Feature, o.Surface, o.AccountId, o.OnBehalfOf, o.AgentVersion, o.Variant, o.Trigger, ctx);
        Merge(p, labels);
        Send("ai_interaction_classified", p, o.UserId, o.AnonymousId, o.Analytics, o.Context, ctx);
    });

    internal static void LimitReached(TrackLimitReachedOptions? o) => Guard("track_limit_reached", () =>
    {
        o ??= new TrackLimitReachedOptions();
        if (Pick(o.LimitType, null) is not { } limitType)
        {
            Warnings.Write("ai_limit_reached dropped: LimitType is required");
            return;
        }
        var ctx = RudderStackAI.CurrentContext;
        var p = new JsonObject { ["limit_type"] = limitType };
        Put(p, "interaction_id", Pick(o.InteractionId, null));
        Put(p, "conversation_id", Pick(o.ConversationId, ctx?.ConversationId));
        Put(p, "feature", Pick(o.Feature, ctx?.Feature));
        Put(p, "surface", Interaction.SurfaceOf(o.Surface) ?? Interaction.SurfaceOf(ctx?.Surface));
        Put(p, "account_id", Pick(o.AccountId, ctx?.AccountId));
        Put(p, "on_behalf_of", Pick(o.OnBehalfOf, ctx?.OnBehalfOf));
        Versions(p, o.AgentVersion, o.Variant, ctx);
        Send("ai_limit_reached", p, o.UserId, o.AnonymousId, o.Analytics, o.Context, ctx);
    });

    // The capture in force: the current interaction's, else the configured one.
    private static ResolvedCapture CurrentCapture() =>
        RudderStackAI.CurrentInteraction?.Capture ?? CapturePolicyResolver.Resolve(RudderStackAI.Options.CaptureContent);

    // The conversation, interaction and scope fields score and classification events share.
    private static JsonObject Envelope(
        string interactionId, string conversationId, string? feature, string? surface, string? accountId, string? onBehalfOf,
        string? agentVersion, string? variant, string? trigger, AIContextValues? ctx)
    {
        var p = new JsonObject { ["conversation_id"] = conversationId, ["interaction_id"] = interactionId };
        Put(p, "feature", Pick(feature, ctx?.Feature));
        Put(p, "surface", Interaction.SurfaceOf(surface) ?? Interaction.SurfaceOf(ctx?.Surface));
        Put(p, "account_id", Pick(accountId, ctx?.AccountId));
        Put(p, "on_behalf_of", Pick(onBehalfOf, ctx?.OnBehalfOf));
        Versions(p, agentVersion, variant, ctx);
        if (trigger is "user" or "system") p["trigger"] = trigger;
        return p;
    }

    // Content names need their capture; the spec types four details as strings; feedback_text is masked.
    private static JsonObject? ActionDetails(IReadOnlyDictionary<string, object?> details, CaptureReport report)
    {
        var capture = CurrentCapture();
        var kept = ValueCapture.AppMap(details, key => !ContentProperties.DropContentProperty(key, capture), report);
        foreach (var key in StringDetails)
        {
            if (!kept.TryGetPropertyValue(key, out var value)) continue;
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (text is null || (text.Length == 0 && key is "card_kind" or "target_type"))
            {
                Warnings.Write($"action_details.{key} must be a string; dropped");
                kept.Remove(key);
            }
            else if (key == "feedback_text")
            {
                if (EventBuilder.Mask(text) is { } masked) kept[key] = masked;
                else kept.Remove(key);
            }
        }
        return kept;
    }

    private static void Send(
        string name, JsonObject properties, string? userId, string? anonymousId, IRudderAnalyticsClient? analytics,
        IReadOnlyDictionary<string, object?>? appContext, AIContextValues? ctx, CaptureReport? report = null)
    {
        // Cookies come only from the enclosing context (an interaction's own IdentityFromCookies included).
        var identity = IdentityResolver.Resolve(new IdentityInputs { UserId = userId, AnonymousId = anonymousId }, ctx);
        var context = MessageContext.Build(appContext ?? ctx?.Context, identity.SessionId, report ?? new CaptureReport());
        Emitter.Emit(
            new TrackEnvelope(name, properties, context, identity.UserId, identity.AnonymousId, RudderStackAI.Clock.GetUtcNow(), "", null),
            new EmitSource(Interaction: analytics, Context: ctx?.Analytics));
    }

    private static double? NonNegative(double? value, string name)
    {
        if (value is not { } v) return null;
        if (double.IsFinite(v) && v >= 0) return v;
        Warnings.Once($"track-classification-{name}", $"ai_interaction_classified: invalid {name} dropped");
        return null;
    }

    private static void Versions(JsonObject p, string? agentVersion, string? variant, AIContextValues? ctx)
    {
        Put(p, "agent_version", Pick(agentVersion, ctx?.AgentVersion));
        Put(p, "variant", Pick(variant, ctx?.Variant));
    }

    private static void Merge(JsonObject into, JsonObject from)
    {
        foreach (var (key, value) in from.ToList())
        {
            from.Remove(key);
            into[key] = value;
        }
    }

    private static string? Pick(string? own, string? fromContext) => InteractionState.NonEmpty(own) ?? InteractionState.NonEmpty(fromContext);

    private static void Put(JsonObject p, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value)) p[key] = value;
    }

    private static void Guard(string where, Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, where, ex);
        }
    }
}
