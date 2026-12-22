using System.Globalization;
using System.Text;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>Cleans request-supplied text before it enters an audit entry, so a value cannot forge a log line.</summary>
    public static class AuditSanitizer
    {
        public const int MaxLength = 200;
        public const int MaxClientLength = 120;

        /// <summary>
        /// Removes control characters (C0, DEL, C1, including CR/LF) and Unicode line/paragraph separators, then truncates to
        /// <paramref name="maxLength"/> characters. Null stays null; a value that is empty after cleaning becomes null.
        /// </summary>
        public static string Clean(string value, int maxLength = MaxLength)
        {
            if (value == null) return null;
            var builder = new StringBuilder(System.Math.Min(value.Length, maxLength));
            foreach (var c in value)
            {
                if (builder.Length >= maxLength) break;
                if (char.IsControl(c)) continue;
                var category = char.GetUnicodeCategory(c);
                if (category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator) continue;
                builder.Append(c);
            }
            // Do not leave half a surrogate pair at the cut.
            if (builder.Length > 0 && char.IsHighSurrogate(builder[builder.Length - 1])) builder.Length--;
            return builder.Length == 0 ? null : builder.ToString();
        }
    }
}
