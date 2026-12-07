using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace RudderStack.AI.ModelContextProtocol;

/// <summary>Tracking for servers built with the official MCP C# SDK.</summary>
public static partial class RudderStackMcpExtensions
{
    /// <summary>Adds one tracking pipeline. A later call replaces its options.</summary>
    public static IMcpServerBuilder WithRudderStack(this IMcpServerBuilder builder, Action<RudderStackMcpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new RudderStackMcpOptions();
        configure?.Invoke(options);
        Validate(options);
        var registration = builder.Services.FirstOrDefault(s => s.ServiceType == typeof(McpTracking))?.ImplementationInstance as McpTracking;
        if (registration is not null) { registration.Options = options; return builder; }
        registration = new McpTracking(options);
        builder.Services.AddSingleton(registration);
        builder.Services.AddHttpContextAccessor();
        var tracking = registration;
        builder.Services.Configure<McpServerOptions>(o =>
        {
            o.Filters.Message.IncomingFilters.Add(next => async (context, ct) =>
            {
                var request = await tracking.BeforeIncoming(context, ct).ConfigureAwait(false);
                using var scope = McpTracking.Enter(request);
                using var cancellation = ct.Register(() => McpTracking.Cancelled(request));
                if (request?.Injected != true) await next(context, ct).ConfigureAwait(false);
            });
            o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
            {
                var completion = tracking.BeforeOutgoing(context);
                var accepted = false;
                try { await next(context, ct).ConfigureAwait(false); accepted = true; }
                finally { McpTracking.OutgoingFinished(completion is { ElicitationSend: false } ? completion with { Wire = McpTracking.Wire(context.JsonRpcMessage) } : completion, accepted); }
            });
            o.Filters.Request.ReadResourceFilters.Add(TrackHandler);
            o.Filters.Request.GetPromptFilters.Add(TrackHandler);
            o.Filters.Request.ListToolsFilters.Add(next => async (context, ct) =>
            {
                var result = await next(context, ct).ConfigureAwait(false);
                return tracking.ListTools(context.Server, result, context.Params?.Cursor);
            });
        });
        builder.Services.PostConfigure<McpServerOptions>(o =>
        {
#pragma warning disable MCPEXP002 // The SDK rejects ordinary call-tool filters with an explicit alternate handler.
            if (o.Handlers.CallToolWithAlternateHandler is null) o.Filters.Request.CallToolFilters.Add(TrackHandler);
#pragma warning restore MCPEXP002
        });
        return builder;
    }

    private static McpRequestHandler<TParams, TResult> TrackHandler<TParams, TResult>(McpRequestHandler<TParams, TResult> next) => async (context, ct) =>
    {
        var request = McpTracking.Current;
        try { return await next(context, ct).ConfigureAwait(false); }
        finally { McpTracking.HandlerFinished(request); }
    };

    private static void Validate(RudderStackMcpOptions o)
    {
#pragma warning disable CS0618 // The deprecated option remains supported by the reference wrappers.
        if (o.FeedbackRequests is not null && o.CapabilityRequests is not null) throw new ArgumentException("FeedbackRequests and CapabilityRequests cannot coexist.");
#pragma warning restore CS0618
        if (o.ClientSeenWindow < TimeSpan.Zero) throw new ArgumentException("ClientSeenWindow must not be negative.");
        if (o.Transport is not (null or "stdio" or "sse" or "streamable_http")) throw new ArgumentException("Unknown Transport.");
        foreach (var rule in o.EventRules?.Values ?? [])
            if (string.IsNullOrWhiteSpace(rule.Event) || rule.Event.StartsWith("ai_", StringComparison.Ordinal) || rule.Event.StartsWith("mcp_", StringComparison.Ordinal)) throw new ArgumentException("Declared event names must be nonblank and cannot start with ai_ or mcp_.");
    }
}
