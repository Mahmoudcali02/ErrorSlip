using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

internal sealed record Fact(string Kind, string Value);

/// <summary>Pulls the checkable claims out of a README without using AI.</summary>
internal static partial class ReadmeFacts
{
    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+(?![A-Za-z0-9_])")]
    private static partial Regex EnvVar();

    [GeneratedRegex(@"(?<![\w-])--[a-zA-Z][\w-]*")]
    private static partial Regex Option();

    [GeneratedRegex(@"(?:localhost|127\.0\.0\.1|0\.0\.0\.0):(\d{2,5})|\bport\s+(\d{2,5})\b|(?<![\w.])-p\s+(\d{2,5}):\d{2,5}", RegexOptions.IgnoreCase)]
    private static partial Regex Port();

    [GeneratedRegex(@"(?<![\w/.])(?:\.{0,2}/)?(?:[\w.-]+/)+[\w-]*\.[A-Za-z]{1,8}\b|(?<![\w/.])[\w-]+(?:\.[\w-]+)*\.(?:json|ya?ml|toml|csproj|sln|cs|sh|ps1|env|config|xml)\b")]
    private static partial Regex FilePath();

    [GeneratedRegex(@"\b(?:GET|POST|PUT|PATCH|DELETE)\s+(/[\w\-{}:./]*)|(?<![\w.:/])/api(?:/[\w\-{}:.]+)+")]
    private static partial Regex Route();

    [GeneratedRegex("`([^`\n]{2,80})`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*(?:\(\))?$")]
    private static partial Regex Identifier();

    public static IReadOnlyList<Fact> Extract(string readme)
    {
        var facts = new HashSet<Fact>();
        foreach (Match m in EnvVar().Matches(readme)) facts.Add(new("env", m.Value));
        foreach (Match m in Option().Matches(readme)) facts.Add(new("option", m.Value));
        foreach (Match m in Port().Matches(readme))
            facts.Add(new("port", m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value));
        foreach (Match m in FilePath().Matches(readme))
        {
            if (!m.Value.Contains("://", StringComparison.Ordinal)) facts.Add(new("path", m.Value.TrimStart('.', '/')));
        }
        foreach (Match m in Route().Matches(readme))
            facts.Add(new("route", (m.Groups[1].Success ? m.Groups[1].Value : m.Value).TrimEnd('.', ':')));

        var fenced = false;
        foreach (var raw in readme.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced && line.Length > 2 && !line.StartsWith('#') && !line.StartsWith("//", StringComparison.Ordinal))
                facts.Add(new("command", line.TrimStart('$', '>', ' ')));
        }
        foreach (Match m in InlineCode().Matches(readme))
        {
            var text = m.Groups[1].Value.Trim();
            if (Identifier().IsMatch(text) && text.Length > 3) facts.Add(new("name", text.TrimEnd('(', ')')));
        }
        return facts.OrderBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal).ToList();
    }

    /// <summary>The first README fact that a change to this file touches, or null.</summary>
    public static Fact? Touched(IReadOnlyList<Fact> facts, FileChange change)
    {
        foreach (var fact in facts)
        {
            // Whole commands rarely appear in code; their options, paths and ports are matched on their own.
            if (fact.Kind == "command") continue;
            if (fact.Kind == "path")
            {
                var gone = change.Kind == ChangeKind.Renamed ? change.OldPath : change.Kind == ChangeKind.Deleted ? change.Path : null;
                if (gone is not null && Matches(gone, fact.Value)) return fact;
            }
            var needle = fact.Kind == "option" ? fact.Value[2..] : fact.Value;
            if (needle.Length < 2) continue;
            var pattern = @"(?<![A-Za-z0-9_])" + Regex.Escape(needle) + @"(?![A-Za-z0-9_])";
            if (change.ChangedLines.Any(l => Regex.IsMatch(l, pattern))) return fact;
        }
        return null;

        static bool Matches(string file, string mentioned) =>
            file.Equals(mentioned, StringComparison.OrdinalIgnoreCase)
            || file.EndsWith("/" + mentioned, StringComparison.OrdinalIgnoreCase);
    }
}
