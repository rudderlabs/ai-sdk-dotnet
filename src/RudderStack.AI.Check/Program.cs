using System.Runtime.ExceptionServices;
using System.Text;

namespace RudderStack.AI.Check;

internal static class Program
{
    internal const string Usage = """
usage: dnx RudderStack.AI.Check check <events.jsonl> [flags]
       dnx RudderStack.AI.Check what-changes <before.jsonl> <after.jsonl>

check flags (repeat the list flags once per value):
  --spec <file>                 AI events spec schema (default: the one this SDK emits)
  --client-schema <file>        browser AI events schema (default: the one shipped with this SDK)
  --capture-content             the plan sets capture_content: true
  --capture-policy <json>       the plan's capture_content object, snake_case keys
                                ({"default": false, "call_reason": true}); over --capture-content
  --expect-legacy <event>       legacy event that must still be sent
  --absent <event>              legacy event that must not appear (its switch is off)
  --no-ai-events                captured with the AI events switch off: no AI event may appear
  --feature <value>             allowed feature values
  --surface <value>             allowed surface values
  --user-id <id>                userId expected on user-triggered server prompts and answers, and on server
                                feedback that carries one
  --mcp-user-id <id>            userId every MCP event carries: the authenticated subject
  --mcp-anonymous               the MCP server runs without auth: MCP events carry no userId and
                                anonymousId ai_system (not with --mcp-user-id)
  --expect-session              user-triggered server prompts and answers carry context.sessionId
  --expect-joins                the browser was driven with the server's IDs: every client/server gap fails
  --client-surface <[feature:]surface>
                                a surface (of one feature, or all) with a browser client: only its turns
                                need client copies
  --client-opt-out <copy>       client_prompt, client_response, client_feedback or server_feedback:
                                a copy the plan opts out of (fails if sent)
  --feedback-endpoint <[[feature:]surface:]type>
                                action_type with a planned endpoint: its browser copy needs a server one on
                                the turns of that feature and surface (all, when left out)
  --failed-interaction <id>     interaction the app failed and caught: its answer must report the failure
  --mcp-server <name>           allowed MCP server_name values
  --mcp-intent <[server:]intent>
                                allowed opt-in request_context intents (off by default; other is implied); without a server name
                                allowed on every server

exit code: 0 pass, 1 a check failed, 2 bad usage or an unreadable file
""" + "\n";
    private static int Main(string[] args) => Run(args, Console.Out, Console.Error);
    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        // Parsing, schema comparisons and report walks all share this stack. Allow Go's
        // 10,000-container JSON limit without exhausting the default CLI/test thread stack.
        var code = 0;
        ExceptionDispatchInfo? failure = null;
        var worker = new Thread(() =>
        {
            try { code = RunCore(args, stdout, stderr); }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
        }, 64 * 1024 * 1024);
        worker.Start();
        worker.Join();
        failure?.Throw();
        return code;
    }
    private static int RunCore(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Any(a => a is "-h" or "--help")) { stdout.Write(Usage); return 0; }
        var output = new StringBuilder();
        void Print(string line) => output.Append(line).Append('\n');
        try
        {
            int code;
            if (args.Length > 0 && args[0] == "what-changes")
            {
                var parsed = Arguments.Parse(args[1..], false);
                code = WhatChanges.Run(Json.Load(parsed.Positionals[0]), Json.Load(parsed.Positionals[1]), Print);
            }
            else if (args.Length > 0 && args[0] == "check")
            {
                var parsed = Arguments.Parse(args[1..], true);
                if (parsed.Flag("mcp-anonymous") && parsed.Value("mcp-user-id") != null)
                    throw new UsageError("argument --mcp-anonymous: not allowed with argument --mcp-user-id");
                var events = Json.Load(parsed.Positionals[0]);
                var schemas = new Schemas(parsed.Value("spec"), parsed.Value("client-schema"));
                code = Events.Check(events, schemas, parsed, Print, stderr);
            }
            else
            {
                throw new UsageError(args.Length > 0 ? "unknown command " + args[0] : "no command");
            }

            stdout.Write(output.ToString());
            return code;
        }
        catch (UsageError e) { stderr.Write("error: " + e.Message + "\n" + Usage); return 2; }
        catch (CheckError e) { stderr.Write("error: " + e.Message + "\n"); return 2; }
    }
}
