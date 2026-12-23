using System.Text;
using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

internal static partial class Report
{
    public const string Marker = "<!-- errorslip -->";

    [GeneratedRegex("`{3,}")]
    private static partial Regex Fence();

    public static string Markdown(IReadOnlyList<Finding> findings, IReadOnlyList<Rejected> rejected, IReadOnlyDictionary<string, DocPage> pages, bool scan = false)
    {
        var sb = new StringBuilder(Marker + "\n## ErrorSlip\n\n");
        if (findings.Count == 0)
            sb.Append(scan
                ? "No page was shown to be out of date by the code that was checked.\n"
                : "No problems found: this change does not appear to make any documentation page wrong or incomplete.\n");

        foreach (var group in new[] { ("wrong", "Out of date"), ("missing", "Possibly missing") })
        {
            var items = findings.Where(f => f.Type == group.Item1).ToList();
            if (items.Count == 0) continue;
            sb.Append($"### {group.Item2}\n\n");
            foreach (var f in items)
            {
                sb.Append($"**{Link(pages[f.Page])}**: {Safe(f.Reason)}\n\n");
                if (f.IsWrong)
                    sb.Append("The page says:\n").Append(Block(f.DocText)).Append("Suggested:\n").Append(Block(f.Replacement));
                else
                    sb.Append("Suggested addition:\n").Append(Block(f.Replacement));
                sb.Append($"Evidence in `{Safe(f.EvidenceFile)}`:\n").Append(Block(f.EvidenceLine));
            }
        }
        if (rejected.Count > 0)
            sb.Append($"<sub>{rejected.Count} other suggestion(s) were discarded because their evidence or page quote could not be verified.</sub>\n");
        return sb.ToString();
    }

    private static string Link(DocPage p) => p.Url is null ? Safe(p.Title) : $"[{Safe(p.Title)}]({p.Url})";

    /// <summary>A code fence longer than any inside the content, so the content cannot break out of it.</summary>
    private static string Block(string content)
    {
        var longest = Fence().Matches(content).Select(m => m.Length).DefaultIfEmpty(2).Max();
        var fence = new string('`', longest + 1);
        return $"{fence}\n{content.TrimEnd()}\n{fence}\n\n";
    }

    /// <summary>Model text shown as prose: no HTML, links or @mentions.</summary>
    private static string Safe(string text) => text
        .Replace("\r", " ").Replace("\n", " ").Replace("`", "'")
        .Replace("<", "&lt;").Replace("[", "(").Replace("]", ")")
        .Replace("@", "@\u200B").Replace("://", ":\u200B//");
}
