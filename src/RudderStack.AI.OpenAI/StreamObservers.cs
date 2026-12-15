using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RudderStack.AI.OpenAI;

// The bookkeeping of one streamed call: usage, tools and text seen so far, recorded once when the stream ends
// (Go kit.Observer, Node BaseStreamObserver).
internal abstract class StreamObserver : ISseObserver
{
    private readonly object gate = new();
    private readonly List<StreamTool> tools = [];
    private readonly Dictionary<string, StreamTool> toolKeys = new(StringComparer.Ordinal);
    private readonly StringBuilder text = new();
    private readonly bool keepText = RudderStackAI.Options.Classifier is not null || RudderStackAI.Options.Evaluator is not null;
    // Set after the hook is live: an interaction ending in between runs Finish before it is.
    private readonly Action? removeHook;
    private bool finished;
    private bool seenFirst;
    private string? pendingError;

    protected StreamObserver(TrackedCall call, Gateway gateway)
    {
        Call = call;
        Gateway = gateway;
        Model = call.Model;
        // A stream the interaction outlives is cancelled with the answer, unless the terminal event already arrived.
        removeHook = call.Interaction.OnBeforeEnd(() => Finish(Complete ? StreamEnd.Completed : StreamEnd.Cancelled, null));
    }

    protected TrackedCall Call { get; }

    protected Gateway Gateway { get; }

    protected string? Model { get; set; }

    protected string? ResponseId { get; set; }

    protected string? ServiceTier { get; set; }

    protected long? InputTokens { get; set; }

    protected long? OutputTokens { get; set; }

    protected long? ReasoningTokens { get; set; }

    protected long CachedInputTokens { get; set; }

    protected double? CostUsd { get; set; }

    protected string? FinishReason { get; set; }

    // The stream ended without the provider's terminal event: the answer was cut off.
    protected bool Incomplete { get; set; }

    // The provider's terminal event arrived.
    protected bool Done { get; set; }

    public bool Complete => Done;

    public bool OnEvent(string? name, string data)
    {
        bool hide;
        string? failure;
        lock (gate)
        {
            hide = finished ? HidesAfterFinish(data) : Handle(name, data);
            failure = pendingError;
        }
        // App code (hooks, analytics) runs outside the lock.
        if (failure is not null) Finish(StreamEnd.Errored, failure);
        return hide;
    }

    public void Finish(StreamEnd end, string? errorType)
    {
        IDisposable inFlight;
        lock (gate)
        {
            if (finished) return;
            if (Call.Ephemeral) Call.Interaction.TrackDeferredOwnEnd();
            finished = true;
            // An error event handled first wins over a concurrent end.
            if (pendingError is not null) (end, errorType) = (StreamEnd.Errored, pendingError);
            // Registered with the finish itself: an End on another thread waits for this report, even while a hook blocks.
            inFlight = Call.Interaction.BeginReport();
        }
        using (inFlight)
        {
            removeHook?.Invoke();
            try
            {
                Report(end, errorType);
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.Internal, "openai.stream", ex);
            }
            finally
            {
                Call.CloseStream?.Invoke();
            }
        }
    }

    // Once the interaction has ended nothing more is recorded, but a chunk the SDK injected stays hidden from the app.
    protected virtual bool HidesAfterFinish(string data) => false;

    // Under the observer's lock, so it runs no app code; true hides the event from the app.
    protected abstract bool Handle(string? name, string data);

    // Records the call when the terminal event gave its response, as a non-streamed call would be; false uses the default.
    protected virtual bool RecordFinal(StreamEnd end) => false;

    // A failed event ends the stream early (reported once the lock is left; the first failure wins); whatever the app reads after it is not reported again.
    protected void Fail(string errorType) => pendingError ??= errorType;

    protected void FirstToken()
    {
        if (seenFirst) return;
        seenFirst = true;
        var now = RudderStackAI.Clock.GetUtcNow();
        Call.FirstTokenAt = now;
        Call.Interaction.MarkFirstToken(now);
    }

    protected void NoteText(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk) || !(keepText || Call.WantsText)) return;
        // Content capture alone keeps no more than the masking cap: the rest is cut anyway.
        if (keepText || text.Length < CallContent.MaxCodePoints) text.Append(chunk);
    }

    protected void NoteTool(string key, string? id, string? name, object? arguments = null, string? mcpServer = null)
    {
        if (!toolKeys.TryGetValue(key, out var tool))
        {
            toolKeys[key] = tool = new StreamTool { Id = id, Name = name, McpServer = mcpServer, Arguments = arguments };
            tools.Add(tool);
            return;
        }
        tool.Id = string.IsNullOrEmpty(tool.Id) ? id : tool.Id;
        tool.Name = string.IsNullOrEmpty(tool.Name) ? name : tool.Name;
        tool.McpServer = string.IsNullOrEmpty(tool.McpServer) ? mcpServer : tool.McpServer;
        if (arguments is not null)
        {
            tool.Arguments = arguments;
            tool.Chunks.Clear();
        }
    }

    protected void NoteToolArguments(string key, string? chunk)
    {
        if (!toolKeys.TryGetValue(key, out var tool) || string.IsNullOrEmpty(chunk)) return;
        if (tool.Arguments is string existing && tool.Chunks.Length == 0) tool.Chunks.Append(existing);
        tool.Chunks.Append(chunk);
        tool.Arguments = null;
    }

    protected int ToolCount => tools.Count;

    // The text so far, null when none.
    protected string? Text => text.Length > 0 ? text.ToString() : null;

    private void Report(StreamEnd end, string? errorType)
    {
        if (RecordFinal(end))
        {
            Call.EndEphemeral();
            return;
        }
        if (end == StreamEnd.Completed && Incomplete) (end, errorType) = (StreamEnd.Errored, "api_error");
        if (end == StreamEnd.Errored && errorType == "cancelled") end = StreamEnd.Cancelled;
        var calls = tools.Select(t => new ToolCall { Id = t.Id, Name = t.Name, McpServer = t.McpServer, Arguments = t.Value }).ToList();
        var output = OpenAIExtract.OutputCalls(calls, Call.WantsContent);
        if (end == StreamEnd.Errored)
        {
            // Tokens seen before a provider error or a cut-off are reported, unpriced.
            Call.Record(new LlmCall
            {
                Model = Model,
                RequestedModel = Call.Model,
                ResponseId = ResponseId,
                ErrorType = errorType,
                InputTokens = InputTokens ?? 0,
                OutputTokens = OutputTokens ?? 0,
                ReasoningTokens = ReasoningTokens,
                CachedInputTokens = CachedInputTokens,
                UsageUnknown = true,
                OutputText = Text,
                OutputToolCalls = output,
            });
            // Tools the model already invoked still count.
            Call.RecordTools(calls);
            Call.EndEphemeral(errorType);
            return;
        }
        var cancelled = end == StreamEnd.Cancelled;
        var recorded = Call.Record(new LlmCall
        {
            Model = Model,
            RequestedModel = Call.Model,
            InputTokens = InputTokens ?? 0,
            OutputTokens = OutputTokens ?? 0,
            ReasoningTokens = ReasoningTokens,
            CachedInputTokens = CachedInputTokens,
            // A cut-off stream is unpriced, even when a gateway already named a cost.
            CostUsd = cancelled ? null : CostUsd,
            ServiceTier = ServiceTier,
            ResponseId = ResponseId,
            FinishReason = FinishReason,
            ErrorType = cancelled ? "cancelled" : null,
            UsageUnknown = cancelled || (InputTokens is null && OutputTokens is null),
            OutputText = Text,
            OutputToolCalls = output,
        });
        if (recorded) Call.RecordTools(calls);
        Call.EndEphemeral();
    }

    private sealed class StreamTool
    {
        internal string? Id { get; set; }

        internal string? Name { get; set; }

        internal string? McpServer { get; set; }

        internal object? Arguments { get; set; }

        // Streamed JSON arguments, appended as they arrive.
        internal StringBuilder Chunks { get; } = new();

        internal object? Value => Chunks.Length > 0 ? Json.ParseText(Chunks.ToString()) : Arguments is string s ? Json.ParseText(s) : Arguments;
    }
}

// chat.completion.chunk events.
internal sealed class ChatStreamObserver : StreamObserver
{
    private readonly bool injected;

    internal ChatStreamObserver(TrackedCall call, Gateway gateway, bool injected)
        : base(call, gateway)
    {
        this.injected = injected;
        CostUsd = gateway.Cost;
    }

    protected override bool Handle(string? name, string data)
    {
        if (data.StartsWith("[DONE]", StringComparison.Ordinal))
        {
            Done = true;
            return false;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return false;
        }
        using (document)
        {
            var chunk = document.RootElement;
            // The OpenAI client fails the stream on any chunk with an error key.
            if (chunk.Has("error"))
            {
                Fail(OpenAIErrors.TypeOfStreamError(chunk));
                return false;
            }
            // Azure OpenAI sends chunks with an empty model and id (prompt_filter_results).
            Model = Gateway.Model ?? chunk.P("model").NonEmpty() ?? Model;
            ResponseId = chunk.P("id").NonEmpty() ?? ResponseId;
            ServiceTier = chunk.P("service_tier").NonEmpty() ?? ServiceTier;
            var usage = chunk.P("usage");
            if (usage.IsObject())
            {
                InputTokens = usage.P("prompt_tokens").Count();
                OutputTokens = usage.P("completion_tokens").Count();
                ReasoningTokens = usage.P("completion_tokens_details").P("reasoning_tokens").CountOrNull();
                CachedInputTokens = usage.P("prompt_tokens_details").P("cached_tokens").Count();
                CostUsd = CostCalculator.ReportedCost(usage.P("cost")) ?? CostUsd;
            }
            var choices = chunk.P("choices").Items().ToList();
            foreach (var choice in choices)
            {
                var delta = choice.P("delta");
                var calls = delta.P("tool_calls").Items().ToList();
                if (delta.P("content").NonEmpty() is not null || delta.P("refusal").NonEmpty() is not null || calls.Count > 0) FirstToken();
                var index = choice.P("index").Count();
                if (index == 0) NoteText(delta.P("content").Str());
                // Tool indices are per choice: key by both so n > 1 is not undercounted.
                foreach (var call in calls)
                {
                    var key = string.Create(CultureInfo.InvariantCulture, $"{index}:{call.P("index").Count()}");
                    NoteTool(key, call.P("id").Str(), OpenAIExtract.ChatToolName(call));
                    NoteToolArguments(key, call.P("function").P("arguments").Str() ?? call.P("custom").P("input").Str());
                }
                // The answer's finish reason is the first choice's.
                if (choice.P("finish_reason").NonEmpty() is { } finish && index == 0) FinishReason = finish;
            }
            // Hides the usage-only chunk the integration asked for, so the app sees what it requested.
            return injected && choices.Count == 0 && usage.IsObject();
        }
    }

    protected override bool HidesAfterFinish(string data)
    {
        if (!injected) return false;
        try
        {
            using var document = JsonDocument.Parse(data);
            return !document.RootElement.Has("error") && !document.RootElement.P("choices").Items().Any() && document.RootElement.P("usage").IsObject();
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

// Responses API stream events.
internal sealed class ResponsesStreamObserver : StreamObserver
{
    private static readonly HashSet<string> Terminal = ["response.completed", "response.incomplete", "response.failed", "response.cancelled"];
    private JsonElement final;
    private bool textObserved;
    private int tools;

    internal ResponsesStreamObserver(TrackedCall call, Gateway gateway)
        : base(call, gateway) =>
        // Until a terminal event arrives, a stream that just stops is a cut-off answer.
        Incomplete = true;

    protected override bool Handle(string? name, string data)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return false;
        }
        using (document)
        {
            var e = document.RootElement;
            // The OpenAI client fails the stream on any event with an error key.
            var type = e.P("type").Str();
            // Or a flat error event: type "error" with code and message at the top level.
            if (e.Has("error") || type == "error")
            {
                Fail(OpenAIErrors.TypeOfStreamError(e));
                return false;
            }
            if (type?.EndsWith(".delta", StringComparison.Ordinal) == true) FirstToken();
            if (type == "response.output_text.delta")
            {
                textObserved = true;
                NoteText(e.P("delta").Str());
            }
            // Tool arguments stream in by item id: kept, so a failure before the item is done still reports them.
            if (type is "response.function_call_arguments.delta" or "response.custom_tool_call_input.delta" && e.P("item_id").Str() is { } itemId)
                NoteToolArguments(itemId, e.P("delta").Str());
            // Tool items count as they arrive, so a stream that fails later still reports them.
            var item = e.P("item");
            if (item.IsObject() && OpenAIExtract.IsToolCall(item))
            {
                var tool = OpenAIExtract.ItemTool(item);
                NoteTool(item.P("id").Str() ?? tool.Id ?? tools.ToString(CultureInfo.InvariantCulture), tool.Id, tool.Name, tool.Arguments, tool.McpServer);
                tools++;
            }
            var response = e.P("response");
            if (response.IsObject())
            {
                Model = Gateway.Model ?? response.P("model").NonEmpty() ?? Model;
                ResponseId = response.P("id").NonEmpty() ?? ResponseId;
                ServiceTier = response.P("service_tier").NonEmpty() ?? ServiceTier;
                if (type is not null && Terminal.Contains(type))
                {
                    final = response.Clone();
                    Incomplete = false;
                    Done = true;
                }
            }
            return false;
        }
    }

    protected override bool RecordFinal(StreamEnd end)
    {
        if (final.ValueKind != JsonValueKind.Object || end == StreamEnd.Errored) return false;
        OpenAIExtract.RecordResponses(Call, final, Gateway, textObserved ? Text : null);
        return true;
    }
}
