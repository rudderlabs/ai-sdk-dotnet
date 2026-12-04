namespace RudderStack.AI;

/// <summary>
/// A tool call the model made, for <see cref="Interaction.RecordToolCall(ToolCall)"/>. With an <see cref="Id"/>, a second report of
/// the same call (a wrapper, then a framework callback) is not counted again; its name and outcome fill in.
/// </summary>
public sealed record ToolCall
{
    /// <summary>The provider's tool-call ID.</summary>
    public string? Id { get; init; }

    /// <summary>The tool name; <c>mcp__server__tool</c> splits into the server and the tool.</summary>
    public string? Name { get; init; }

    /// <summary>The arguments as the model sent them; read only by declared tool events.</summary>
    public object? Arguments { get; init; }

    /// <summary>The MCP server that ran the tool.</summary>
    public string? McpServer { get; init; }

    /// <summary>The tool that ran this one (a subagent's tool).</summary>
    public string? ParentTool { get; init; }

    /// <summary>The agent that asked for the call.</summary>
    public string? AgentName { get; init; }

    /// <summary>Whether it failed; null while the outcome is unknown.</summary>
    public bool? Error { get; init; }

    /// <summary>The failure's category (<c>denied</c>, <c>timeout</c>, ...); else <c>api_error</c>.</summary>
    public string? ErrorType { get; init; }

    /// <summary>How long it ran, in milliseconds.</summary>
    public double? DurationMs { get; init; }

    /// <summary>What it returned; read for declared tool events and <c>result_size_bytes</c>.</summary>
    public object? Result { get; init; }

    /// <summary>The call is the forced structured-output tool: left out at the end unless it got a result or its event.</summary>
    public bool StructuredCandidate { get; init; }

    // The ID is a framework's local run key, not the provider's tool-call ID: never sent as tool_call_id, never awaited.
    internal bool LocalId { get; init; }
}

/// <summary>How a recorded tool call went, for <see cref="Interaction.RecordToolResult"/>.</summary>
public sealed record ToolResult
{
    /// <summary>The tool-call ID the call was recorded under; results for IDs this interaction never recorded are ignored.</summary>
    public string? Id { get; init; }

    /// <summary>The tool name, for a forced structured-output call recorded without an ID.</summary>
    public string? Name { get; init; }

    /// <summary>What it returned; an output with <c>successful: false</c> counts as a failure.</summary>
    public object? Result { get; init; }

    /// <summary>Whether it failed; null when unknown.</summary>
    public bool? Error { get; init; }

    /// <summary>The failure's category; else <c>api_error</c>.</summary>
    public string? ErrorType { get; init; }

    /// <summary>How long it ran, in milliseconds.</summary>
    public double? DurationMs { get; init; }

    /// <summary>The result belongs to the forced structured-output tool.</summary>
    public bool StructuredCandidate { get; init; }

    // A wrapper read a failure from the output itself (successful: false): a declared tool event then carries error_type api_error.
    internal bool OutputFailure { get; init; }
}
