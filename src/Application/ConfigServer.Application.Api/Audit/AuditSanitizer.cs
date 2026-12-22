using System.Globalization;
using System.Text;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>Cleans request-supplied text before it enters an audit entry, so a value cannot forge a log line or disguise itself.</summary>
    public static class AuditSanitizer
    {
        public const int MaxLength = 200;
        public const int MaxClientLength = 120;

        /// <summary>
        /// Removes control characters (C0, DEL, C1, including CR/LF), Unicode line/paragraph separators and format characters
        /// (bidi overrides and isolates such as U+202E/U+2066, zero-width characters such as U+200B, tags), replaces lone
        /// surrogates with U+FFFD, then truncates to <paramref name="maxLength"/> UTF-16 characters without splitting a
        /// surrogate pair. Null stays null; a value that is empty after cleaning becomes null.
        /// </summary>
        public static string Clean(string value, int maxLength = MaxLength)
        {
            if (value == null) return null;
            var builder = new StringBuilder(System.Math.Min(value.Length, maxLength));
            // EnumerateRunes yields U+FFFD for a lone surrogate, so astral characters are judged as a whole.
            foreach (var rune in value.EnumerateRunes())
            {
                if (Rune.IsControl(rune)) continue;
                var category = Rune.GetUnicodeCategory(rune);
                if (category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator
                    || category == UnicodeCategory.Format) continue;
                if (builder.Length + rune.Utf16SequenceLength > maxLength) break;
                builder.Append(rune.ToString());
            }
            return builder.Length == 0 ? null : builder.ToString();
        }
    }
}
