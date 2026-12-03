using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>
/// The app's message context (<see cref="AIContextValues.Context"/> or an interaction's own) as events send it. The map
/// the app passed is level 1: a reference back to a container on its own path (a cycle) and a container deeper than 64
/// levels are left out, key or element dropped. A container nothing was left out of passes as the app's own object.
/// Other objects are converted to JSON here, so a getter or converter that throws drops that key only.
/// </summary>
internal static class MessageContext
{
    internal const string SessionIdKey = "sessionId";
    private const int MaxDepth = 64;
    private static readonly object Omit = new();

    /// <summary>
    /// The app's context with the cookie session as <c>sessionId</c> unless the app's map has that key. The key is looked
    /// up among the app's own keys before any value is left out, so a <c>sessionId</c> the copy drops still hides the
    /// cookie session. Returns <paramref name="app"/> itself when nothing changed. Never throws.
    /// </summary>
    internal static IReadOnlyDictionary<string, object?>? Build(IReadOnlyDictionary<string, object?>? app, long? sessionId)
    {
        try
        {
            if (app is null) return SessionOnly(sessionId);
            KeyValuePair<string, object?>[] entries = [.. app];
            var addSession = sessionId is not null && !Array.Exists(entries, e => e.Key == SessionIdKey);
            var walk = new Walk(app);
            var output = new Dictionary<string, object?>(entries.Length + 1, StringComparer.Ordinal);
            var changed = addSession;
            foreach (var (key, value) in entries)
            {
                var kept = walk.Copy(value);
                if (!ReferenceEquals(kept, value)) changed = true;
                if (!ReferenceEquals(kept, Omit)) output[key] = kept;
            }
            if (!changed) return app;
            if (addSession) output[SessionIdKey] = sessionId;
            return output;
        }
        catch (Exception ex)
        {
            // The app's map itself could not be read: nothing of it is sent.
            ErrorReporter.Report(ErrorKind.Internal, "context", ex);
            return SessionOnly(sessionId);
        }
    }

    private static Dictionary<string, object?>? SessionOnly(long? sessionId) =>
        sessionId is { } id ? new Dictionary<string, object?>(StringComparer.Ordinal) { [SessionIdKey] = id } : null;

    private sealed class Walk(object root)
    {
        // Containers from the app's map down to the one holding the value being copied: its count is that value's level.
        private readonly List<object> path = [root];

        // Containers copied unchanged, by level: another place at the same level reuses them without a second walk.
        private readonly Dictionary<object, int> unchanged = new(ReferenceEqualityComparer.Instance);

        internal object? Copy(object? value)
        {
            switch (value)
            {
                case null or string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong
                    or decimal or Enum or DateTime or DateTimeOffset or Guid or byte[] or JsonNode or JsonElement:
                    return value;
                case double d:
                    return double.IsFinite(d) ? value : null;
                case float f:
                    return float.IsFinite(f) ? value : null;
            }
            var level = path.Count + 1;
            if (unchanged.TryGetValue(value, out var seenAt) && seenAt == level) return value;
            if (level > MaxDepth || OnPath(value)) return Omit;
            path.Add(value);
            try
            {
                var copy = value switch
                {
                    IDictionary map => CopyMap(map),
                    IReadOnlyDictionary<string, object?> map => CopyMap(map),
                    ICollection list => CopyList(list),
                    _ => JsonSerializer.SerializeToNode(value, value.GetType(), JsonSerializerOptions.Default),
                };
                if (ReferenceEquals(copy, value)) unchanged[value] = level;
                return copy;
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.Internal, "context", ex);
                return Omit;
            }
            finally
            {
                path.RemoveAt(path.Count - 1);
            }
        }

        private bool OnPath(object value)
        {
            foreach (var container in path)
            {
                if (ReferenceEquals(container, value)) return true;
            }
            return false;
        }

        private object CopyMap(IDictionary map)
        {
            var output = new Dictionary<string, object?>(map.Count, StringComparer.Ordinal);
            var changed = false;
            foreach (DictionaryEntry entry in map)
            {
                var kept = Copy(entry.Value);
                if (!ReferenceEquals(kept, entry.Value) || entry.Key is not string) changed = true;
                if (!ReferenceEquals(kept, Omit)) output[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = kept;
            }
            return changed ? output : map;
        }

        private object CopyMap(IReadOnlyDictionary<string, object?> map)
        {
            var output = new Dictionary<string, object?>(StringComparer.Ordinal);
            var changed = false;
            foreach (var (key, value) in map)
            {
                var kept = Copy(value);
                if (!ReferenceEquals(kept, value)) changed = true;
                if (!ReferenceEquals(kept, Omit)) output[key] = kept;
            }
            return changed ? output : map;
        }

        private object CopyList(ICollection list)
        {
            var output = new List<object?>(list.Count);
            var changed = false;
            foreach (var item in list)
            {
                var kept = Copy(item);
                if (!ReferenceEquals(kept, item)) changed = true;
                if (!ReferenceEquals(kept, Omit)) output.Add(kept);
            }
            return changed ? output : list;
        }
    }
}
