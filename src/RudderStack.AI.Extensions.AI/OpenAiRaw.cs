using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI;

/// <summary>
/// What the OpenAI .NET client's raw chat completion (or stream chunk) says that <c>IChatClient</c> maps away: an SSE
/// <c>error</c> event, <c>usage.cost</c>, refusals and the choices after the first. Read from the update's or response's
/// <see cref="ChatResponseUpdate.RawRepresentation"/>; anything else (another provider) adds nothing.
/// </summary>
internal sealed class RawFacts
{
    // System.ClientModel is not referenced here: its writer is reached by reflection, once per raw type.
    private static readonly ConcurrentDictionary<Type, Func<object, string?>?> Writers = new();

    private readonly Dictionary<(int Choice, int Tool), (string? Id, string? Name, StringBuilder Arguments)> extraCalls = [];

    /// <summary>The <c>error</c> object of a stream event: the call failed even though the client did not throw.</summary>
    internal (string? Type, string? Message)? Error { get; private set; }

    /// <summary>The gateway-reported <c>usage.cost</c>.</summary>
    internal double? Cost { get; private set; }

    /// <summary>The response's <c>service_tier</c> (core normalizes it).</summary>
    internal string? ServiceTier { get; private set; }

    /// <summary>The first choice carried refusal text.</summary>
    internal bool Refusal { get; private set; }

    /// <summary>Reads one raw update or response; true when it carried first-choice refusal text (a first token).</summary>
    internal bool Add(object? raw)
    {
        try
        {
            if (Json(raw) is not { } json) return false;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                Error = (Str(error, "code") ?? Str(error, "type"), Str(error, "message"));
            }
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
                && usage.TryGetProperty("cost", out var cost))
            {
                Cost = CostCalculator.ReportedCost(cost) ?? Cost;
            }
            if (Str(root, "service_tier") is { Length: > 0 } tier) ServiceTier = tier;

            var refused = false;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                var position = 0;
                foreach (var choice in choices.EnumerateArray())
                {
                    var index = choice.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) ? n : position;
                    position++;
                    var body = choice.TryGetProperty("message", out var m) ? m : choice.TryGetProperty("delta", out var d) ? d : default;
                    if (body.ValueKind != JsonValueKind.Object) continue;
                    if (index == 0 && Str(body, "refusal") is { Length: > 0 })
                    {
                        Refusal = true;
                        refused = true;
                    }
                    if (index > 0 && body.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array) AddCalls(index, calls);
                }
            }
            return refused;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    /// <summary>The tool calls of choices after the first (the first choice's are in <c>ChatResponse</c>).</summary>
    internal IEnumerable<FunctionCallContent> ExtraToolCalls() =>
        extraCalls.Values.Where(c => !string.IsNullOrEmpty(c.Name))
            .Select(c => new FunctionCallContent(c.Id ?? "", c.Name!, ArgumentsOf(c.Arguments.ToString())));

    private void AddCalls(int choice, JsonElement calls)
    {
        var position = 0;
        foreach (var call in calls.EnumerateArray())
        {
            var tool = call.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) ? n : position;
            position++;
            var key = (choice, tool);
            extraCalls.TryGetValue(key, out var state);
            state.Arguments ??= new StringBuilder();
            state.Id ??= Str(call, "id");
            if (call.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
            {
                state.Name ??= Str(function, "name");
                state.Arguments.Append(Str(function, "arguments"));
            }
            extraCalls[key] = state;
        }
    }

    private static Dictionary<string, object?>? ArgumentsOf(string text)
    {
        if (text.Length == 0) return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Json(object? raw) => raw is null ? null : Writers.GetOrAdd(raw.GetType(), WriterFor)?.Invoke(raw);

    // ModelReaderWriter.Write<T>(T) of System.ClientModel, for a raw model that is an IPersistableModel<T>; null for any other type.
    private static Func<object, string?>? WriterFor(Type type)
    {
        try
        {
            var persistable = type.GetInterfaces().FirstOrDefault(i =>
                i.IsGenericType && i.GetGenericTypeDefinition().FullName == "System.ClientModel.Primitives.IPersistableModel`1");
            var writer = persistable?.Assembly.GetType("System.ClientModel.Primitives.ModelReaderWriter");
            var write = writer?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Write" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2
                    && m.GetParameters()[1].ParameterType.Name == "ModelReaderWriterOptions");
            if (write is null) return null;
            var closed = write.MakeGenericMethod(type);
            return raw =>
            {
                try
                {
                    return closed.Invoke(null, [raw, null])?.ToString();
                }
                catch (TargetInvocationException)
                {
                    return null;
                }
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or TargetInvocationException)
        {
            return null;
        }
    }
}
