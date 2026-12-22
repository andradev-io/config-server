using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConfigServer.Application.Api.Configuration
{
    /// <summary>Formats the masked key paths of a response for the X-Masked-Keys header: URL-escaped, comma separated, capped.</summary>
    public static class MaskedKeysHeader
    {
        public const string Name = "X-Masked-Keys";
        public const string CountName = "X-Masked-Keys-Count";
        private const int MaxChars = 4000;

        public static string Format(IReadOnlyList<string> keys)
        {
            var builder = new StringBuilder();
            foreach (var key in keys.Select(Uri.EscapeDataString))
            {
                if (builder.Length + key.Length + 1 > MaxChars) break;
                if (builder.Length > 0) builder.Append(',');
                builder.Append(key);
            }
            return builder.ToString();
        }
    }
}
