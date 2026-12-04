using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;

namespace RudderStack.AI.OpenAI;

// Tracks Chat Completions and Responses calls at the HTTP level, in the client's pipeline (Go rudderopenai middleware).
// PerCall: one SDK method is one call, so a retry that succeeds is not counted and retries that run out are one failed call.
internal sealed class RudderStackOpenAIPolicy(RudderStackOpenAIOptions options) : PipelinePolicy
{
    private static readonly object[] NoTrack = [];

    // Hosts that named stream_options in a rejection: not asked there again (bounded; the oldest go first).
    private readonly Dictionary<string, bool> rejectedHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> rejectedOrder = new();

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
        Run(message, pipeline, currentIndex, async: false).AsTask().GetAwaiter().GetResult();

    public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
        Run(message, pipeline, currentIndex, async: true);

    private static async ValueTask Next(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int index, bool async)
    {
        if (async) await ProcessNextAsync(message, pipeline, index).ConfigureAwait(false);
        else ProcessNext(message, pipeline, index);
    }

    private async ValueTask Run(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int index, bool async)
    {
        TrackedCall? call = null;
        byte[] body = [];
        var asked = false;
        try
        {
            (call, body, asked) = await Begin(message, async).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nothing the SDK does before the request may stop it: sent as the app wrote it.
            ErrorReporter.Report(ErrorKind.Internal, "openai.request", ex);
        }
        if (call is null)
        {
            await Next(message, pipeline, index, async).ConfigureAwait(false);
            return;
        }

        var host = message.Request.Uri?.Host ?? "";
        var original = body;
        var sent = call.Streamed && call.IsChat ? WithUsage(body, host, asked) : null;
        try
        {
            using (SpanEmitter.Enter(call.Span))
            {
                if (sent is not null) message.Request.Content = BinaryContent.Create(new BinaryData(sent));
                await Next(message, pipeline, index, async).ConfigureAwait(false);
                if (sent is not null && options.StreamUsage is null && await Refusal(message, async).ConfigureAwait(false) is { } why)
                {
                    message.Request.Content = BinaryContent.Create(new BinaryData(original));
                    sent = null;
                    await Next(message, pipeline, index, async).ConfigureAwait(false);
                    if (why == Refused.Named && message.Response is { Status: < 400 }) Reject(host);
                }
            }
        }
        catch (Exception ex)
        {
            Failed(call, message, ex);
            throw;
        }
        await Respond(call, message, sent is not null, async).ConfigureAwait(false);
    }

    // Reads the request and decides whether to track it: the call, and the body as sent.
    private async ValueTask<(TrackedCall? Call, byte[] Body, bool Asked)> Begin(PipelineMessage message, bool async)
    {
        var request = message.Request;
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)) return (null, [], false);
        var path = request.Uri?.AbsolutePath.TrimEnd('/') ?? "";
        var chat = path.EndsWith("/chat/completions", StringComparison.Ordinal);
        if (!chat && !path.EndsWith("/responses", StringComparison.Ordinal)) return (null, [], false);
        // Seen by an outer copy of this policy (client options wrapped twice): tracked once.
        if (message.TryGetProperty(typeof(RudderStackOpenAIPolicy), out _)) return (null, [], false);
        message.SetProperty(typeof(RudderStackOpenAIPolicy), NoTrack);
        if (Ambient.Untracked.Value) return (null, [], false);

        // The body is read once and put back as the app wrote it.
        var original = request.Content;
        if (original is null) return (null, [], false);
        byte[] bytes;
        using (var buffer = new MemoryStream())
        {
            if (async) await original.WriteToAsync(buffer, message.CancellationToken).ConfigureAwait(false);
            else original.WriteTo(buffer, message.CancellationToken);
            bytes = buffer.ToArray();
        }
        request.Content = BinaryContent.Create(new BinaryData(bytes));
        original.Dispose();

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (null, bytes, false);
        }
        if (!root.IsObject()) return (null, bytes, false);
        var streamed = root.P("stream").IsTrue();
        // A non-streamed background response is only queued: its outcome comes from polling, which is not tracked.
        if (!chat && !streamed && root.P("background").IsTrue()) return (null, bytes, false);

        var (interaction, ephemeral) = RudderStackAI.InteractionForCall(options.Analytics, TrackedCall.Integration);
        var startedAt = RudderStackAI.Clock.GetUtcNow();
        var model = root.P("model").Str() ?? DeploymentOf(path);
        var content = Wants(interaction);
        var call = new TrackedCall
        {
            Interaction = interaction,
            Ephemeral = ephemeral,
            Span = SpanEmitter.BeginWrapper(interaction, startedAt),
            Provider = options.Provider ?? (request.Uri?.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase) == true ? "azure.ai.openai" : "openai"),
            Options = options,
            IsChat = chat,
            Streamed = streamed,
            Model = model,
            ForcedTool = StructuredOutput.ForcedToolName(root),
            StartedAt = startedAt,
            InputMessages = content ? (chat ? InputMessages.Chat(root) : InputMessages.Responses(root)) : null,
            KeptMessages = KeepsText ? (chat ? root.P("messages") : root.P("input") is { ValueKind: JsonValueKind.String } text ? text.GetString() : root.P("input")) : null,
            WantsContent = content,
            WantsText = content || interaction.Capture.AnswerText,
        };
        RecordToolResults(call, root, chat);
        // Opened last: nothing after it can fail and leave the count raised.
        if (streamed) call.CloseStream = interaction.StreamOpened();
        return (call, bytes, root.P("stream_options").P("include_usage").IsTrue());
    }

    private static bool KeepsText => RudderStackAI.Options.Classifier is not null || RudderStackAI.Options.Evaluator is not null;

    // Whether the call's content (messages, output text, tool calls) is read by anything.
    private static bool Wants(Interaction interaction) =>
        interaction.Capture.LlmCalls || (RudderStackAI.Options.EmitSpans && (interaction.Capture.Spans.Messages || interaction.Capture.Spans.ToolCalls));

    // Azure OpenAI names the model in the path: /openai/deployments/<deployment>/chat/completions.
    private static string? DeploymentOf(string path)
    {
        const string marker = "/deployments/";
        var at = path.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = path[(at + marker.Length)..];
        var end = rest.IndexOf('/', StringComparison.Ordinal);
        return end > 0 ? rest[..end] : null;
    }

    // Outputs of earlier tool calls this request sends back (no error flag: the outcome stays unknown, unless the output says it failed).
    private static void RecordToolResults(TrackedCall call, JsonElement request, bool chat)
    {
        try
        {
            var results = chat
                ? request.P("messages").Items().Where(m => m.P("role").Str() == "tool").Select(m => (m.P("tool_call_id").Str(), m.P("content")))
                : request.P("input").Items().Where(i => i.P("type").Str()?.EndsWith("_call_output", StringComparison.Ordinal) == true).Select(i => (i.P("call_id").Str(), i.P("output")));
            foreach (var (id, output) in results)
            {
                if (string.IsNullOrEmpty(id) || output.ValueKind == JsonValueKind.Undefined) continue;
                var value = Json.ToolValue(output);
                // Decoded once: a string left after the decode is a JSON string value, never decoded again.
                // Classified from the original text with the core's bounded helper, apart from the parsed value kept for events.
                var failed = ErrorClassifier.ToolOutputFailed(output.ValueKind == JsonValueKind.String ? output.GetString() : value);
                call.Interaction.RecordToolResult(new ToolResult
                {
                    Id = id,
                    Result = value,
                    Error = failed ? true : null,
                    ErrorType = failed ? "api_error" : null,
                    OutputFailure = failed,
                });
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "openai.tool-results", ex);
        }
    }

    // The request with usage asked for; null when the caller asked, the host refused before, or the app opted out.
    private byte[]? WithUsage(byte[] body, string host, bool asked)
    {
        if (options.StreamUsage == false || IsRejected(host)) return null;
        return asked ? null : StreamOptionsInjector.Inject(body);
    }

    private bool IsRejected(string host)
    {
        lock (rejectedHosts) return rejectedHosts.ContainsKey(host);
    }

    private void Reject(string host)
    {
        lock (rejectedHosts)
        {
            if (!rejectedHosts.TryAdd(host, true)) return;
            rejectedOrder.Enqueue(host);
            while (rejectedHosts.Count > RudderStackAI.Options.Limits.MaxMapEntries) rejectedHosts.Remove(rejectedOrder.Dequeue());
        }
    }

    private enum Refused
    {
        Named,
        Unclear,
    }

    // A 400 or 422 that names the parameter we added, or has no error code: sent once more as the app wrote it.
    private static async ValueTask<Refused?> Refusal(PipelineMessage message, bool async)
    {
        if (message.Response is not { Status: 400 or 422 } response) return null;
        var raw = await Buffer(response, async, message.CancellationToken).ConfigureAwait(false);
        var text = raw.ToString();
        if (text.Contains("stream_options", StringComparison.Ordinal) || text.Contains("include_usage", StringComparison.Ordinal)) return Refused.Named;
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.P("error") is { ValueKind: JsonValueKind.Object } error && error.P("code").ValueKind != JsonValueKind.Null && error.Has("code")
                ? null
                : Refused.Unclear;
        }
        catch (JsonException)
        {
            return Refused.Unclear;
        }
    }

    // The body, buffered so the app's client reads it again from the start.
    private static async ValueTask<BinaryData> Buffer(PipelineResponse response, bool async, CancellationToken token)
    {
        if (async) await response.BufferContentAsync(token).ConfigureAwait(false);
        else response.BufferContent(token);
        return response.Content;
    }

    // The request failed before any response (a transport error, a deadline, the app's cancellation).
    private static void Failed(TrackedCall call, PipelineMessage message, Exception error)
    {
        try
        {
            var type = message.CancellationToken.IsCancellationRequested
                ? "cancelled"
                : error is OperationCanceledException ? "timeout" : RudderStackAI.ErrorTypeForError(error);
            call.RecordFailure(type, error);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "openai.failure", ex);
        }
        finally
        {
            // Released after the failure is recorded: the last open stream finalizes the answer.
            call.CloseStream?.Invoke();
        }
    }

    private static async ValueTask Respond(TrackedCall call, PipelineMessage message, bool injected, bool async)
    {
        var rethrown = false;
        var observed = false;
        try
        {
            var response = message.Response;
            if (response is null) return;
            if (response.Status >= 400)
            {
                BinaryData raw;
                try
                {
                    raw = await Buffer(response, async, message.CancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // The error body could not be read: the call fails with that error, which the app sees too.
                    Failed(call, message, ex);
                    rethrown = true;
                    throw;
                }
                var error = ParseOrDefault(raw);
                call.RecordFailure(OpenAIErrors.TypeOfBody(response.Status, error));
                return;
            }
            if (call.Streamed && response.Headers.TryGetValue("content-type", out var type) && type?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                var gateway = Gateway.Of(response);
                StreamObserver observer = call.IsChat ? new ChatStreamObserver(call, gateway, injected) : new ResponsesStreamObserver(call, gateway);
                response.ContentStream = new SseTeeStream(response.ContentStream ?? Stream.Null, observer, call.IsChat && injected, message.CancellationToken);
                observed = true;
                return;
            }
            BinaryData body;
            try
            {
                body = await Buffer(response, async, message.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The body could not be read: the call fails with that error, which the app sees too.
                Failed(call, message, ex);
                rethrown = true;
                throw;
            }
            using var document = JsonDocument.Parse(body);
            _ = call.IsChat
                ? OpenAIExtract.RecordChat(call, document.RootElement, Gateway.Of(response))
                : OpenAIExtract.RecordResponses(call, document.RootElement, Gateway.Of(response));
            // Ended even when nothing was recorded (a queued response), so the span and interaction do not leak.
            call.EndEphemeral();
        }
        catch (JsonException)
        {
            // A 2xx body that is not JSON: the client fails to read it too.
            call.RecordFailure("api_error");
        }
        catch (Exception ex) when (!rethrown)
        {
            ErrorReporter.Report(ErrorKind.Internal, "openai.response", ex);
            call.EndEphemeral();
        }
        finally
        {
            // The observer releases an observed stream; every other path releases it only now, after the result is recorded.
            if (!observed) call.CloseStream?.Invoke();
        }
    }

    private static JsonElement ParseOrDefault(BinaryData raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
