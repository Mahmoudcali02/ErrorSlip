using System.Text.RegularExpressions;
using ErrorSlip.Ai;

namespace ErrorSlip.Core;

internal sealed record Lead(DocPage Page, IReadOnlyList<Fact> NotFound);

/// <summary>Finds documentation that is already out of date, by checking what it mentions against the code as it is now.</summary>
internal sealed partial class Scanner
{
    private const int MaxFile = 500_000;
    private const int MaxSentPerFile = 20_000;
    private const int MaxFilesPerPage = 6;

    [GeneratedRegex("[A-Za-z0-9_]+")]
    private static partial Regex Token();

    // Options and settings on these lines belong to the other tool, not to this codebase.
    [GeneratedRegex(@"\b(docker|git|dotnet|npm|npx|yarn|pip|python|az|aws|kubectl|helm|terraform|curl|apt|apt-get|brew|choco|winget|psql|ssh)\b")]
    private static partial Regex OtherTool();

    [GeneratedRegex(@"\.(png|jpe?g|gif|ico|svg|pdf|zip|dll|exe|woff2?|ttf|mp4|lock)$", RegexOptions.IgnoreCase)]
    private static partial Regex Binary();

    private readonly List<string> _paths = new();
    private readonly Dictionary<string, (string Text, HashSet<string> Words)> _files = new();
    private readonly HashSet<string> _tokens = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, int> _wordFiles = new(StringComparer.Ordinal);

    public int FileCount => _files.Count;

    public Scanner(IReadOnlyList<string> repos, IReadOnlyList<string> exclude)
    {
        foreach (var repo in repos)
        {
            var name = Path.GetFileName(repo.TrimEnd('/', '\\'));
            foreach (var path in Git.Run(repo, "ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                _paths.Add(path);
                foreach (Match m in Token().Matches(path)) _tokens.Add(m.Value);
                var full = new FileInfo(Path.Combine(repo, path));
                if (!full.Exists || full.LinkTarget is not null || full.Length > MaxFile || Binary().IsMatch(path)
                    || path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || Privacy.IsExcluded(path, exclude)) continue;
                var text = File.ReadAllText(full.FullName).Replace("\r\n", "\n");
                if (text.Contains('\0')) continue;
                _files[repos.Count == 1 ? path : name + "/" + path] = (text, DocIndex.Words(text));
                foreach (Match m in Token().Matches(text)) _tokens.Add(m.Value);
            }
        }
        foreach (var w in _files.Values.SelectMany(f => f.Words)) _wordFiles[w] = _wordFiles.GetValueOrDefault(w) + 1;
    }

    /// <summary>Pages that mention things the code no longer has. These are leads, not verdicts.</summary>
    public List<Lead> FindLeads(IEnumerable<DocPage> pages) =>
        pages.Select(p => new Lead(p, DocFacts.Extract(p.Text).Where(f => !Known(f, p.Text)).ToList()))
            .Where(l => l.NotFound.Count > 0)
            .OrderByDescending(l => l.NotFound.Count).ThenBy(l => l.Page.Id, StringComparer.Ordinal).ToList();

    private bool Known(Fact fact, string page)
    {
        switch (fact.Kind)
        {
            case "command":
                return true;
            case "path":
                return _paths.Any(p => DocIndex.EndsWithPath(p, fact.Value));
            case "option":
                var lines = page.Split('\n').Where(l => l.Contains(fact.Value, StringComparison.Ordinal));
                var name = fact.Value[2..];
                return lines.Any(l => OtherTool().IsMatch(l) && !l.Contains(" -- ", StringComparison.Ordinal))
                       || _tokens.Contains(name.Replace("-", "")) || name.Split('-').All(_tokens.Contains);
            case "route":
                return fact.Value.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Where(s => !s.Contains('{') && !s.StartsWith(':'))
                    .All(s => _tokens.Contains(s) || _tokens.Contains(s + "Controller") || s.Split('-', '.').All(_tokens.Contains));
            case "name":
                return fact.Value.Split('.').All(_tokens.Contains);
            default:
                return _tokens.Contains(fact.Value);
        }
    }

    /// <summary>Asks the AI to confirm a lead against the most relevant code. Only fixes proved by a line of code survive.</summary>
    public async Task<(List<Finding> Accepted, List<Rejected> Rejected)> ConfirmAsync(Lead lead, AiSession ai, CancellationToken ct)
    {
        var words = DocIndex.Words(lead.Page.Text);
        var files = _files
            .Select(f => (f.Key, f.Value.Text, Score: words.Where(f.Value.Words.Contains)
                .Sum(w => Math.Log(1 + (double)_files.Count / _wordFiles[w]))))
            .Where(f => f.Score > 0)
            .OrderByDescending(f => f.Score / Math.Sqrt(1 + f.Text.Length / 2000.0)).Take(MaxFilesPerPage)
            .Select(f =>
            {
                var text = f.Text.Length <= MaxSentPerFile ? f.Text : f.Text[..f.Text.LastIndexOf('\n', MaxSentPerFile)];
                var file = new FileChange { Path = f.Key, Patch = text };
                file.Added.AddRange(text.Split('\n'));
                return file;
            }).ToList();
        if (files.Count == 0) return ([], []);

        var (accepted, rejected) = await ai.AskAsync(Prompt.Scan(lead.NotFound), [lead.Page], files, ct);
        return (accepted.Where(f => f.IsWrong).ToList(), rejected);
    }
}
