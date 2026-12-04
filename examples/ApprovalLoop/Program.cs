// Three worker invocations, each resumed from JSON after a separate approval: the task pauses twice and ends once, and
// the three segments count as one interaction. `--check` replays fixed replies; `--live` calls OpenAI.
using System.Text.Json.Nodes;
using RudderStack.AI;
using RudderStack.AI.Examples;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    o.EmitTaskStarted = true;
});
host.Script(
    Replies.Text("chatcmpl-1", "Draft: refund $120 for order 1042, awaiting manager approval.", 50, 20),
    Replies.Text("chatcmpl-2", "Summary for finance: $120 refund for order 1042, manager approved.", 60, 18),
    Replies.Text("chatcmpl-3", "Your $120 refund for order 1042 is confirmed.", 55, 14));

// A database row in production: save this alongside the job's own state.
var store = new Dictionary<string, string>();

async Task WorkerAsync(string prompt, bool final)
{
    PausedInteraction? resume = null;
    if (store.TryGetValue("refund-1042", out var saved))
    {
        if (!PausedInteraction.TryParse(saved, out resume, out var error)) throw new InvalidOperationException(error);
    }
    await RudderStackAI.RunTaskAsync(
        "refund-approval",
        new TaskOptions { TriggerSource = "queue", AccountId = "acct_acme", OnBehalfOf = "user_42", Feature = "refunds", Resume = resume },
        async task =>
        {
            var result = await host.Chat.CompleteAsync(new JsonArray(ChatApi.Message("user", prompt)));
            task.RecordCall(result.ToLlmCall());
            Console.WriteLine(result.Text);
            if (final)
            {
                store.Remove("refund-1042");
                task.End(new EndOptions { ResponseText = result.Text });
            }
            else
            {
                store["refund-1042"] = task.Pause(new PauseOptions { Reason = "approval" })!.ToJson();
            }
        });
}

var exitCode = 0;
try
{
    await WorkerAsync("Draft a refund of $120 for order 1042 for manager approval.", final: false);
    // The queue invokes the next worker only after the manager approves; simulated here.
    await WorkerAsync("The manager approved. Summarize the refund for finance.", final: false);
    // Finance's approval starts the final worker; also simulated for this demo.
    await WorkerAsync("Finance approved. Confirm the refund to the customer.", final: true);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Worker failed: {ex.GetType().Name}");
    exitCode = 1;
}

await host.FlushAsync();

var responses = host.EventsNamed("ai_response_received");
host.Check(host.EventsNamed("ai_task_started").Count == 1, "ai_task_started once: a resume does not start the task again");
host.Check(responses.Count == 3, $"three response segments, got {responses.Count}");
host.Check(responses.Select(r => r.Str("response_status")).SequenceEqual(["paused", "paused", "success"]), "the segments are paused, paused, success");
host.Check(responses.Select(r => r.Str("interaction_id")).Distinct().Count() == 1, "all segments share one interaction_id");
host.Check(responses.Take(2).All(r => r.Str("pause_reason") == "approval"), "the paused segments carry the pause reason");
host.Check(responses.All(r => r.Num("llm_call_count") == 1), "each segment counts only its own model call");
host.Check(store.Count == 0, "the final worker clears the saved state");
return host.Finish(exitCode);
