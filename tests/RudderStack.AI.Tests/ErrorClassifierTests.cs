using System.ClientModel;
using System.ClientModel.Primitives;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ErrorClassifierTests
{
    private const string ClassifyFixture = "classify-errors-v0.1.json";
    private const string ContextFixture = "context-errors-v0.1.json";
    private const string ToolOutputFixture = "tool-output-failure-v0.1.json";

    public static TheoryData<string> ClassifyCases => Names(ClassifyFixture);

    public static TheoryData<string> ContextCases => Names(ContextFixture);

    public static TheoryData<string> ToolOutputCases => Names(ToolOutputFixture);

    [Theory]
    [MemberData(nameof(ClassifyCases))]
    public void ClassifyErrors_Fixture(string name)
    {
        var c = Runnable(ClassifyFixture, name);
        var error = c.Json.GetProperty("error");
        var expected = c.Json.GetProperty("expected").GetString();

        Assert.Equal(expected, ErrorClassifier.Classify(ErrorOf(error)).ErrorType);
    }

    [Fact]
    public void ClassifyErrors_FixtureHas42CasesAndChainBudget()
    {
        var fixture = FixtureLoader.Load(ClassifyFixture);

        Assert.Equal(42, fixture.Cases.Count);
        Assert.Equal(ErrorClassifier.MaxChainErrors, fixture.Document.RootElement.GetProperty("max_chain_errors").GetInt32());
    }

    [Fact]
    public void Classify_CancellationTypes_AreCancelledUnlessATimeoutElapsed()
    {
        Assert.Equal(("cancelled", "cancelled"), ErrorClassifier.Classify(new OperationCanceledException()));
        Assert.Equal(("cancelled", "cancelled"), ErrorClassifier.Classify(new TaskCanceledException()));
        // HttpClient.Timeout: a TaskCanceledException over a TimeoutException.
        Assert.Equal(("timeout", "timeout"), ErrorClassifier.Classify(new TaskCanceledException("timed out", new TimeoutException())));
        Assert.Equal(("timeout", "timeout"), ErrorClassifier.Classify(new TimeoutException()));
    }

    [Fact]
    public void Classify_FrameworkTypeNames_NotMatchedAsText()
    {
        // .NET's own types are recognised by type; their names are never matched as text.
        Assert.Equal("app_error", ErrorClassifier.Classify(new ValidationException("bad input")).ErrorType);
        Assert.Equal("app_error", ErrorClassifier.Classify(new AuthenticationException("tls")).ErrorType);
        // A library's own error type is matched by name, as Node matches constructor names.
        Assert.Equal("rate_limit", ErrorClassifier.Classify(new ThrottlingException()).ErrorType);
        Assert.Equal("auth_error", ErrorClassifier.Classify(new AccessDeniedException()).ErrorType);
    }

    [Theory]
    [MemberData(nameof(ContextCases))]
    public void ContextErrors_Fixture(string name)
    {
        var c = Runnable(ContextFixture, name).Json;
        var code = c.TryGetProperty("code", out var v) ? v.GetString() : null;

        var (_, errorType) = ErrorClassifier.Classify(
            null, c.GetProperty("status").GetInt32(), code, c.GetProperty("message").GetString());

        Assert.Equal(c.GetProperty("expected").GetString(), errorType);
    }

    [Fact]
    public void Classify_ExplicitEvidence_AppliesToTheOutermostError()
    {
        Assert.Equal("rate_limit", ErrorClassifier.Classify(new InvalidOperationException("x"), status: 429).ErrorType);
        Assert.Equal("api_error", ErrorClassifier.Classify(null, code: "provider_specific_failure").ErrorType);
        Assert.Equal(("error", "app_error"), ErrorClassifier.Classify(null));
    }

    [Fact]
    public void Classify_ChainBudget_Visits100Errors()
    {
        Exception error = new HttpRequestException("limited", null, HttpStatusCode.TooManyRequests);
        for (var i = 0; i < 99; i++) error = new InvalidOperationException("retry", error);
        Assert.Equal("rate_limit", ErrorClassifier.Classify(error).ErrorType);

        error = new InvalidOperationException("retry", error);
        Assert.Equal("app_error", ErrorClassifier.Classify(error).ErrorType);
    }

    [Fact]
    public void Classify_AggregateException_WalksEveryMember()
    {
        var error = new AggregateException(
            new InvalidOperationException("first"),
            new HttpRequestException("second", null, HttpStatusCode.TooManyRequests));

        Assert.Equal("rate_limit", ErrorClassifier.Classify(error).ErrorType);
    }

    [Fact]
    public void Classify_CyclicEvidence_Terminates()
    {
        var a = new LinkedError();
        var b = new LinkedError { Next = a };
        a.Next = b;

        Assert.Equal("app_error", ErrorClassifier.Classify(a).ErrorType);
    }

    [Fact]
    public void Classify_HttpRequestException_StatusAndConnectionErrors()
    {
        Assert.Equal("auth_error", ErrorClassifier.Classify(new HttpRequestException("x", null, HttpStatusCode.Unauthorized)).ErrorType);
        Assert.Equal("api_error", ErrorClassifier.Classify(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)).ErrorType);
        Assert.Equal("connection_error", ErrorClassifier.Classify(new HttpRequestException(HttpRequestError.ConnectionError, "refused")).ErrorType);
        Assert.Equal("connection_error", ErrorClassifier.Classify(new HttpRequestException(HttpRequestError.NameResolutionError, "dns")).ErrorType);
        // No status, no provider evidence: the app's own HTTP call failed.
        Assert.Equal("app_error", ErrorClassifier.Classify(new HttpRequestException("x")).ErrorType);
    }

    [Fact]
    public async Task Classify_ClientResultException_ReadsStatusAndBody()
    {
        // The body code alone makes it a context-limit error: the message names none of the context phrases.
        var context = await Failed(400, """{ "error": { "message": "request rejected", "type": "invalid_request_error", "code": "context_length_exceeded" } }""");
        Assert.Equal("context_limit", ErrorClassifier.Classify(context).ErrorType);

        var limited = await Failed(429, """{ "error": { "message": "slow down", "code": "rate_limit_exceeded" } }""");
        Assert.Equal("rate_limit", ErrorClassifier.Classify(limited).ErrorType);

        var unknown = await Failed(500, """{ "error": { "message": "oops" } }""");
        Assert.Equal("api_error", ErrorClassifier.Classify(unknown).ErrorType);

        // No response: the provider SDK's error class is still provider evidence; the transport failure decides the type.
        var refused = new ClientResultException("failed", null, new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        Assert.Equal("connection_error", ErrorClassifier.Classify(refused).ErrorType);
        Assert.Equal("api_error", ErrorClassifier.Classify(new ClientResultException("failed")).ErrorType);
    }

    [Fact]
    public void Classify_ResponseStatusFollowsErrorType()
    {
        Assert.Equal("error", ErrorClassifier.Classify(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests)).ResponseStatus);
        Assert.Equal("incomplete", ErrorClassifier.StatusFor("length"));
        Assert.Equal("incomplete", ErrorClassifier.StatusFor("max_turns"));
        Assert.Equal("incomplete", ErrorClassifier.StatusFor("max_budget_usd"));
        Assert.Equal("error", ErrorClassifier.StatusFor("content_filter"));
    }

    [Fact]
    public void ToolErrorType_KeepsKnownTypes()
    {
        foreach (var known in new[] { "rate_limit", "timeout", "cancelled", "denied", "auth_error", "invalid_request", "connection_error", "api_error" })
        {
            Assert.Equal(known, ErrorClassifier.ToolErrorType(known));
        }
        Assert.Equal("api_error", ErrorClassifier.ToolErrorType("context_limit"));
        Assert.Equal("api_error", ErrorClassifier.ToolErrorType(null));
    }

    [Theory]
    [MemberData(nameof(ToolOutputCases))]
    public void ToolOutputFailure_Fixture(string name)
    {
        var c = Runnable(ToolOutputFixture, name).Json;
        var output = c.GetProperty("output");
        var frameworkFailure = c.TryGetProperty("framework_failure", out var f) && f.GetBoolean();
        var expected = c.GetProperty("expected");
        var expectedType = expected.TryGetProperty("error_type", out var t) ? t.GetString() : null;

        foreach (var value in Shapes(output))
        {
            var (error, errorType) = ErrorClassifier.ToolOutcome(value, frameworkFailure, null);
            Assert.Equal(expected.GetProperty("error").GetBoolean(), error);
            Assert.Equal(expectedType, errorType);
        }
    }

    [Fact]
    public void ToolOutcome_KeepsFrameworkFailureCategory()
    {
        var output = JsonDocument.Parse("""{ "successful": false }""").RootElement;

        Assert.Equal((true, "denied"), ErrorClassifier.ToolOutcome(output, true, "denied"));
        Assert.Equal((true, (string?)null), ErrorClassifier.ToolOutcome(output, true, null));
    }

    [Fact]
    public void ToolOutcome_ParsesOnlyBoundedText()
    {
        var fits = """{"successful":false}""".PadLeft(ErrorClassifier.ToolOutputParseLimit);
        var over = """{"successful":false}""".PadLeft(ErrorClassifier.ToolOutputParseLimit + 1);

        Assert.True(ErrorClassifier.ToolOutputFailed(fits));
        Assert.False(ErrorClassifier.ToolOutputFailed(over));
        Assert.False(ErrorClassifier.ToolOutputFailed(new FailedResult()));
    }

    private static Exception ErrorOf(JsonElement error)
    {
        // Name-only JS/Python errors with a .NET counterpart are thrown as that type.
        if (error.EnumerateObject().Count() == 1 && error.TryGetProperty("name", out var name))
        {
            switch (name.GetString())
            {
                case "TimeoutError": return new TimeoutException();
                case "AbortError": return new OperationCanceledException();
            }
        }
        return FixtureException.FromJson(error);
    }

    // The output as each kind of value a .NET tool result can be.
    private static IEnumerable<object?> Shapes(JsonElement output)
    {
        switch (output.ValueKind)
        {
            case JsonValueKind.String:
                yield return output.GetString();
                break;
            case JsonValueKind.Null:
                yield return null;
                break;
            case JsonValueKind.True or JsonValueKind.False:
                yield return output.GetBoolean();
                break;
            case JsonValueKind.Object:
                yield return output;
                yield return JsonNode.Parse(output.GetRawText());
                yield return output.Deserialize<Dictionary<string, object?>>();
                yield return output.EnumerateObject().ToDictionary(p => p.Name, p => Plain(p.Value));
                break;
            default:
                yield return output;
                yield return JsonNode.Parse(output.GetRawText());
                break;
        }
    }

    private static object? Plain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Null => null,
        _ => e,
    };

    private static async Task<ClientResultException> Failed(int status, string body)
    {
        using var handler = new MockLlmHandler();
        handler.Script("openai.chat", JsonDocument.Parse($$"""{ "status": {{status}}, "json": {{body}} }""").RootElement);
        using var http = new HttpClient(handler, disposeHandler: false);
        var pipeline = ClientPipeline.Create(new ClientPipelineOptions
        {
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        });
        var message = pipeline.CreateMessage();
        message.Request.Method = "POST";
        message.Request.Uri = new Uri("https://llm.test/v1/chat/completions");
        message.Request.Content = BinaryContent.Create(BinaryData.FromString("{}"));
        await pipeline.SendAsync(message);
        return new ClientResultException(message.Response!);
    }

    private static FixtureCase Runnable(string fixture, string name)
    {
        var c = FixtureLoader.Load(fixture).Cases.Single(x => x.Name == name);
        if (Applicability.Check(fixture, c, new OpRegistry()) is { } skip) Assert.Skip(skip.Reason);
        return c;
    }

    private static TheoryData<string> Names(string fixture) => [.. FixtureLoader.Load(fixture).Cases.Select(c => c.Name)];

    private sealed class ThrottlingException : Exception;

    private sealed class AccessDeniedException : Exception;

    private sealed class FailedResult
    {
        public bool Successful { get; init; }
    }

    private sealed class LinkedError : Exception, IErrorEvidence
    {
        public Exception? Next { get; set; }

        public string? Name => "RetryError";

        public int? Status => null;

        public string? Code => null;

        public int? Errno => null;

        public JsonElement? Body => null;

        public JsonElement? Error => null;

        public Exception? Cause => Next;

        public Exception? LastError => Next;
    }
}
