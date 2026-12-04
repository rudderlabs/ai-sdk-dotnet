extern alias Rudder;

using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Rudder::RudderStack;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ErrorReporterTests : IDisposable
{
    private const string Secret = "Bearer sk-live-4c1d";
    private readonly FakeTimeProvider clock = new();
    private readonly List<string> warnings = [];
    private readonly List<string> debug = [];

    public ErrorReporterTests()
    {
        RudderStackAI.ResetForTests();
        RudderStackAI.Clock = clock;
        Warnings.Sink = warnings.Add;
        DebugLog.Sink = debug.Add;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DebugLog.EnvironmentVariable, null);
        RudderStackAI.ResetForTests();
    }

    private static InvalidOperationException SecretError() =>
        new($"401 for {Secret}", new HttpRequestException($"body {{\"key\":\"{Secret}\"}}"));

    [Fact]
    public void ErrorReporter_HookCalledOncePerKindPerMinute()
    {
        var calls = new List<(Exception Error, ErrorInfo Info)>();
        RudderStackAI.Configure(o => o.OnError = (e, i) => calls.Add((e, i)));
        var first = new InvalidOperationException("one");

        ErrorReporter.Report(ErrorKind.Internal, "track", first);
        clock.Advance(TimeSpan.FromSeconds(30));
        ErrorReporter.Report(ErrorKind.Internal, "track", new InvalidOperationException("two"));
        ErrorReporter.Report(ErrorKind.FlushFailed, "flush", null);
        Assert.Equal(2, calls.Count);

        clock.Advance(TimeSpan.FromSeconds(31));
        ErrorReporter.Report(ErrorKind.Internal, "end", null);

        Assert.Equal(3, calls.Count);
        Assert.Same(first, calls[0].Error);
        Assert.Equal(new ErrorInfo(ErrorKind.Internal, "track", null), calls[0].Info);
        Assert.Equal(new ErrorInfo(ErrorKind.FlushFailed, "flush", null), calls[1].Info);
        var made = Assert.IsType<RudderStackAIException>(calls[2].Error);
        Assert.Equal(ErrorKind.Internal, made.Kind);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ErrorReporter_PassesReason()
    {
        ErrorInfo? seen = null;
        RudderStackAI.Configure(o => o.OnError = (_, i) => seen = i);

        ErrorReporter.Report(ErrorKind.PauseRefused, "pause", null, "in_callback");

        Assert.Equal(new ErrorInfo(ErrorKind.PauseRefused, "pause", "in_callback"), seen);
    }

    [Fact]
    public void ErrorReporter_HookThatThrows_IsSwallowed()
    {
        var calls = 0;
        RudderStackAI.Configure(o => o.OnError = (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("hook bug");
        });

        ErrorReporter.Report(ErrorKind.UserCallback, "redact", new FormatException());
        clock.Advance(TimeSpan.FromSeconds(61));
        ErrorReporter.Report(ErrorKind.UserCallback, "redact", new FormatException());

        Assert.Equal(2, calls);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ErrorReporter_NoHook_WarningCarriesTypeOnly()
    {
        ErrorReporter.Report(ErrorKind.FlushFailed, "flush", SecretError());
        ErrorReporter.Report(ErrorKind.FlushFailed, "flush", SecretError());
        clock.Advance(TimeSpan.FromHours(2));
        ErrorReporter.Report(ErrorKind.FlushFailed, "flush", SecretError());
        ErrorReporter.Report(ErrorKind.LimitReached, "MaxOpenInteractions", null);

        Assert.Equal(2, warnings.Count); // one per kind per process
        var line = warnings[0];
        Assert.StartsWith("[rudderstack-ai] ", line, StringComparison.Ordinal);
        Assert.Contains("flush_failed", line, StringComparison.Ordinal);
        Assert.Contains("flush", line, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException", line, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-live", line, StringComparison.Ordinal);
        Assert.DoesNotContain("401", line, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpRequestException", line, StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", line, StringComparison.Ordinal);
        Assert.Contains("limit_reached", warnings[1], StringComparison.Ordinal);
        Assert.Contains("RudderStack.AI.RudderStackAIException", warnings[1], StringComparison.Ordinal);
        Assert.Empty(debug);
    }

    [Fact]
    public void DebugLog_Exception_TypeOnly()
    {
        DebugLog.Write("not enabled", SecretError());
        Assert.Empty(debug);

        Environment.SetEnvironmentVariable(DebugLog.EnvironmentVariable, "1");
        DebugLog.Write("track failed", SecretError());
        RudderStackAI.Configure(o => o.OnError = (_, _) => throw new InvalidOperationException(Secret));
        ErrorReporter.Report(ErrorKind.Internal, "emit", SecretError());

        Assert.Equal(3, debug.Count); // the direct line, the report, the hook that threw
        Assert.All(debug, line =>
        {
            Assert.StartsWith("[rudderstack-ai] ", line, StringComparison.Ordinal);
            Assert.Contains("System.InvalidOperationException", line, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-live", line, StringComparison.Ordinal);
            Assert.DoesNotContain("401", line, StringComparison.Ordinal);
            Assert.DoesNotContain("HttpRequestException", line, StringComparison.Ordinal);
        });
        Assert.Contains("internal", debug[1], StringComparison.Ordinal);
        Assert.Contains("emit", debug[1], StringComparison.Ordinal);

        Environment.SetEnvironmentVariable(DebugLog.EnvironmentVariable, "");
        DebugLog.Write("off again");
        Assert.Equal(3, debug.Count);
    }

    [Fact]
    public void ErrorKind_SerialisesSnakeCase_AllNine()
    {
        var expected = new Dictionary<ErrorKind, string>
        {
            [ErrorKind.Internal] = "internal",
            [ErrorKind.UserCallback] = "user_callback",
            [ErrorKind.PauseRefused] = "pause_refused",
            [ErrorKind.CreditsUnstable] = "credits_unstable",
            [ErrorKind.LimitReached] = "limit_reached",
            [ErrorKind.RedactionTimeout] = "redaction_timeout",
            [ErrorKind.FlushTimeout] = "flush_timeout",
            [ErrorKind.FlushFailed] = "flush_failed",
            [ErrorKind.ClientOutdated] = "client_outdated",
        };

        Assert.Equal(expected.Keys.Order(), Enum.GetValues<ErrorKind>().Order());
        foreach (var (kind, wire) in expected)
        {
            Assert.Equal($"\"{wire}\"", JsonSerializer.Serialize(kind));
            Assert.Equal(kind, JsonSerializer.Deserialize<ErrorKind>($"\"{wire}\""));
            Assert.Equal(wire, kind.ToWire());
        }
        Assert.Equal("{\"Kind\":\"redaction_timeout\",\"Where\":\"redact\",\"Reason\":null}",
            JsonSerializer.Serialize(new ErrorInfo(ErrorKind.RedactionTimeout, "redact", null)));
    }

    [Fact]
    public void Configure_NewOnError_RearmsEveryKind()
    {
        var first = 0;
        var second = 0;
        RudderStackAI.Configure(o => o.OnError = (_, _) => first++);
        ErrorReporter.Report(ErrorKind.Internal, "track", null);
        RudderStackAI.Configure(o => o.OnError = (_, _) => second++);
        ErrorReporter.Report(ErrorKind.Internal, "track", null);
        RudderStackAI.Configure(o => o.EmitSpans = true); // same hook: still rate-limited
        ErrorReporter.Report(ErrorKind.Internal, "track", null);

        Assert.Equal(1, first);
        Assert.Equal(1, second);

        ErrorReporter.Report(ErrorKind.LimitReached, "x", null);
        RudderStackAI.Configure(o => o.OnError = null);
        ErrorReporter.Report(ErrorKind.LimitReached, "x", null);
        Assert.Single(warnings);
    }

    [Fact]
    public void Configure_NewClassifier_RearmsUserCallback()
    {
        ErrorReporter.Report(ErrorKind.UserCallback, "classifier", null);
        ErrorReporter.Report(ErrorKind.Internal, "track", null);
        RudderStackAI.Configure(o => o.Classifier = new ClassifierOptions { Classify = (_, _) => Task.FromResult<ClassifyResult?>(null) });
        ErrorReporter.Report(ErrorKind.UserCallback, "classifier", null);
        ErrorReporter.Report(ErrorKind.Internal, "track", null);

        Assert.Equal(3, warnings.Count);
        Assert.Contains("user_callback", warnings[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Warnings_OnceAndEvery()
    {
        Warnings.Once("k", "first");
        Warnings.Once("k", "second");
        Warnings.Once("r", "rate", TimeSpan.FromSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(59));
        Warnings.Once("r", "rate");
        clock.Advance(TimeSpan.FromSeconds(1));
        Warnings.Once("r", "rate", TimeSpan.FromSeconds(60));
        Warnings.Rearm("k");
        Warnings.Once("k", "third");

        Assert.Equal(["[rudderstack-ai] first", "[rudderstack-ai] rate", "[rudderstack-ai] rate", "[rudderstack-ai] third"], warnings);
    }

    [Fact]
    public void Configure_NewAnalyticsClient_RearmsClientWarnings()
    {
        Warnings.Once(Warnings.NoClient, "no client");
        Warnings.Once(Warnings.TrackFailed, "track failed");
        RudderStackAI.Configure(o => o.EmitSpans = true);
        Warnings.Once(Warnings.NoClient, "no client");
        Assert.Equal(2, warnings.Count);

        using var client = new RudderClient("write-key");
        RudderStackAI.Configure(o => o.Analytics = client);
        Warnings.Once(Warnings.NoClient, "no client");
        Warnings.Once(Warnings.TrackFailed, "track failed");
        Assert.Equal(4, warnings.Count);
    }

    [Fact]
    public void ErrorReporter_FailingSink_NeverThrows()
    {
        Warnings.Sink = _ => throw new IOException("stderr closed");
        DebugLog.Sink = _ => throw new IOException("stderr closed");
        Environment.SetEnvironmentVariable(DebugLog.EnvironmentVariable, "1");

        ErrorReporter.Report(ErrorKind.Internal, "track", SecretError());
        Warnings.Once("k", "x");
        DebugLog.Write("x");
    }
}
