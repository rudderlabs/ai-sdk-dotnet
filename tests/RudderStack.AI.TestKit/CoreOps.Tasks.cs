using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>Task and shutdown ops (FIXTURE-FORMAT.md, "steps").</summary>
public static partial class CoreOps
{
    private static void RegisterTasks(OpRegistry ops)
    {
        ops.Register("task", ["task_name", "options", "steps", "expect_error"], TaskStep);
        ops.Register("shutdown", [], async (ctx, _) =>
        {
            await RudderStackAI.ShutdownAsync().ConfigureAwait(false);
            Send(ctx);
        });
        // Registers a pause that runs when the interaction is ended (here, by the shutdown that follows).
        ops.Register("pause_on_shutdown_selection", [], Sync((ctx, _) =>
        {
            var interaction = Current(ctx);
            interaction.OnBeforeEnd(() => interaction.Pause());
        }));
    }

    private static async Task TaskStep(StepContext ctx, JsonElement step)
    {
        var o = step.GetProperty("options");
        var read = Options(ctx, o);
        var options = new TaskOptions
        {
            UserId = read.UserId,
            AnonymousId = read.AnonymousId,
            ConversationId = read.ConversationId,
            InteractionId = read.InteractionId,
            Feature = read.Feature,
            Surface = read.Surface,
            Intent = read.Intent,
            TraceId = read.TraceId,
            AccountId = read.AccountId,
            OnBehalfOf = read.OnBehalfOf,
            TriggerSource = read.TriggerSource,
            TriggerEventId = read.TriggerEventId,
            ParentInteractionId = read.ParentInteractionId,
            // A JSON null parent opts out of chaining.
            Detached = o.TryGetProperty("parent_interaction_id", out var parent) && parent.ValueKind == JsonValueKind.Null,
            AgentVersion = read.AgentVersion,
            Variant = read.Variant,
            CaptureContent = read.CaptureContent,
            ToolBreakdown = read.ToolBreakdown,
            Classify = read.Classify,
            OneShot = read.OneShot,
            Resume = read.Resume,
        };
        try
        {
            await RudderStackAI.RunTaskAsync(Text(step, "task_name")!, options, interaction =>
            {
                ctx.State[LastKey] = (interaction.Id, interaction.ConversationId);
                ctx.Interactions[interaction.Id] = interaction;
                return ctx.RunStepsAsync(Steps(step));
            }).ConfigureAwait(false);
        }
        catch (Exception) when (step.TryGetProperty("expect_error", out var expected) && expected.ValueKind == JsonValueKind.True)
        {
        }
        await RudderStackAI.FlushAsync().ConfigureAwait(false);
        Send(ctx);
    }
}
