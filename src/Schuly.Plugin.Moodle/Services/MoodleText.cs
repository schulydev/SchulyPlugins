using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Schuly.Plugin.Moodle.Services
{
    /// <summary>Reading Moodle's JSON: HTML fields as capped plain text, and tolerant scalar reads.</summary>
    public static partial class MoodleText
    {
        public static string? Plain(string? html, int max = 4000)
        {
            if (string.IsNullOrWhiteSpace(html)) return null;
            var text = BreakRegex().Replace(html, "\n");
            text = TagRegex().Replace(text, "");
            text = WebUtility.HtmlDecode(text);
            text = SpaceRegex().Replace(text, " ");
            text = BlankLinesRegex().Replace(text, "\n\n").Trim();
            if (text.Length == 0) return null;
            return text.Length <= max ? text : text[..max] + "…";
        }

        public static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null } : null;

        public static long? Long(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

        public static bool? Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number => v.GetInt32() != 0, _ => null } : null;

        /// <summary>A Unix time Moodle sends, or null for 0 and missing values.</summary>
        public static DateTimeOffset? Time(JsonElement e, string name) => Long(e, name) is long s && s > 0 ? DateTimeOffset.FromUnixTimeSeconds(s) : null;

        public static IEnumerable<JsonElement> Items(JsonElement e, string? name = null)
        {
            var array = name is null ? e : e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
            return array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];
        }

        [GeneratedRegex(@"<\s*(br|/p|/div|/li|/h[1-6]|/tr)\b[^>]*>", RegexOptions.IgnoreCase)]
        private static partial Regex BreakRegex();

        [GeneratedRegex("<[^>]*>")]
        private static partial Regex TagRegex();

        [GeneratedRegex(@"[ \t\r\f\v ]+")]
        private static partial Regex SpaceRegex();

        [GeneratedRegex(@"\s*\n\s*\n\s*")]
        private static partial Regex BlankLinesRegex();
    }
}
