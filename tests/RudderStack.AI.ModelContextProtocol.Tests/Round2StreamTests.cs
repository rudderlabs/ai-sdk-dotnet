extern alias Rudder;
using System.IO.Pipelines;
using System.Threading.Channels;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;
namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class Round2StreamTests
{
    private sealed class SessionTransport(ITransport inner, string? id) : ITransport
    {
        public string? SessionId => id;
        public ChannelReader<JsonRpcMessage> MessageReader => inner.MessageReader;
        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) => inner.SendMessageAsync(message, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamsWithSharedOptionsKeepRequestsSeparateAcrossGc(bool session)
    {
        var recorder = ServerTests.Recorder();
        var services = new ServiceCollection(); services.AddLogging();
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WeakReference<McpTracking.ServerState>? firstA = null;
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerTests.Configure(services.AddMcpServer(), recorder, o => o.IdentifyAsync = (context, _) => ValueTask.FromResult<McpIdentity?>(new() { UserId = McpValues.Text(context.Arguments?["text"]) ?? "initialize", AccountId = McpValues.Text(context.Arguments?["text"]) }))
            .WithCallToolHandler(async (context, ct) =>
            {
                var a = context.Params.Arguments!["text"].GetString() == "A";
                if (a)
                {
                    if (firstA is null)
                    {
                        firstA = new(McpTracking.Current!.State);
                    }
                    else { Assert.True(firstA.TryGetTarget(out var previous)); Assert.Same(previous, McpTracking.Current!.State); }
                }
                (a ? startedA : startedB).TrySetResult();
                await (a ? releaseA : releaseB).Task.WaitAsync(ct);
                return new CallToolResult { IsError = a, Content = [] };
            });
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        var aserver = new Pipe(); var aclient = new Pipe(); var bserver = new Pipe(); var bclient = new Pipe();
        await using var serverA = McpServer.Create(new SessionTransport(new StreamServerTransport(aserver.Reader.AsStream(), aclient.Writer.AsStream()), session ? "A-session" : null), options, null, provider);
        await using var serverB = McpServer.Create(new SessionTransport(new StreamServerTransport(bserver.Reader.AsStream(), bclient.Writer.AsStream()), session ? "B-session" : null), options, null, provider);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runA = serverA.RunAsync(stop.Token); var runB = serverB.RunAsync(stop.Token);
        await using var clientA = await McpClient.CreateAsync(new StreamClientTransport(aserver.Writer.AsStream(), aclient.Reader.AsStream()), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        await using var clientB = await McpClient.CreateAsync(new StreamClientTransport(bserver.Writer.AsStream(), bclient.Reader.AsStream()), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        try
        {
            static JsonRpcRequest Call(string user) => new() { Id = new(100), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = user } } };
            var a = clientA.SendRequestAsync(Call("A"), stop.Token); await startedA.Task.WaitAsync(stop.Token);
            var b = clientB.SendRequestAsync(Call("B"), stop.Token); await startedB.Task.WaitAsync(stop.Token);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            releaseA.TrySetResult(); await a; releaseB.TrySetResult(); await b;
            Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
            var tracks = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called").ToArray();
            Assert.Equal(2, tracks.Length);
            Assert.Contains(tracks, t => McpValues.Text(t["userId"]) == "A");
            Assert.Contains(tracks, t => McpValues.Text(t["userId"]) == "B");
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var again = await clientA.SendRequestAsync(Call("A"), stop.Token);
            Assert.True(again.Result?["isError"]?.GetValue<bool>());
            Assert.True(firstA!.TryGetTarget(out var surviving));
            Assert.True(surviving.Key!.TryGetTarget(out var owner));
            Assert.Same(serverA, owner);
        }
        finally { await stop.CancelAsync(); await Task.WhenAll(runA, runB); }
    }
}
