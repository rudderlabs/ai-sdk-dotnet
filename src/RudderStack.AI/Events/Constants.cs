using System.Collections.Frozen;

namespace RudderStack.AI;

/// <summary>The standard <c>action_type</c> values of <c>ai_user_action</c> (<see cref="TrackActionOptions.ActionType"/>).</summary>
public static class ActionTypes
{
    /// <summary>The user gave feedback (thumbs, rating, text).</summary>
    public const string FeedbackGiven = "feedback_given";

    /// <summary>The user took their feedback back.</summary>
    public const string FeedbackRetracted = "feedback_retracted";

    /// <summary>The user closed the feedback prompt without answering.</summary>
    public const string FeedbackDismissed = "feedback_dismissed";

    /// <summary>The user copied the answer.</summary>
    public const string CopiedResponse = "copied_response";

    /// <summary>The user shared the answer.</summary>
    public const string Shared = "shared";

    /// <summary>The user exported the answer.</summary>
    public const string Exported = "exported";

    /// <summary>The user reported the answer.</summary>
    public const string Reported = "reported";

    /// <summary>The user asked for the answer again.</summary>
    public const string Regenerated = "regenerated";

    /// <summary>The user accepted the answer or suggestion.</summary>
    public const string Accepted = "accepted";

    /// <summary>The user rejected the answer or suggestion.</summary>
    public const string Rejected = "rejected";

    /// <summary>The user edited the answer.</summary>
    public const string Edited = "edited";

    /// <summary>The user undid what the answer did.</summary>
    public const string Reverted = "reverted";

    /// <summary>The user followed a card or link in the answer (<c>card_kind</c>, <c>target_type</c>).</summary>
    public const string ClickedThrough = "clicked_through";

    internal static readonly FrozenSet<string> Known = FrozenSet.ToFrozenSet(
        [
            FeedbackGiven, FeedbackRetracted, FeedbackDismissed, CopiedResponse, Shared, Exported, Reported, Regenerated,
            Accepted, Rejected, Edited, Reverted, ClickedThrough,
        ],
        StringComparer.Ordinal);
}

/// <summary>Where the user met the AI (<c>surface</c>).</summary>
public static class Surfaces
{
    /// <summary>A web app.</summary>
    public const string Web = "web";

    /// <summary>A mobile app.</summary>
    public const string Mobile = "mobile";

    /// <summary>Slack.</summary>
    public const string Slack = "slack";

    /// <summary>Microsoft Teams.</summary>
    public const string Teams = "teams";

    /// <summary>Email.</summary>
    public const string Email = "email";

    /// <summary>An app inside ChatGPT.</summary>
    public const string ChatgptApp = "chatgpt_app";

    /// <summary>An app inside Claude.</summary>
    public const string ClaudeApp = "claude_app";

    /// <summary>An IDE.</summary>
    public const string Ide = "ide";

    /// <summary>A direct API call.</summary>
    public const string Api = "api";

    /// <summary>Anywhere else.</summary>
    public const string Other = "other";
}

/// <summary>Normalised provider service tiers (<c>service_tier</c>).</summary>
public static class ServiceTiers
{
    /// <summary>Batch processing.</summary>
    public const string Batch = "batch";

    /// <summary>Flex processing.</summary>
    public const string Flex = "flex";

    /// <summary>The default tier.</summary>
    public const string Standard = "standard";

    /// <summary>A priority or fast tier.</summary>
    public const string Fast = "fast";

    /// <summary>Any other tier.</summary>
    public const string Other = "other";
}

/// <summary>Kinds of attachment on a prompt (<c>attachment_types</c>).</summary>
public static class AttachmentTypes
{
    /// <summary>An image.</summary>
    public const string Image = "image";

    /// <summary>Audio.</summary>
    public const string Audio = "audio";

    /// <summary>Video.</summary>
    public const string Video = "video";

    /// <summary>A PDF.</summary>
    public const string Pdf = "pdf";

    /// <summary>Any other file.</summary>
    public const string File = "file";
}

/// <summary>How an answer ended (<c>response_status</c>).</summary>
public static class ResponseStatuses
{
    /// <summary>The answer finished.</summary>
    public const string Success = "success";

    /// <summary>The answer failed.</summary>
    public const string Error = "error";

    /// <summary>The answer timed out.</summary>
    public const string Timeout = "timeout";

    /// <summary>The user or app cancelled the answer.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The answer waits for something (<see cref="PauseReasons"/>).</summary>
    public const string Paused = "paused";

    /// <summary>The answer was cut off.</summary>
    public const string Incomplete = "incomplete";

    /// <summary>The answer was blocked (<see cref="BlockReasons"/>).</summary>
    public const string Blocked = "blocked";
}

/// <summary>What a paused answer waits for (<c>pause_reason</c>).</summary>
public static class PauseReasons
{
    /// <summary>A person must approve an action.</summary>
    public const string Approval = "approval";

    /// <summary>A person must give input.</summary>
    public const string HumanInput = "human_input";

    /// <summary>A tool runs elsewhere and its result comes later.</summary>
    public const string DeferredTool = "deferred_tool";

    /// <summary>The user must sign in or grant access.</summary>
    public const string AuthRequired = "auth_required";

    /// <summary>Anything else.</summary>
    public const string Other = "other";
}

/// <summary>Why an answer was blocked (<c>block_reason</c>).</summary>
public static class BlockReasons
{
    /// <summary>A guardrail stopped it.</summary>
    public const string Guardrail = "guardrail";

    /// <summary>A policy stopped it.</summary>
    public const string Policy = "policy";

    /// <summary>The request is not supported.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The run was skipped.</summary>
    public const string Skipped = "skipped";

    /// <summary>Anything else.</summary>
    public const string Other = "other";
}

/// <summary>The default classifier outcomes (<c>outcome</c>): did the answer give the user what they wanted?</summary>
public static class Outcomes
{
    /// <summary>The user got what they wanted.</summary>
    public const string Resolved = "resolved";

    /// <summary>Part of it.</summary>
    public const string Partial = "partial";

    /// <summary>Nothing useful.</summary>
    public const string Unresolved = "unresolved";

    /// <summary>Handed to a person.</summary>
    public const string Escalated = "escalated";

    /// <summary>The assistant cannot do what was asked.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>Cannot tell; also what an unknown outcome becomes.</summary>
    public const string Unclear = "unclear";

    internal static readonly string[] Defaults = [Resolved, Partial, Unresolved, Escalated, Unsupported, Unclear];
}
