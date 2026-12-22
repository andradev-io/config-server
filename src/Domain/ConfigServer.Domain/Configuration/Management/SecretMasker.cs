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

        // Long words: substring of the lower-cased segment without separators (DB_PASSWORD, clientSecret, connectionString).
        private static readonly string[] Words =
        {
            "password", "passwd", "passphrase", "secret", "token", "apikey", "connectionstring", "credential", "privatekey",
            "accesskey", "secretkey", "signingkey", "encryptionkey", "sastoken", "bearer"
        };

        // Short words: only as a whole token (split on _ - . and camelCase) so "sasl" or "thesaurus" are left alone.
        private static readonly HashSet<string> ShortTokens = new HashSet<string>(StringComparer.Ordinal) { "pwd", "pass", "dsn", "sas", "pat", "private" };

        // "key" is a secret when alone or qualified (api_key, accessKey, private_key), not for primaryKey or sortKey.
        private static readonly HashSet<string> KeyQualifiers = new HashSet<string>(StringComparer.Ordinal)
        {
            "api", "access", "private", "secret", "signing", "encryption", "auth", "master", "shared", "license", "client", "account", "storage", "subscription"
        };

        // Ancestor segments that mark everything below them as secret.
        private static readonly string[] StrongAncestors = { "secret", "password", "credential", "connectionstring" };

        /// <summary>Whether the dotted path looks like a credential by name (last segment fully, ancestors by strong words).</summary>
        public static bool LooksSecret(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var segments = path.Split('.');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var lower = segments[i].ToLowerInvariant();
                if (StrongAncestors.Any(w => lower.Contains(w, StringComparison.Ordinal))) return true;
            }
            return LooksSecretName(segments[^1]);
        }

        public static bool LooksSecretName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var tokens = Tokenize(name);
            var joined = string.Concat(tokens);
            if (Words.Any(w => joined.Contains(w, StringComparison.Ordinal))) return true;
            for (var i = 0; i < tokens.Count; i++)
            {
                if (ShortTokens.Contains(tokens[i])) return true;
                if (tokens[i] == "key" && (tokens.Count == 1 || (i > 0 && KeyQualifiers.Contains(tokens[i - 1])))) return true;
            }
            return false;
        }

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

        private static List<string> Tokenize(string name)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            void Flush()
            {
                if (current.Length > 0) tokens.Add(current.ToString().ToLowerInvariant());
                current.Clear();
            }

            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (!char.IsLetterOrDigit(c)) { Flush(); continue; }
                // camelCase boundary: lower/digit followed by upper, or the last upper of an acronym followed by upper+lower.
                if (char.IsUpper(c) && current.Length > 0
                    && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    Flush();
                current.Append(c);
            }
            Flush();
            return tokens;
        }
    }
}
