// A scheduled job with no UI. RunTaskAsync runs it as a system-triggered interaction for a customer account; a nested
// task (a sub-agent) chains to it automatically. `--check` replays fixed replies; `--live` calls OpenAI.
using System.Text.Json.Nodes;
using RudderStack.AI;
using RudderStack.AI.Examples;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o => o.Analytics = host.Client);
RudderStackAI.RegisterPrice(host.Chat.Model, new ModelPrice(0.4m, 1.6m, CacheReadPerMillion: 0.1m) { Provider = "openai" });
host.Script(
    Replies.Text("chatcmpl-1", "Checkout errors are the most urgent: 4.2% against a 2% threshold. Cart latency is also high.", 70, 25),
    Replies.Text("chatcmpl-2", "We are investigating elevated checkout errors.", 45, 10));

// What the scheduler hands the job. Placeholders: use your workspace ID and the user who set up the job.
var alerts = new[] { "Checkout error rate 4.2% (threshold 2%)", "p95 latency 2.8s on /api/cart" };

async Task<ChatResult> AskAsync(Interaction task, string prompt)
{
    var result = await host.Chat.CompleteAsync(new JsonArray(ChatApi.Message("user", prompt)));
    task.RecordCall(result.ToLlmCall());
    return result;
}

var exitCode = 0;
try
{
    // The job is the actor (anonymousId ai_system); the owner goes in OnBehalfOf, never UserId, so machine runs never
    // count as the owner's activity.
    await RudderStackAI.RunTaskAsync(
        "alert-triage",
        new TaskOptions { AccountId = "workspace_acme", OnBehalfOf = "user_42", TriggerSource = "schedule" },
        async triage =>
        {
            var verdict = (await AskAsync(triage, $"Triage these alerts in two sentences; name the most urgent:\n{string.Join('\n', alerts)}")).Text;
            Console.WriteLine($"triage {triage.Id}: {verdict}");
            // A sub-agent: parent_interaction_id, conversation_id and trigger_source: agent come from the triage task.
            await RudderStackAI.RunTaskAsync("draft-status-update", null, async draft =>
            {
                var update = (await AskAsync(draft, $"Write a one-line status page update for: {verdict}")).Text;
                Console.WriteLine($"draft {draft.Id}: {update}");
            });
        });
    // RunTaskAsync flushed the RudderStack client when the top-level task ended, so a worker can exit right away.
    Console.WriteLine("Sent ai_response_received for alert-triage and draft-status-update");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Background job failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();

var responses = host.EventsNamed("ai_response_received");
host.Check(responses.Count == 2, $"two response events, got {responses.Count}");
var triageEvent = responses.FirstOrDefault(r => r.Str("task_name") == "alert-triage");
var draftEvent = responses.FirstOrDefault(r => r.Str("task_name") == "draft-status-update");
host.Check(triageEvent is not null && draftEvent is not null, "both tasks report their task_name");
if (triageEvent is not null && draftEvent is not null)
{
    host.Check(triageEvent.UserId is null && triageEvent.AnonymousId == RudderStackAI.SystemAnonymousId, "the job is the actor: no userId, anonymousId ai_system");
    host.Check(triageEvent.Str("on_behalf_of") == "user_42" && triageEvent.Str("account_id") == "workspace_acme", "the owner is on_behalf_of, the account is set");
    host.Check(triageEvent.Str("trigger_source") == "schedule", "the triage task is scheduled");
    host.Check(draftEvent.Str("parent_interaction_id") == triageEvent.Str("interaction_id"), "the sub-agent chains to the triage interaction");
    host.Check(draftEvent.Str("conversation_id") == triageEvent.Str("conversation_id"), "the sub-agent shares the conversation");
    host.Check(draftEvent.Str("trigger_source") == "agent", "the sub-agent's trigger_source is agent");
    host.Check(triageEvent.Num("total_cost_usd") is > 0, "the registered price gives a cost");
}
return host.Finish(exitCode);
