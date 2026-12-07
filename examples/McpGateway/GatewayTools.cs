using System.ComponentModel;
using ModelContextProtocol.Server;

namespace RudderStack.AI.Examples.McpGateway;

[McpServerToolType]
internal sealed class GatewayTools
{
    [McpServerTool(Name = "echo"), Description("Echo a short message.")]
    public static string Echo(string text) => text;

    [McpServerTool(Name = "add"), Description("Add two integers.")]
    public static int Add(int left, int right) => left + right;
}
