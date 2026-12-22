using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConfigServer.Domain.Configuration.Management
{
    /// <summary>
    /// Name heuristic for credentials (advisory). Dependency-free on purpose: the MCP library compiles this very file
    /// (linked source) so both sides decide the same way.
    /// </summary>
    public static class SecretNames
    {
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
        /// Whether the text holds a URL with a password in its userinfo (<c>scheme://user:pass@host</c>, any scheme, also
        /// <c>redis://:pass@host</c>), anywhere in the text. The userinfo only counts before the first '/', '?', '#' or
        /// whitespace after "://"; an empty password or a "${...}" reference as the password is not a credential.
        /// </summary>
        public static bool ContainsUrlCredentials(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var start = 0;
            while (true)
            {
                var marker = text.IndexOf("://", start, StringComparison.Ordinal);
                if (marker < 0) return false;
                start = marker + 3;
                if (HasScheme(text, marker) && AuthorityHasPassword(text, start)) return true;
            }
        }

        // RFC 3986 scheme = ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ), ending right before "://".
        private static bool HasScheme(string text, int marker)
        {
            var i = marker - 1;
            var first = -1;
            for (; i >= 0; i--)
            {
                var c = text[i];
                if (!(char.IsAsciiLetterOrDigit(c) || c == '+' || c == '-' || c == '.')) break;
                if (char.IsAsciiLetter(c)) first = i;
            }
            return first >= 0;
        }

        private static bool AuthorityHasPassword(string text, int start)
        {
            var end = start;
            while (end < text.Length && text[end] != '/' && text[end] != '?' && text[end] != '#' && !char.IsWhiteSpace(text[end])) end++;
            if (end == start) return false;
            var at = text.LastIndexOf('@', end - 1, end - start);
            if (at < 0) return false;
            var colon = text.IndexOf(':', start, at - start);
            if (colon < 0) return false;
            var password = text.Substring(colon + 1, at - colon - 1);
            if (password.Length == 0) return false;
            return !(password.StartsWith("${", StringComparison.Ordinal) && password.EndsWith("}", StringComparison.Ordinal) && password.IndexOf('}') == password.Length - 1);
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
