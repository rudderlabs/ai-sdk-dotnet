using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static RudderStack.AI.Check.Json;

namespace RudderStack.AI.Check;

internal sealed partial class Arguments
{
    [GeneratedRegex(@"^-[0-9]+\n?\z|^-[0-9]*\.[0-9]+\n?\z")]
    private static partial Regex NegativeNumber();
    private static bool IsNegativeNumber(string arg)
    {
        var number = string.Concat(arg.EnumerateRunes().Select(r => Rune.GetUnicodeCategory(r) == UnicodeCategory.DecimalDigitNumber ? "0" : r.ToString()));
        return NegativeNumber().IsMatch(number);
    }
    [GeneratedRegex("_([a-z])")]
    private static partial Regex CamelPattern();
    private static readonly Dictionary<string, string> CheckFlags = new()
    {
        ["spec"] = "value",
        ["client-schema"] = "value",
        ["user-id"] = "value",
        ["mcp-user-id"] = "value",
        ["capture-policy"] = "value",
        ["capture-content"] = "flag",
        ["no-ai-events"] = "flag",
        ["expect-session"] = "flag",
        ["expect-joins"] = "flag",
        ["mcp-anonymous"] = "flag",
        ["expect-legacy"] = "list",
        ["absent"] = "list",
        ["feature"] = "list",
        ["surface"] = "list",
        ["failed-interaction"] = "list",
        ["mcp-server"] = "list",
        ["mcp-intent"] = "list",
        ["client-surface"] = "list",
        ["client-opt-out"] = "list",
        ["feedback-endpoint"] = "list"
    };
    internal List<string> Positionals { get; } = [];
    private readonly HashSet<string> _flags = [];
    private readonly Dictionary<string, string> _values = [];
    private readonly Dictionary<string, List<string>> _lists = [];
    internal bool Flag(string name) => _flags.Contains(name);
    internal string? Value(string name) => _values.GetValueOrDefault(name);
    internal List<string> List(string name) => _lists.GetValueOrDefault(name) ?? [];
    private sealed record Option(string Flag, string? Kind, string? Explicit);
    internal static Arguments Parse(string[] args, bool check)
    {
        var flags = check ? CheckFlags : [];
        var positionalCount = check ? 1 : 2;
        Option? Find(string arg)
        {
            if (!arg.StartsWith('-') || arg == "-") return null;
            if (arg.StartsWith("--", StringComparison.Ordinal) && flags.TryGetValue(arg[2..], out var kind)) return new(arg, kind, null);
            var eq = arg.IndexOf('=');
            var flag = eq >= 0 ? arg[..eq] : "";
            if (flag.StartsWith("--", StringComparison.Ordinal) && flags.TryGetValue(flag[2..], out kind)) return new(flag, kind, arg[(eq + 1)..]);
            if (IsNegativeNumber(arg) || arg.Contains(' ')) return null;
            return new(arg, null, null);
        }
        var options = new Dictionary<int, Option>();
        var pattern = "";
        for (var i = 0; i < args.Length; i++)
        {
            if (pattern.Contains('-'))
            {
                pattern += "A";
            }
            else if (args[i] == "--")
            {
                pattern += "-";
            }
            else
            {
                var found = Find(args[i]);
                if (found != null) options[i] = found;
                pattern += found != null ? "O" : "A";
            }
        }
        var parsed = new Arguments();
        var extras = new List<string>();
        int ConsumePositionals(int start)
        {
            for (var n = positionalCount - parsed.Positionals.Count; n > 0; n--)
            {
                var match = Regex.Match(pattern[start..], "^" + string.Concat(Enumerable.Repeat("(-*A-*)", n)));
                if (!match.Success) continue;
                foreach (var group in match.Groups.Cast<Group>().Skip(1))
                {
                    var taken = args.Skip(start).Take(group.Length).ToList();
                    if (group.Value.Contains('-')) taken.Remove("--");
                    parsed.Positionals.AddRange(taken);
                    start += group.Length;
                }
                return start;
            }
            return start;
        }
        int ConsumeOptional(int start, Option option)
        {
            var (flag, kind, explicitValue) = option;
            if (kind == null) { extras.Add(flag); return start + 1; }
            if (kind == "flag")
            {
                if (explicitValue != null) throw new UsageError($"argument {flag}: ignored explicit argument");
                parsed._flags.Add(flag[2..]);
                return start + 1;
            }
            var value = explicitValue;
            var stop = start + 1;
            if (value == null && stop < pattern.Length && pattern[stop] == 'A') value = args[stop++];
            if (value == null) throw new UsageError($"argument {flag}: expected one argument");
            if (flag == "--client-opt-out" && !new[] { "client_prompt", "client_response", "client_feedback", "server_feedback" }.Contains(value)) throw new UsageError($"argument {flag}: invalid choice: {value}");
            if (kind == "list")
            {
                if (!parsed._lists.TryGetValue(flag[2..], out var list)) parsed._lists[flag[2..]] = list = [];
                list.Add(value);
            }
            else
            {
                parsed._values[flag[2..]] = value;
            }

            return stop;
        }
        var start = 0;
        var last = options.Count == 0 ? -1 : options.Keys.Max();
        while (start <= last)
        {
            var next = options.Keys.Where(i => i >= start).Min();
            if (start != next)
            {
                var end = ConsumePositionals(start);
                if (end > start) { start = end; continue; }
            }
            if (!options.ContainsKey(start)) { extras.AddRange(args.Skip(start).Take(next - start)); start = next; }
            start = ConsumeOptional(start, options[start]);
        }
        extras.AddRange(args.Skip(ConsumePositionals(start)));
        if (parsed.Positionals.Count < positionalCount) throw new UsageError("missing arguments");
        if (extras.Count > 0) throw new UsageError("unrecognized arguments: " + string.Join(" ", extras));
        return parsed;
    }
    internal CapturePolicy Policy(TextWriter? stderr = null)
    {
        var raw = Value("capture-policy");
        object? policy = null;
        if (raw != null)
        {
            // Policies use JSON.parse in Node, rather than the capture parser's exact integers.
            static object? Convert(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var output = new Dictionary<string, object?>();
                    foreach (var property in value.EnumerateObject()) output[property.Name] = Convert(property.Value);
                    return output;
                }
                return value.ValueKind switch
                {
                    JsonValueKind.Array => value.EnumerateArray().Select(Convert).ToList(),
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
            }
            try
            {
                using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = MaxNestingDepth });
                policy = Convert(document.RootElement);
            }
            catch (JsonException) { throw new UsageError("argument --capture-policy: invalid JSON"); }
            // Node's captureContentOf coerces non-objects and accepts null as an unset level.
            if (policy is Dictionary<string, object?> m)
            {
                static string Camel(string key) => CamelPattern().Replace(key, m => m.Groups[1].Value.ToUpperInvariant());
                static Dictionary<string, object?> Normalize(Dictionary<string, object?> input)
                {
                    var output = new Dictionary<string, object?>();
                    foreach (var (key, value) in input) output[Camel(key)] = value;
                    return output;
                }
                m = Normalize(m);
                policy = m;
                var keys = new[] { "default", "answerText", "llmCalls", "spans", "feedbackText", "scoreExplanation", "intentSummary", "callReason", "errorMessage" };
                static void Validate(Dictionary<string, object?> values, string[] allowed, string where)
                {
                    foreach (var (k, v) in values)
                    {
                        if (!allowed.Contains(k)) throw new UsageError($"argument --capture-policy: {where}.{Camel(k)} is not a captureContent option");
                        if (k == "spans" && where == "captureContent") continue;
                        if (v is not bool) throw new UsageError($"argument --capture-policy: {where}.{Camel(k)} must be a boolean");
                    }
                }
                Validate(m, keys, "captureContent");
                if (m.ContainsKey("spans") && Get(m, "spans") is not bool)
                {
                    var value = Get(m, "spans");
                    var spans = value as Dictionary<string, object?> ?? (value is List<object?> array
                        ? array.Select((v, i) => new KeyValuePair<string, object?>(i.ToString(CultureInfo.InvariantCulture), v)).ToDictionary()
                        : throw new UsageError("argument --capture-policy: captureContent.spans must be a boolean or an object"));
                    spans = Normalize(spans);
                    m["spans"] = spans;
                    Validate(spans, ["default", "messages", "toolCalls", "http"], "captureContent.spans");
                }
            }
            else if (policy != null && policy is not bool)
            {
                var kind = policy is string ? "string" : policy is List<object?> ? "object" : "number";
                policy = policy is List<object?> || Truthy(policy);
                stderr?.Write($"[rudderstack-ai] captureContent {kind} read as {(policy is true ? "true" : "false")}; pass a boolean or an object\n");
            }
        }
        return new(Flag("capture-content"), policy);
    }
}

internal sealed class CapturePolicy(bool on, object? policy)
{
    private bool Key(string name)
    {
        if (policy is Dictionary<string, object?> m) return Get(m, name) is bool b ? b : Get(m, "default") is bool d ? d : on;
        return policy == null ? on : policy is List<object?> || Truthy(policy);
    }
    internal bool IntentSummaryOff => Get(Obj(policy), "intentSummary") is false;
    // The default chain alone: no per-kind key sends requested_fields.
    internal bool Fallback => Key("default");
    internal bool Keeps(string field) => Key(field switch
    {
        "prompt_text" or "response_text" => "answerText",
        "feedback_text" or "capability_detail" => "feedbackText",
        "explanation" => "scoreExplanation",
        "input_messages" or "output_text" or "output_tool_calls" => "llmCalls",
        "call_reason" => "callReason",
        "error_message" => "errorMessage",
        _ => field
    });
}
