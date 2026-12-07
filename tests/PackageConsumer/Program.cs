using Microsoft.Extensions.DependencyInjection;
using RudderStack.AI;
using RudderStack.AI.ModelContextProtocol;

new ServiceCollection().AddMcpServer().WithRudderStack(o => o.RequestContext = new() { Enabled = true });

// Touches every public entry point of the packages; add each new one here.
Console.WriteLine(string.Join(
    ' ',
    RudderStackAI.LibraryName,
    RudderStackAI.Version,
    RudderStackAI.SpecVersion,
    RudderStackAI.SystemAnonymousId));
