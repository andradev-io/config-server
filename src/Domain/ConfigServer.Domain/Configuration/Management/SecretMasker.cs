using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using ConfigServer.Domain.Configuration.Formats;

namespace ConfigServer.Domain.Configuration.Management
{
    /// <summary>
    /// Replaces secret values of a config tree by <see cref="Mask"/>. A leaf is secret when its dotted path (or an ancestor)
    /// is declared <c>secret</c> in the app's variables, when its name looks like a credential, or when its string value
    /// holds a URL with a password (<c>scheme://user:pass@host</c>) under any name (heuristics, advisory: other credentials
    /// under harmless names are not detected). Placeholders (empty, "${...}", "secret://...", null) are not secret values
    /// and stay as they are.
    /// </summary>
    public static class SecretMasker
    {
        public const string Mask = "***";

        /// <summary>Whether the dotted path looks like a credential by name (see <see cref="SecretNames"/>).</summary>
        public static bool LooksSecret(string path) => SecretNames.LooksSecret(path);

        public static bool LooksSecretName(string name) => SecretNames.LooksSecretName(name);

        /// <summary>
        /// Masks the secret leaves of the tree in place (the caller owns the tree) and returns the masked key paths in
        /// document order, each once (values inside arrays are reported with the array's path).
        /// <paramref name="declaredSecretKeys"/> are dotted keys declared secret.
        /// </summary>
        public static IReadOnlyList<string> MaskTree(JsonNode tree, IEnumerable<string> declaredSecretKeys = null)
        {
            var declared = new HashSet<string>(declaredSecretKeys ?? Array.Empty<string>(), StringComparer.Ordinal);
            var masked = new List<string>();
            if (tree is JsonObject root) Walk(root, string.Empty, declared, false, masked);
            return masked.Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Parses raw file text, masks it and renders it in the same format (comments and formatting are lost).
        /// Throws <see cref="ConfigFormatException"/> when the text does not parse: it is never returned unmasked.
        /// </summary>
        public static string MaskText(ConfigFormat format, string text, IEnumerable<string> declaredSecretKeys, out IReadOnlyList<string> maskedKeys)
        {
            var tree = format.Parse(text);
            maskedKeys = MaskTree(tree, declaredSecretKeys);
            return format.Render(tree);
        }

        /// <summary>
        /// Whether a value (a string, or any string below an array/object) holds a URL with a password in its userinfo
        /// (see <see cref="SecretNames.ContainsUrlCredentials"/>). Placeholder strings are ignored.
        /// </summary>
        public static bool ContainsUrlCredentials(JsonNode value)
        {
            switch (value)
            {
                case JsonObject obj: return obj.Any(p => ContainsUrlCredentials(p.Value));
                case JsonArray array: return array.Any(ContainsUrlCredentials);
                default: return IsUrlCredentialString(value);
            }
        }

        private static bool IsUrlCredentialString(JsonNode value)
            => value is JsonValue scalar && scalar.TryGetValue<string>(out var text)
               && !ConfigTree.IsPlaceholder(value) && SecretNames.ContainsUrlCredentials(text);

        private static void Walk(JsonObject node, string prefix, HashSet<string> declared, bool inherited, List<string> masked)
        {
            foreach (var property in node.ToList())
            {
                var path = prefix.Length == 0 ? property.Key : prefix + "." + property.Key;
                var secret = inherited || declared.Contains(path) || LooksSecret(path);
                Visit(property.Value, path, secret, declared, masked, () => node[property.Key] = Mask);
            }
        }

        /// <summary>
        /// Masks one value through <paramref name="replace"/>. Objects are walked (a secret object masks every leaf below
        /// it); a non-empty secret array is masked as a whole; elements of other arrays (objects, arrays, scalars, at any
        /// depth) are visited with the array's path. A non-placeholder scalar is masked when secret or when it holds a URL
        /// with a password.
        /// </summary>
        private static void Visit(JsonNode value, string path, bool secret, HashSet<string> declared, List<string> masked, Action replace)
        {
            switch (value)
            {
                case JsonObject child when child.Count > 0:
                    Walk(child, path, declared, secret, masked);
                    return;
                case JsonArray array:
                    if (secret && array.Count > 0) { replace(); masked.Add(path); return; }
                    for (var i = 0; i < array.Count; i++)
                    {
                        var index = i;
                        Visit(array[i], path, false, declared, masked, () => array[index] = Mask);
                    }
                    return;
                default:
                    if (ConfigTree.IsPlaceholder(value)) return;
                    if (!secret && !IsUrlCredentialString(value)) return;
                    replace();
                    masked.Add(path);
                    return;
            }
        }
    }
}
