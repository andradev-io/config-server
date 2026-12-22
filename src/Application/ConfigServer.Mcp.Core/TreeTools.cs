using System.Text.Json.Nodes;

namespace ConfigServer.Mcp;

/// <summary>Helpers over merged config trees: leaf flattening, diff and size limits.</summary>
public static class TreeTools
{
    /// <summary>Leaf keys (dotted paths). Objects are walked; arrays, scalars, nulls and empty objects are leaves.</summary>
    public static SortedDictionary<string, JsonNode?> Flatten(JsonNode? tree)
    {
        var result = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (tree is JsonObject root) Walk(root, "", result);
        return result;
    }

    private static void Walk(JsonObject node, string prefix, SortedDictionary<string, JsonNode?> result)
    {
        foreach (var property in node)
        {
            var key = prefix.Length == 0 ? property.Key : prefix + "." + property.Key;
            if (property.Value is JsonObject child && child.Count > 0) Walk(child, key, result);
            else result[key] = property.Value;
        }
    }

    public sealed record Difference(JsonArray Added, JsonArray Removed, JsonArray Changed, JsonArray HiddenSecrets, bool Truncated)
    {
        /// <summary>Keys whose values differ only by JSON type with the same text (a .env "20" against a YAML 20): reported as equal.</summary>
        public JsonArray TypeOnly { get; init; } = [];
    }

    /// <summary>
    /// Key-level diff of two merged trees. Keys in <paramref name="masked"/> carry "***" on both sides, so only their
    /// presence is compared; their values are never compared (reported as hiddenSecrets).
    /// </summary>
    public static Difference Diff(JsonNode? left, JsonNode? right, IReadOnlySet<string> masked, int limit)
    {
        var l = Flatten(left);
        var r = Flatten(right);
        var added = new JsonArray();
        var removed = new JsonArray();
        var changed = new JsonArray();
        var hidden = new JsonArray();
        var typeOnly = new JsonArray();
        var truncated = false;

        bool Full() => added.Count >= limit || removed.Count >= limit || changed.Count >= limit || hidden.Count >= limit;

        foreach (var key in l.Keys.Union(r.Keys).Order(StringComparer.Ordinal))
        {
            if (Full()) { truncated = true; break; }
            var inLeft = l.TryGetValue(key, out var lv);
            var inRight = r.TryGetValue(key, out var rv);
            var isMasked = masked.Contains(key);
            if (inLeft && !inRight) removed.Add(Entry(key, isMasked ? "***" : lv));
            else if (!inLeft && inRight) added.Add(Entry(key, isMasked ? "***" : rv));
            else if (isMasked) hidden.Add(key);
            else if (JsonNode.DeepEquals(lv, rv)) continue;
            else if (SameText(lv, rv)) typeOnly.Add(key);
            else changed.Add(new JsonObject { ["key"] = key, ["left"] = lv?.DeepClone(), ["right"] = rv?.DeepClone() });
        }
        return new Difference(added, removed, changed, hidden, truncated) { TypeOnly = typeOnly };
    }

    /// <summary>
    /// A string against a number or boolean with the same textual form (.env values are always strings): "20" == 20,
    /// "true" == true (booleans ignore case). Two strings, two numbers, nulls, objects and arrays never match here.
    /// </summary>
    public static bool SameText(JsonNode? left, JsonNode? right)
    {
        if (left is not JsonValue l || right is not JsonValue r) return false;
        var lk = l.GetValueKind();
        var rk = r.GetValueKind();
        if ((lk == System.Text.Json.JsonValueKind.String) == (rk == System.Text.Json.JsonValueKind.String)) return false;
        var (text, other, otherKind) = lk == System.Text.Json.JsonValueKind.String ? (l.GetValue<string>(), r, rk) : (r.GetValue<string>(), l, lk);
        return otherKind switch
        {
            System.Text.Json.JsonValueKind.Number => string.Equals(text, other.ToJsonString(), StringComparison.Ordinal),
            System.Text.Json.JsonValueKind.True => string.Equals(text, "true", StringComparison.OrdinalIgnoreCase),
            System.Text.Json.JsonValueKind.False => string.Equals(text, "false", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static JsonObject Entry(string key, JsonNode? value) => new() { ["key"] = key, ["value"] = value?.DeepClone() };

    /// <summary>Cuts text to about <paramref name="maxChars"/> characters; reports whether it was cut.</summary>
    public static string Limit(string text, int maxChars, out bool truncated)
    {
        truncated = text.Length > maxChars;
        return truncated ? text[..maxChars] : text;
    }

    public static JsonArray ToArray(IEnumerable<string> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add(item);
        return array;
    }
}
