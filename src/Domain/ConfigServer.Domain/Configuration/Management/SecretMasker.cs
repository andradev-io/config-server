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
    /// is declared <c>secret</c> in the app's variables, or when its name looks like a credential (heuristic, advisory:
    /// credentials under harmless names, e.g. a URL with user:pass@, are not detected). Placeholders (empty, "${...}",
    /// "secret://...", null) are not secret values and stay as they are.
    /// </summary>
    public static class SecretMasker
    {
        public const string Mask = "***";

        /// <summary>Whether the dotted path looks like a credential by name (see <see cref="SecretNames"/>).</summary>
        public static bool LooksSecret(string path) => SecretNames.LooksSecret(path);

        public static bool LooksSecretName(string name) => SecretNames.LooksSecretName(name);

        /// <summary>
        /// Masks the secret leaves of the tree in place (the caller owns the tree) and returns the masked key paths in
        /// document order. <paramref name="declaredSecretKeys"/> are dotted keys declared secret.
        /// </summary>
        public static IReadOnlyList<string> MaskTree(JsonNode tree, IEnumerable<string> declaredSecretKeys = null)
        {
            var declared = new HashSet<string>(declaredSecretKeys ?? Array.Empty<string>(), StringComparer.Ordinal);
            var masked = new List<string>();
            if (tree is JsonObject root) Walk(root, string.Empty, declared, false, masked);
            return masked;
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

        private static void Walk(JsonObject node, string prefix, HashSet<string> declared, bool inherited, List<string> masked)
        {
            foreach (var property in node.ToList())
            {
                var path = prefix.Length == 0 ? property.Key : prefix + "." + property.Key;
                var secret = inherited || declared.Contains(path) || LooksSecret(path);
                Visit(node, property.Key, property.Value, path, secret, declared, masked);
            }
        }

        private static void Visit(JsonObject owner, string name, JsonNode value, string path, bool secret, HashSet<string> declared, List<string> masked)
        {
            switch (value)
            {
                case JsonObject child when child.Count > 0:
                    Walk(child, path, declared, secret, masked);
                    return;
                case JsonArray array:
                    // Objects inside arrays are walked with the array's path; a secret array is masked as a whole.
                    if (secret && array.Count > 0) { owner[name] = Mask; masked.Add(path); return; }
                    foreach (var element in array.OfType<JsonObject>()) Walk(element, path, declared, false, masked);
                    return;
                default:
                    if (!secret || ConfigTree.IsPlaceholder(value)) return;
                    owner[name] = Mask;
                    masked.Add(path);
                    return;
            }
        }
    }
}
