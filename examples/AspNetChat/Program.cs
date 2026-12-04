// A minimal ASP.NET Core chat endpoint: one RunInteractionAsync per request, the identity taken from the request with
// UseContext, and RudderStackAI.ShutdownAsync() after the host drains requests so the last events are delivered.
//   POST /chat   body: {"message":"..."}   cookies: rl_anonymous_id, rl_user_id (the RudderStack JavaScript SDK's)
// `--check` starts the app in-process on a free port with a scripted model, sends two requests as two users and asserts
// the events, including a model response pending at shutdown; `--live` serves on http://localhost:5080
// (override with ASPNETCORE_URLS) until Ctrl+C.
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI;
using OpenAI.Chat;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.OpenAI;

using var host = ExampleHost.Create(args);
RudderStackAI.Configure(o =>
{
    o.Analytics = host.Client;
    // Content capture is opt-in: review prompts and answers for PII before enabling it in production.
    o.CaptureContent = CaptureContentPolicy.All;
});
host.Script(
    Replies.Text("chatcmpl-1", "Your refund was issued on 2 March.", 52, 11),
    Replies.Text("chatcmpl-2", "Your order ships tomorrow.", 48, 8));

// In --check, hold the second model response until the host starts stopping.
var pendingResponse = new PendingResponsePolicy();
var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls(host.Live ? Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://localhost:5080" : "http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
// One client for the app: AddRudderStack() reports every call it makes inside a request's interaction.
var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(host.BaseUrl), Transport = new HttpClientPipelineTransport(host.Http) }.AddRudderStack();
if (!host.Live) clientOptions.AddPolicy(pendingResponse, PipelinePosition.PerTry);
builder.Services.AddSingleton(new ChatClient(host.Chat.Model, new ApiKeyCredential(host.ApiKey), clientOptions));
var app = builder.Build();

// Deliver what is still queued after the host drains active requests (Ctrl+C, SIGTERM, a deploy).
app.Lifetime.ApplicationStopped.Register(() => RudderStackAI.ShutdownAsync().GetAwaiter().GetResult());

// The request's identity for every event sent while it runs: the RudderStack cookies give anonymousId and userId, the
// header names the conversation. The scope ends with the request.
app.Use(async (context, next) =>
{
    using (RudderStackAI.UseContext(new AIContextValues
    {
        CookieHeader = context.Request.Headers.Cookie.ToString(),
        ConversationId = context.Request.Headers["x-conversation-id"].FirstOrDefault(),
        Feature = "aspnet_chat",
        Disconnected = () => context.RequestAborted.IsCancellationRequested,
    }))
    {
        await next();
    }
});

app.MapPost("/chat", async (ChatRequest request, ChatClient client, HttpContext context) =>
{
    // One interaction per request: the prompt, every model call inside, and the answer.
    var answer = await RudderStackAI.RunInteractionAsync(
        new InteractionOptions { PromptText = request.Message },
        async _ => (await client.CompleteChatAsync([new UserChatMessage(request.Message)], cancellationToken: context.RequestAborted)).Value.Content[0].Text);
    return Results.Json(new ChatReply(answer));
});

if (host.Live)
{
    await app.RunAsync();
    return 0;
}

await app.StartAsync();
var address = app.Urls.First();
using var http = new HttpClient { BaseAddress = new Uri(address) };

async Task<string> Send(string user, string conversation, string message)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "/chat") { Content = JsonContent.Create(new ChatRequest(message)) };
    // The JavaScript SDK writes cookie values as JSON text (a quoted string), URL-encoded.
    static string Cookie(string value) => Uri.EscapeDataString($"\"{value}\"");
    request.Headers.Add("Cookie", $"rl_anonymous_id={Cookie("anon-" + user)}; rl_user_id={Cookie(user)}");
    request.Headers.Add("x-conversation-id", conversation);
    using var response = await http.SendAsync(request);
    host.Check(response.IsSuccessStatusCode, $"{user}: the request succeeded ({(int)response.StatusCode})");
    return (await response.Content.ReadFromJsonAsync<ChatReply>())?.Answer ?? "";
}

var first = await Send("user_ana", "conv_a", "Where is my refund?");
var secondRequest = Send("user_ben", "conv_b", "When does my order ship?");
await pendingResponse.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
// StopAsync starts draining while the model response is still pending. Only then let the provider finish.
var stopping = app.StopAsync();
host.Check(app.Lifetime.ApplicationStopping.IsCancellationRequested && !stopping.IsCompleted, "shutdown waits for the in-flight request");
pendingResponse.Release.SetResult();
var second = await secondRequest;
await stopping;
Console.WriteLine(first);
Console.WriteLine(second);

// ApplicationStopped has now run ShutdownAsync and flushed the SDK and the client.

var prompts = host.EventsNamed("ai_user_prompt_created");
var responses = host.EventsNamed("ai_response_received");
host.Check(first.Contains("refund", StringComparison.Ordinal) && second.Contains("ships", StringComparison.Ordinal), "each request got its own scripted answer");
host.Check(prompts.Count == 2 && responses.Count == 2, "one prompt and one answer event per request");
host.Check(prompts.Select(e => e.UserId).SequenceEqual(["user_ana", "user_ben"]), "prompts carry each request's user");
host.Check(prompts.Select(e => e.AnonymousId).SequenceEqual(["anon-user_ana", "anon-user_ben"]), "prompts carry each request's anonymousId, from the cookie");
host.Check(responses.Select(e => e.Str("conversation_id")).SequenceEqual(["conv_a", "conv_b"]), "answers carry each request's conversation id");
host.Check(responses.All(e => e.Str("response_status") == "success" && e.Num("llm_call_count") == 1 && e.Str("feature") == "aspnet_chat"), "each answer is one successful model call of the feature");
host.Check(responses.Select(e => e.UserId).Distinct().Count() == 2, "the two requests never share an identity");
host.Check(host.Requests.Count == 2, "the mock saw two model requests");

return host.Finish();

internal sealed record ChatRequest(string Message);

internal sealed record ChatReply(string Answer);

// Local to --check: pause a model response without adding delays or changing the shared mock.
internal sealed class PendingResponsePolicy : PipelinePolicy
{
    private int requests;

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
        ProcessAsync(message, pipeline, currentIndex).AsTask().GetAwaiter().GetResult();

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex);
        if (Interlocked.Increment(ref requests) == 2)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(message.CancellationToken);
        }
    }
}
