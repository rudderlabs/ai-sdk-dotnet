extern alias Rudder;

using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class WriteTests
{
    private sealed class Transport : ITransport
    {
        internal readonly Channel<JsonRpcMessage> Incoming = Channel.CreateUnbounded<JsonRpcMessage>();
        internal readonly Channel<JsonRpcMessage> Attempted = Channel.CreateUnbounded<JsonRpcMessage>();
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Hold;
        internal bool Fail;
        public string? SessionId => "issued-session";
        public ChannelReader<JsonRpcMessage> MessageReader => Incoming.Reader;
        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            Attempted.Writer.TryWrite(message);
            if (Hold) await Release.Task.WaitAsync(cancellationToken);
            if (Fail) throw new IOException("Synthetic failed response write");
        }
        public ValueTask DisposeAsync() { Release.TrySetResult(); Incoming.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FinalWriteControlsErrorTextAndRuleProperties(bool fail, bool expires)
    {
        var recorder = ServerTests.Recorder();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        if (expires) RudderStackAI.Clock = clock;
        var transport = new Transport(); var services = new ServiceCollection(); services.AddLogging();
        ServerTests.Configure(services.AddMcpServer(), recorder);
        await using var provider = services.BuildServiceProvider(); await using var server = McpServer.Create(transport, provider.GetRequiredService<IOptions<McpServerOptions>>().Value);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); stop.CancelAfter(TimeSpan.FromSeconds(15));
        var running = server.RunAsync(stop.Token);
        await transport.Incoming.Writer.WriteAsync(new JsonRpcRequest { Id = new RequestId(0), Method = "initialize", Params = new JsonObject { ["protocolVersion"] = "2025-11-25", ["clientInfo"] = new JsonObject { ["name"] = "writer", ["version"] = "1.0.0" }, ["capabilities"] = new JsonObject() } }, stop.Token);
        await transport.Attempted.Reader.ReadAsync(stop.Token);
        Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
        transport.Hold = true; transport.Fail = fail;
        await transport.Incoming.Writer.WriteAsync(new JsonRpcRequest { Id = new RequestId(1), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "error" } } }, stop.Token);
        await transport.Attempted.Reader.ReadAsync(stop.Token);
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        var flushing = RudderStackAI.ShutdownAsync(timeout: TimeSpan.FromSeconds(20), ct: stop.Token);
        Assert.False(flushing.IsCompleted);
        if (expires) clock.Advance(TimeSpan.FromSeconds(10));
        else transport.Release.TrySetResult();
        Assert.True(await flushing);
        var called = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!.AsObject();
        Assert.Equal(fail || expires ? null : "Denied for [email]", McpValues.Text(called["error_message"]));
        Assert.Equal(fail || expires, called["result_size_bytes"] is null);
        var declared = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "record_created")["properties"]!.AsObject();
        Assert.Equal(fail || expires, declared["created"] is null);
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
        transport.Release.TrySetResult();
        await stop.CancelAsync(); await running;
        RudderStackAI.Clock = TimeProvider.System;
    }
}
