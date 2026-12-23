using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

internal sealed record Decision(FileChange Change, bool Send, string Reason);

/// <summary>Decides, without AI, which changed files could affect the README. Every decision carries its reason.</summary>
internal static partial class ChangeFilter
{
    [GeneratedRegex(@"(^|/)(tests?|__tests__|[^/]+\.Tests)(/|$)|(^|/)test_[^/]+$|(_test|\.test|\.spec)\.\w+$|Tests?\.cs$")]
    private static partial Regex TestPath();

    [GeneratedRegex(@"(^|/)(\.github|\.circleci|\.azure-pipelines)/|(^|/)(azure-pipelines|buildspec|\.gitlab-ci|\.travis)[^/]*\.ya?ml$|(^|/)Jenkinsfile$")]
    private static partial Regex CiPath();

    [GeneratedRegex(@"\.(md|mdx|rst|adoc)$|(^|/)docs?/|(^|/)(LICENSE|CHANGELOG)[^/]*$", RegexOptions.IgnoreCase)]
    private static partial Regex DocPath();

    [GeneratedRegex(@"(^|/)(Dockerfile|docker-compose[^/]*\.ya?ml|compose\.ya?ml|appsettings[^/]*\.json|launchSettings\.json|\.env\.(example|sample|template)|global\.json|Makefile|package\.json)$|\.(csproj|props|targets|config|toml|ini)$", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigPath();

    [GeneratedRegex(@"(^|/)(package-lock\.json|yarn\.lock|packages\.lock\.json|[^/]+\.g\.cs|[^/]+\.Designer\.cs)$")]
    private static partial Regex GeneratedPath();

    public static List<Decision> Apply(
        IEnumerable<FileChange> changes, IReadOnlyList<Fact> facts, string readmePath,
        Func<string, string?> before, Func<string, string?> after)
    {
        return changes.Select(c => Decide(c, facts, readmePath, before, after)).ToList();
    }

    private static Decision Decide(FileChange c, IReadOnlyList<Fact> facts, string readmePath,
        Func<string, string?> before, Func<string, string?> after)
    {
        Decision Skip(string why) => new(c, false, why);
        Decision Keep(string why) => new(c, true, why);

        if (c.Path.Equals(readmePath, StringComparison.OrdinalIgnoreCase)) return Skip("the README itself");
        if (GeneratedPath().IsMatch(c.Path)) return Skip("generated file");
        if (TestPath().IsMatch(c.Path)) return Skip("test file");
        if (CiPath().IsMatch(c.Path)) return Skip("CI configuration");
        if (DocPath().IsMatch(c.Path)) return Skip("documentation");

        var fact = ReadmeFacts.Touched(facts, c);
        var isCSharp = c.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        CSharpVerdict? verdict = null;
        if (isCSharp && !c.Binary)
        {
            var oldText = c.Kind == ChangeKind.Added ? "" : before(c.OldPath ?? c.Path) ?? "";
            var newText = c.Kind == ChangeKind.Deleted ? "" : after(c.Path) ?? "";
            verdict = CSharpInspector.Compare(oldText, newText);
            // A comment can mention a fact, but changing it cannot make the README wrong.
            if (verdict == CSharpVerdict.TriviaOnly && c.Kind != ChangeKind.Renamed) return Skip("only comments or formatting changed");
            if (verdict == CSharpVerdict.ImportsOnly) return Skip("only using directives changed");
        }

        if (fact is not null) return Keep($"touches README {fact.Kind} '{fact.Value}'");
        if (ConfigPath().IsMatch(c.Path)) return Keep("configuration file");
        if (c.Binary) return Skip("binary file");

        return verdict switch
        {
            CSharpVerdict.PublicApi => Keep("public API changed"),
            CSharpVerdict.Literals => Keep("a string or number literal changed"),
            null => Skip("does not touch anything the README mentions"),
            _ => Skip("private or internal code only"),
        };
    }
}
