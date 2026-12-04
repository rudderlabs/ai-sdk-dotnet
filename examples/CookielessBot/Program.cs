// A Slack bot handler and a nightly cron job: no browser, so no cookies and no anonymousId to forward. Each sets its
// identity and conversation explicitly; without them every event would fall back to the shared anonymousId `ai_system`
// and all bot traffic would look like one user. `--check` replays fixed replies; `--live` calls OpenAI.
using System.Text.Json.Nodes;
using RudderStack.AI;
using RudderStack.AI.Examples;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.CaptureContent = CaptureContentPolicy.All;
    // No browser cookies exist here; ignore any that a framework might hand over.
    o.IdentityFromCookies = false;
});
RudderStackAI.RegisterPrice(host.Chat.Model, new ModelPrice(0.4m, 1.6m) { Provider = "openai" });
host.Script(
    Replies.Text("chatcmpl-1", "Order 1234 left the warehouse yesterday; tracking shows it arrives tomorrow.", 45, 16),
    Replies.Text("chatcmpl-2", "14 tickets, 12 resolved. 2 are waiting on shipping.", 50, 14));

async Task<string> AskAsync(Interaction interaction, string text)
{
    var result = await host.Chat.CompleteAsync(new JsonArray(ChatApi.Message("user", text)));
    interaction.RecordCall(result.ToLlmCall());
    return result.Text;
}

/// <summary>Slack `app_mention` handler: the person who mentioned the bot is the user.</summary>
async Task<string> HandleSlackMentionAsync(SlackMention mention) =>
    await RudderStackAI.RunInteractionAsync(
        new InteractionOptions
        {
            UserId = mention.User,
            AccountId = mention.Team,
            ConversationId = $"slack:{mention.Team}:{mention.Channel}:{mention.ThreadTs ?? mention.Ts}",
            Feature = "support_bot",
            TriggerSource = "slack",
            PromptText = mention.Text,
        },
        async interaction =>
        {
            var answer = await AskAsync(interaction, mention.Text);
            interaction.End(new EndOptions { ResponseText = answer });
            return answer;
        });

/// <summary>Nightly digest per workspace: the system is the actor, scoped to the workspace.</summary>
async Task<string> RunDailyDigestAsync(string workspace, string date) =>
    // A top-level task flushes the RudderStack client when it ends, so the cron process can exit.
    await RudderStackAI.RunTaskAsync(
        "daily-digest",
        new TaskOptions
        {
            AnonymousId = $"workspace:{workspace}",
            AccountId = workspace,
            ConversationId = $"digest:{workspace}:{date}",
            TriggerSource = "schedule",
        },
        async task =>
        {
            var answer = await AskAsync(task, $"Write the support digest for {date}: 14 tickets, 12 resolved, 2 waiting on shipping.");
            task.End(new EndOptions { ResponseText = answer });
            return answer;
        });

var mention = new SlackMention("T024BE7LD", "U024BE7LH", "C024BE91L", "1760432400.000200", "1760432400.000100", "Where is order 1234? It was due yesterday.");
var exitCode = 0;
try
{
    Console.WriteLine(await HandleSlackMentionAsync(mention));
    Console.WriteLine(await RunDailyDigestAsync("T024BE7LD", "2026-10-14"));
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AI request failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();

var responses = host.EventsNamed("ai_response_received");
host.Check(responses.Count == 2, $"two response events, got {responses.Count}");
var slack = responses.FirstOrDefault(r => r.Str("trigger_source") == "slack");
var digest = responses.FirstOrDefault(r => r.Str("task_name") == "daily-digest");
host.Check(slack is not null && digest is not null, "a Slack interaction and a digest task");
if (slack is not null && digest is not null)
{
    host.Check(slack.UserId == "U024BE7LH" && slack.Str("account_id") == "T024BE7LD", "the Slack user is the userId, the team the account");
    host.Check(slack.Str("conversation_id") == "slack:T024BE7LD:C024BE91L:1760432400.000100", "the conversation is the Slack thread");
    host.Check(digest.UserId is null && digest.AnonymousId == "workspace:T024BE7LD", "the digest's actor is the workspace's system anonymousId, not ai_system");
    host.Check(digest.Str("conversation_id") == "digest:T024BE7LD:2026-10-14" && digest.Str("trigger_source") == "schedule", "the digest has its own conversation and is scheduled");
}
host.Check(responses.All(r => r.AnonymousId != RudderStackAI.SystemAnonymousId), "no event falls back to the shared ai_system anonymousId");
return host.Finish(exitCode);

internal sealed record SlackMention(string Team, string User, string Channel, string Ts, string? ThreadTs, string Text);
