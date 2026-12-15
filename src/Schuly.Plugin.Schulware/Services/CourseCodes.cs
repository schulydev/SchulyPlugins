namespace Schuly.Plugin.Schulware.Services
{
    /// <summary>Reads the classes out of a Schulnetz course code: subject, classes, teacher, e.g. <c>E-IN23a,IB23b,IN23c-ArAr</c> or <c>ABU-IN23z (ABU)</c>.</summary>
    public static class CourseCodes
    {
        public static IReadOnlyList<string>? ClassNames(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            var bare = code.Split('(')[0].Trim();
            var parts = bare.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2) return null;
            var middle = parts.Length == 2 ? parts[1..] : parts[1..^1];
            // ponytail: a class name always carries its year digits; anything else is a teacher or subject part.
            var names = middle.SelectMany(p => p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Where(p => p.Any(char.IsDigit)).Distinct().ToList();
            return names.Count > 0 ? names : null;
        }
    }
}
