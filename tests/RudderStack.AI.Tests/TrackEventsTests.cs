using System.Reflection;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class TrackEventsTests : IDisposable
{
    private readonly List<string> warnings = [];

    public TrackEventsTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    private static TrackActionOptions Feedback(IReadOnlyDictionary<string, object?> details) => new()
    {
        ActionType = ActionTypes.FeedbackGiven,
        InteractionId = "int_1",
        ConversationId = "conv_1",
        UserId = "u",
        ActionDetails = details,
    };

    private static JsonObject Details(Recorder recorder) => recorder.Named("ai_user_action").Single()["action_details"]!.AsObject();

    [Fact]
    public void TrackAction_FeedbackTextMaskedAndCaptureGated()
    {
        var recorder = Captured.Configure();
        var details = new Dictionary<string, object?>
        {
            ["feedback_type"] = "text",
            ["feedback_text"] = "mail me at jane@example.com",
            ["feedbackText"] = "same under another spelling",
        };

        RudderStackAI.TrackAction(Feedback(details));
        Assert.Equal("text", (string?)Details(recorder)["feedback_type"]);
        Assert.False(Details(recorder).ContainsKey("feedback_text"));
        Assert.False(Details(recorder).ContainsKey("feedbackText"));

        RudderStackAI.Configure(o => o.CaptureContent = CaptureContentPolicy.FromBoolean(true));
        RudderStackAI.TrackAction(Feedback(details));
        var captured = recorder.Named("ai_user_action")[1]["action_details"]!.AsObject();
        Assert.Equal("mail me at [email]", (string?)captured["feedback_text"]);

        // The feedback kind alone decides, ahead of the default.
        RudderStackAI.Configure(o => o.CaptureContent = new CaptureContentPolicy { Default = true, FeedbackText = false });
        RudderStackAI.TrackAction(Feedback(details));
        Assert.False(recorder.Named("ai_user_action")[2]["action_details"]!.AsObject().ContainsKey("feedback_text"));
    }

    [Fact]
    public async Task TrackAction_InsideInteraction_UsesTheInteractionsCaptureAndCookieSetting()
    {
        var recorder = Captured.Configure();
        var details = new Dictionary<string, object?> { ["feedback_text"] = "ok" };

        await RudderStackAI.RunInteractionAsync(
            new() { CaptureContent = CaptureContentPolicy.FromBoolean(true) },
            _ =>
            {
                RudderStackAI.TrackAction(Feedback(details));
                return Task.CompletedTask;
            });
        Assert.Equal("ok", (string?)recorder.Named("ai_user_action").Single()["action_details"]!["feedback_text"]);

        foreach (var cookies in new[] { false, true })
        {
            await RudderStackAI.RunInteractionAsync(
                new() { CookieHeader = "rl_anonymous_id=RS_ENC_v3_ImZpcnN0LWFub255bW91cy1pZCI%3D", IdentityFromCookies = cookies },
                _ =>
                {
                    RudderStackAI.TrackAction(new() { ActionType = ActionTypes.Shared, InteractionId = "i", ConversationId = "c" });
                    return Task.CompletedTask;
                });
        }
        var shared = recorder.Tracks.Where(t => (string?)t["event"] == "ai_user_action" && t["properties"]!["action_type"]!.ToString() == "shared").ToList();
        Assert.Equal(RudderStackAI.SystemAnonymousId, (string?)shared[0]["anonymousId"]);
        Assert.Equal("first-anonymous-id", (string?)shared[1]["anonymousId"]);
    }

    [Fact]
    public void TrackAction_ServerFeedbackOff_SendsNothing()
    {
        var recorder = Captured.Configure(o => o.ServerFeedback = false);

        RudderStackAI.TrackAction(Feedback(new Dictionary<string, object?>()));

        Assert.Empty(recorder.Tracks);
    }

    [Fact]
    public void TrackAction_MissingIdsOrWrongTypedDetails_DroppedWithWarning()
    {
        var recorder = Captured.Configure();

        RudderStackAI.TrackAction(new() { ActionType = ActionTypes.Shared, InteractionId = "i" });
        RudderStackAI.TrackAction(new()
        {
            ActionType = ActionTypes.ClickedThrough,
            InteractionId = "i",
            ConversationId = "c",
            ActionDetails = new Dictionary<string, object?> { ["card_kind"] = "", ["target_type"] = 5, ["feedback_type"] = "thumbs", ["feedback_value"] = 1 },
        });
        RudderStackAI.TrackAction(new() { ActionType = "custom_type", InteractionId = "i", ConversationId = "c" });
        RudderStackAI.TrackAction(new() { InteractionId = "i", ConversationId = "c" });

        var actions = recorder.Named("ai_user_action");
        Assert.Equal(3, actions.Count);
        Assert.False(actions[2].ContainsKey("action_type"));
        Assert.Equal(["feedback_type", "feedback_value"], [.. actions[0]["action_details"]!.AsObject().Select(p => p.Key).Order()]);
        Assert.Equal("custom_type", (string?)actions[1]["action_type"]);
        Assert.Contains(warnings, w => w.Contains("InteractionId and ConversationId are required", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("non-standard action_type", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("custom_type", StringComparison.Ordinal));
    }

    [Fact]
    public void TrackClassification_MapsLabelsAndDropsInvalidFields()
    {
        var recorder = Captured.Configure(o => o.Classifier = new ClassifierOptions
        {
            Classify = (_, _) => Task.FromResult<ClassifyResult?>(null),
            Intents = ["order_status"],
        });

        RudderStackAI.TrackClassification(new()
        {
            InteractionId = "i",
            ConversationId = "c",
            Intent = "refund",
            Outcome = "happy",
            IntentSummary = "Asked about jane@example.com. More.",
            ClassifierModel = "judge",
            ClassifierDurationMs = 640.4,
            ClassifierCostUsd = -1,
            Classifier = "robot",
        });
        RudderStackAI.TrackClassification(new() { InteractionId = "i", ConversationId = "c", Intent = "", Outcome = "resolved" });

        var p = Assert.Single(recorder.Named("ai_interaction_classified"));
        Assert.Equal("other", (string?)p["intent"]);
        Assert.Equal("unclear", (string?)p["outcome"]);
        Assert.Equal("Asked about [email].", (string?)p["intent_summary"]);
        Assert.Equal("model", (string?)p["classifier"]);
        Assert.Equal("judge", (string?)p["classifier_model"]);
        Assert.Equal(640, (long)p["classifier_duration_ms"]!);
        Assert.False(p.ContainsKey("classifier_cost_usd"));
        Assert.False(p.ContainsKey("classifier_cost_source"));
        Assert.Contains(warnings, w => w.Contains("invalid classifier_cost_usd", StringComparison.Ordinal));
    }

    [Fact]
    public void TrackClassification_MarksAppCostReported()
    {
        var recorder = Captured.Configure();
        RudderStackAI.TrackClassification(new()
        {
            InteractionId = "i",
            ConversationId = "c",
            Intent = "refund",
            Outcome = "resolved",
            ClassifierCostUsd = 0,
        });
        var properties = Assert.Single(recorder.Named("ai_interaction_classified"));
        Assert.Equal(0, (double?)properties["classifier_cost_usd"]);
        Assert.Equal("reported", (string?)properties["classifier_cost_source"]);
    }

    [Fact]
    public void TrackLimitReached_SendsScopeWithoutInteraction()
    {
        var recorder = Captured.Configure();

        using (RudderStackAI.UseContext(new() { UserId = "u", AccountId = "acct", Surface = Surfaces.Slack }))
        {
            RudderStackAI.TrackLimitReached(new() { LimitType = "credits" });
        }
        RudderStackAI.TrackLimitReached(new() { LimitType = "" });

        var track = Assert.Single(recorder.Tracks);
        Assert.Equal("u", (string?)track["userId"]);
        Assert.Equal(["account_id", "limit_type", "surface"], [.. track["properties"]!.AsObject().Select(p => p.Key).Order()]);
    }

    [Fact]
    public void TrackEvents_ThrowingClientOrBadOptions_NeverThrow()
    {
        var client = new TestClient { OnTrack = () => throw new InvalidOperationException("down") };
        RudderStackAI.Configure(o => o.Analytics = client);

        RudderStackAI.TrackAction(null!);
        RudderStackAI.TrackScore(null!);
        RudderStackAI.TrackClassification(null!);
        RudderStackAI.TrackLimitReached(null!);
        RudderStackAI.TrackLimitReached(new() { LimitType = "credits", Surface = "nowhere" });
    }

    public static TheoryData<string, string> Vocabularies() => new()
    {
        { nameof(ActionTypes), "/$defs/ai_user_action/properties/action_type" },
        { nameof(Surfaces), "/$defs/surface" },
        { nameof(ServiceTiers), "/$defs/service_tier" },
        { nameof(AttachmentTypes), "/$defs/ai_user_prompt_created/properties/attachment_types/items" },
        { nameof(ResponseStatuses), "/$defs/ai_response_received/properties/response_status" },
        { nameof(PauseReasons), "/$defs/ai_response_received/properties/pause_reason" },
        { nameof(BlockReasons), "/$defs/ai_response_received/properties/block_reason" },
    };

    [Theory]
    [MemberData(nameof(Vocabularies))]
    public void Constants_MatchTheSchemaEnums(string type, string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "ai-events-v0.4.schema.json")))!;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries)) node = node[part]!;
        var expected = node["enum"]!.AsArray().Select(v => (string)v!).Order().ToArray();

        var constants = typeof(RudderStackAI).Assembly.GetType($"RudderStack.AI.{type}")!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .Order()
            .ToArray();

        Assert.Equal(expected, constants);
    }

    [Fact]
    public void Outcomes_AreTheNodeDefaults() =>
        Assert.Equal(["resolved", "partial", "unresolved", "escalated", "unsupported", "unclear"], Outcomes.Defaults);
}
