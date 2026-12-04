using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using OpenAI;
using RudderStack.AI.TestKit;

namespace RudderStack.AI.Extensions.AI.Tests;

/// <summary>
/// Drives <c>openai.chat</c> fixture cases through the Microsoft.Extensions.AI chain: the OpenAI client's
/// <c>AsIChatClient()</c> over the mock server, then <c>UseRudderStack()</c>.
/// </summary>
internal static partial class ChatClientConformance
{
    internal static readonly string[] Fixtures =
    [
        "conformance-v0.4.json", "cassette-conformance-v0.1.json", "tracing-product-events-v0.1.json",
        "structured-output-v0.1.json", "serializer-capture-v0.1.json",
    ];

    private static readonly string[] CallFields =
        ["api", "params", "provider", "consume", "timeout_ms", "abort_after_ms", "wrap_twice", "call_options", "expect_error", "during"];

    internal static OpRegistry Registry()
    {
        var ops = CoreOps.Registry();
        ops.Register("call", CallFields, CallStep);
        return ops;
    }

    /// <summary>The cases this driver runs: every step is a core op or an <c>openai.chat</c> call, and nothing else is replied to.</summary>
    internal static IEnumerable<(string Fixture, FixtureCase Case)> InScope()
    {
        var ops = Registry();
        foreach (var fixture in Fixtures)
        {
            foreach (var c in FixtureLoader.Load(fixture).Cases)
            {
                if (!c.Json.TryGetProperty("replies", out var replies) || replies.ValueKind != JsonValueKind.Object) continue;
                if (replies.EnumerateObject().Select(r => r.Name).Except(["openai.chat"]).Any() || !replies.TryGetProperty("openai.chat", out _)) continue;
                if (Applicability.Check(fixture, c, ops) is not null || UsesOneShot(c.Json)) continue;
                if (Calls(c.Json).Any(call => call.GetProperty("api").GetString() != "openai.chat")) continue;
                yield return (fixture, c);
            }
        }
    }

    // `one_shot` is an option of Node's aiInteraction that the core test kit has no driver for; it is not about Microsoft.Extensions.AI.
    private static bool UsesOneShot(JsonElement node) => node.GetRawText().Contains("\"one_shot\"", StringComparison.Ordinal);

    /// <summary>The case with the integration the middleware reports in place of the OpenAI wrapper's.</summary>
    internal static FixtureCase Rewritten(FixtureCase c)
    {
        var text = IntegrationName().Replace(c.Json.GetRawText(), "$1\"microsoft-extensions-ai\"");
        return c with { Json = JsonDocument.Parse(text).RootElement.Clone() };
    }

    private static IEnumerable<JsonElement> Calls(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("op", out var op) && op.ValueKind == JsonValueKind.String && op.GetString() == "call") yield return node;
            foreach (var property in node.EnumerateObject())
            {
                if (property.Name is not ("steps" or "during" or "children")) continue;
                foreach (var nested in Calls(property.Value)) yield return nested;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                foreach (var nested in Calls(item)) yield return nested;
            }
        }
    }

    private static async Task CallStep(StepContext ctx, JsonElement step)
    {
        var request = step.GetProperty("params");
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://mock.test/v1"),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(new HttpClient(ctx.Llm, disposeHandler: false)),
            RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0),
        };
        if (step.TryGetProperty("timeout_ms", out var timeout)) options.NetworkTimeout = TimeSpan.FromMilliseconds(timeout.GetInt32());
        var chat = new OpenAIClient(new System.ClientModel.ApiKeyCredential("key"), options)
            .GetChatClient(request.GetProperty("model").GetString()).AsIChatClient();
        void Configure(RudderStackChatClientOptions o)
        {
            if (step.TryGetProperty("provider", out var provider)) o.Provider = provider.GetString();
            if (!step.TryGetProperty("call_options", out var call)) return;
            if (call.TryGetProperty("call_purpose", out var purpose)) o.CallPurpose = purpose.GetString();
            if (call.TryGetProperty("fallback_used", out var fallback)) o.FallbackUsed = fallback.GetBoolean();
            if (call.TryGetProperty("byok", out var byok)) o.Byok = byok.GetBoolean();
        }
        var builder = chat.AsBuilder().UseRudderStack(Configure);
        if (step.TryGetProperty("wrap_twice", out var twice) && twice.ValueKind == JsonValueKind.True) builder.UseRudderStack(Configure);
        chat = builder.Build();

        var messages = Messages(request.GetProperty("messages"));
        var chatOptions = ChatOptionsOf(request);
        var streaming = request.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
        var firstChunkOnly = step.TryGetProperty("consume", out var consume) && consume.GetString() == "first_chunk";
        using var cts = new CancellationTokenSource();
        if (step.TryGetProperty("abort_after_ms", out var abort)) cts.CancelAfter(abort.GetInt32());
        var expectError = step.TryGetProperty("expect_error", out var expected) && expected.ValueKind == JsonValueKind.True;
        try
        {
            if (!streaming)
            {
                await chat.GetResponseAsync(messages, chatOptions, cts.Token).ConfigureAwait(false);
            }
            else
            {
                var first = true;
                await foreach (var unused in chat.GetStreamingResponseAsync(messages, chatOptions, cts.Token).ConfigureAwait(false))
                {
                    if (first && step.TryGetProperty("during", out var during)) await ctx.RunStepsAsync(during).ConfigureAwait(false);
                    first = false;
                    if (firstChunkOnly) break;
                }
            }
        }
        catch (Exception ex) when (expectError || (streaming && ex is OperationCanceledException))
        {
            // The case expects it, or an abort while a stream is consumed ends it quietly.
        }
        await RudderStackAI.FlushAsync().ConfigureAwait(false);
        var tracks = ((HookedRecorder)ctx.State["core.recorder"]!).Tracks;
        for (var i = (int)ctx.State["core.sent"]!; i < tracks.Count; i++) ctx.Record(RecordedTrack.FromWire(tracks[i]));
        ctx.State["core.sent"] = tracks.Count;
    }

    private static List<ChatMessage> Messages(JsonElement messages)
    {
        var list = new List<ChatMessage>();
        foreach (var m in messages.EnumerateArray())
        {
            var role = m.GetProperty("role").GetString()!;
            var contents = new List<AIContent>();
            if (role == "tool")
            {
                contents.Add(new FunctionResultContent(m.GetProperty("tool_call_id").GetString()!, m.GetProperty("content").ToString()));
            }
            else
            {
                if (m.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String) contents.Add(new TextContent(content.GetString()));
                    else if (content.ValueKind == JsonValueKind.Array) contents.AddRange(content.EnumerateArray().Select(Part).OfType<AIContent>());
                }
                if (m.TryGetProperty("tool_calls", out var calls))
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.GetProperty("function");
                        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(function.GetProperty("arguments").GetString()!);
                        contents.Add(new FunctionCallContent(call.GetProperty("id").GetString()!, function.GetProperty("name").GetString()!, arguments));
                    }
                }
            }
            list.Add(new ChatMessage(new ChatRole(role == "developer" ? "system" : role), contents));
        }
        return list;
    }

    private static AIContent? Part(JsonElement part) => part.GetProperty("type").GetString() switch
    {
        "text" => new TextContent(part.GetProperty("text").GetString()),
        "image_url" => part.GetProperty("image_url").GetProperty("url").GetString() is { } url
            ? url.StartsWith("data:", StringComparison.Ordinal) ? FromDataUrl(url) : new UriContent(url, "image/*")
            : null,
        "input_audio" => part.GetProperty("input_audio") is var audio
            ? new DataContent(Bytes(audio.GetProperty("data").GetString()), "audio/" + (audio.GetProperty("format").GetString() == "mp3" ? "mpeg" : audio.GetProperty("format").GetString()))
            : null,
        "file" => part.GetProperty("file") is var file && file.TryGetProperty("file_id", out var id)
            ? new HostedFileContent(id.GetString()!)
            : part.GetProperty("file").TryGetProperty("file_data", out var data) ? FromDataUrl(data.GetString()!) : null,
        _ => null,
    };

    // The fixtures' base64 is a placeholder ("SECRETB64"), so only the media type is real: use dummy bytes when it does not decode.
    private static byte[] Bytes(string? base64) =>
        base64 is not null && Convert.TryFromBase64String(base64, new byte[base64.Length], out var n) && n > 0 ? Convert.FromBase64String(base64) : [1, 2, 3];

    private static DataContent FromDataUrl(string url)
    {
        var comma = url.IndexOf(',', StringComparison.Ordinal);
        var type = url["data:".Length..url.IndexOf(';', StringComparison.Ordinal)];
        return new DataContent(Bytes(url[(comma + 1)..]), type);
    }

    private static ChatOptions ChatOptionsOf(JsonElement request)
    {
        var options = new ChatOptions { ModelId = request.GetProperty("model").GetString() };
        if (request.TryGetProperty("tools", out var tools))
        {
            options.Tools =
            [
                .. tools.EnumerateArray().Select(t => t.GetProperty("function")).Select(f => (AITool)AIFunctionFactory.CreateDeclaration(
                    f.GetProperty("name").GetString()!,
                    f.TryGetProperty("description", out var d) ? d.GetString() : null,
                    f.TryGetProperty("parameters", out var schema) ? schema.Clone() : JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\"}"))),
            ];
        }
        if (request.TryGetProperty("tool_choice", out var choice))
        {
            options.ToolMode = choice.ValueKind == JsonValueKind.String
                ? choice.GetString() switch { "required" => ChatToolMode.RequireAny, "none" => ChatToolMode.None, _ => ChatToolMode.Auto }
                : ChatToolMode.RequireSpecific(choice.GetProperty("function").GetProperty("name").GetString()!);
        }
        foreach (var name in new[] { "max_tokens", "max_completion_tokens" })
        {
            if (request.TryGetProperty(name, out var max)) options.MaxOutputTokens = max.GetInt32();
        }
        if (request.TryGetProperty("temperature", out var temperature)) options.Temperature = temperature.GetSingle();
        return options;
    }

    [GeneratedRegex("(\"integration\"\\s*:\\s*)\"openai\"", RegexOptions.CultureInvariant)]
    private static partial Regex IntegrationName();
}
