using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

internal sealed record Fact(string Kind, string Value);

/// <summary>Pulls the checkable claims out of a documentation page without using AI.</summary>
internal static partial class DocFacts
{
    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+(?![A-Za-z0-9_])")]
    private static partial Regex EnvVar();

    [GeneratedRegex(@"(?<![\w-])--[a-zA-Z][\w-]*")]
    private static partial Regex Option();

    [GeneratedRegex(@"(?:localhost|127\.0\.0\.1|0\.0\.0\.0):(\d{2,5})|\bport\s+(\d{2,5})\b|(?<![\w.])-p\s+(\d{2,5}):\d{2,5}", RegexOptions.IgnoreCase)]
    private static partial Regex Port();

    [GeneratedRegex(@"(?<![\w/.-])(?:\.{0,2}/)?(?:[\w.-]+/)+[\w.-]*\.[A-Za-z]{1,8}\b(?!\.\w)|(?<![\w/.-])[\w-]+(?:\.[\w-]+)*\.(?:json|ya?ml|toml|csproj|sln|cs|sh|ps1|env|config|xml)\b(?!\.\w)")]
    private static partial Regex FilePath();

    [GeneratedRegex(@"\b(?:GET|POST|PUT|PATCH|DELETE)\s+(/[\w\-{}:./]*)|(?<![\w.:/])/api(?:/[\w\-{}:.]+)+")]
    private static partial Regex Route();

    [GeneratedRegex("`([^`\n]{2,80})`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*(?:\(\))?$")]
    private static partial Regex Identifier();

    public static IReadOnlyList<Fact> Extract(string text)
    {
        var facts = new HashSet<Fact>();
        foreach (Match m in EnvVar().Matches(text)) facts.Add(new("env", m.Value));
        foreach (Match m in Option().Matches(text)) facts.Add(new("option", m.Value));
        foreach (Match m in Port().Matches(text))
            facts.Add(new("port", m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value));
        foreach (Match m in FilePath().Matches(text))
        {
            if (!m.Value.Contains("://", StringComparison.Ordinal)) facts.Add(new("path", m.Value.TrimStart('.', '/')));
        }
        foreach (Match m in Route().Matches(text))
            facts.Add(new("route", (m.Groups[1].Success ? m.Groups[1].Value : m.Value).TrimEnd('.', ':')));

        var fenced = false;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced && line.Length > 2 && !line.StartsWith('#') && !line.StartsWith("//", StringComparison.Ordinal))
                facts.Add(new("command", line.TrimStart('$', '>', ' ')));
        }
        foreach (Match m in InlineCode().Matches(text))
        {
            var name = m.Groups[1].Value.Trim();
            if (!Identifier().IsMatch(name) || EnvVar().IsMatch(name)) continue;
            name = name.TrimEnd('(', ')');
            // Short plain words such as `init` appear everywhere and say nothing.
            if (name.Length > 5 || name.Length > 3 && (name.Contains('.') || name.Contains('_') || name.Skip(1).Any(char.IsUpper)))
                facts.Add(new("name", name));
        }
        return facts.OrderBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal).ToList();
    }

}
