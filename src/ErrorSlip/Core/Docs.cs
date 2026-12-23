using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

/// <summary>One documentation page. WikiPath is set when the page lives in a wiki that can be edited after approval.</summary>
internal sealed record DocPage(string Id, string Title, string? Url, string Text, string? WikiPath = null);

/// <summary>Knows what every page claims, and finds the few pages a change could affect. Uses no AI.</summary>
internal sealed partial class DocIndex
{
    public const int MaxPageCharacters = 40_000;
    private const int MaxPages = 8;
    private const int MaxPagesWithoutFact = 3;
    private const int MaxCharacters = 160_000;

    private static readonly HashSet<string> CodeWords = new(StringComparer.Ordinal)
    {
        "public", "private", "protected", "internal", "static", "string", "class", "void", "return", "using", "namespace", "async",
        "await", "null", "true", "false", "this", "else", "throw", "exception", "readonly", "sealed", "override", "value", "const",
        "with", "from", "that", "have", "will", "your", "into", "when", "what", "which", "must", "should", "http", "https",
    };

    [GeneratedRegex("[A-Za-z_][A-Za-z0-9_]{3,}")]
    private static partial Regex Word();

    private readonly List<(DocPage Page, HashSet<Fact> Facts, HashSet<string> Words)> _pages;
    private readonly Dictionary<Fact, int> _factPages = new();
    private readonly Dictionary<string, int> _wordPages = new(StringComparer.Ordinal);

    public DocIndex(IEnumerable<DocPage> pages)
    {
        _pages = pages.Select(p => (p, DocFacts.Extract(p.Text).ToHashSet(), Words(p.Title + "\n" + p.Text))).ToList();
        foreach (var (_, facts, words) in _pages)
        {
            foreach (var f in facts) _factPages[f] = _factPages.GetValueOrDefault(f) + 1;
            foreach (var w in words) _wordPages[w] = _wordPages.GetValueOrDefault(w) + 1;
        }
        // Something on most pages does not point to any of them.
        var common = Math.Max(5, _pages.Count / 4);
        foreach (var f in _factPages.Where(f => f.Value > common).Select(f => f.Key).ToList()) _factPages.Remove(f);
    }

    public IEnumerable<DocPage> Pages => _pages.Select(p => p.Page);

    public static HashSet<string> Words(string text) =>
        Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).Where(w => !CodeWords.Contains(w)).ToHashSet(StringComparer.Ordinal);

    public List<Fact> Touched(FileChange change)
    {
        var lines = string.Join('\n', change.ChangedLines);
        return _factPages.Keys.Where(f => Touches(f, change, lines))
            .OrderBy(f => _factPages[f]).ThenBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal).ToList();
    }

    private static bool Touches(Fact fact, FileChange change, string lines)
    {
        switch (fact.Kind)
        {
            case "command":
                return false; // its options, paths and ports are matched on their own
            case "path":
                var gone = change.Kind == ChangeKind.Renamed ? change.OldPath : change.Kind == ChangeKind.Deleted ? change.Path : null;
                return gone is not null && EndsWithPath(gone, fact.Value) || HasWord(lines, fact.Value);
            case "option":
                // Code often declares an option without its dashes.
                return HasWord(lines, fact.Value) || fact.Value.Length >= 6 && HasWord(lines, fact.Value[2..]);
            case "port":
                return HasWord(lines, fact.Value.Length < 4 ? ":" + fact.Value : fact.Value);
            case "name" when fact.Value.Contains('.'):
                // Docs say BookingService.Create; the code says Create inside BookingService.
                var parts = fact.Value.Split('.');
                return HasWord(lines, fact.Value)
                       || HasWord(lines, parts[^1]) && HasWord(change.Path + "\n" + change.Patch, parts[^2]);
            default:
                return HasWord(lines, fact.Value);
        }
    }

    public static bool EndsWithPath(string file, string mentioned) =>
        file.Equals(mentioned, StringComparison.OrdinalIgnoreCase) || file.EndsWith("/" + mentioned, StringComparison.OrdinalIgnoreCase);

    private static bool HasWord(string text, string word)
    {
        static bool Part(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + 1, StringComparison.Ordinal))
        {
            var end = i + word.Length;
            if ((i == 0 || !Part(text[i - 1]) || !Part(word[0])) && (end == text.Length || !Part(text[end]))) return true;
        }
        return false;
    }

    /// <summary>The pages worth sending: those that mention something changed, then the closest by wording.</summary>
    public List<DocPage> Select(IReadOnlyList<Decision> sent)
    {
        var facts = sent.SelectMany(d => d.Facts).ToHashSet();
        var words = Words(string.Join('\n', sent.SelectMany(d => d.Change.ChangedLines.Append(d.Change.Path.Replace('/', ' ')))));
        double Rarity(int pages) => Math.Log(1 + (double)_pages.Count / pages);

        var ranked = _pages
            .Where(p => p.Page.Text.Length <= MaxPageCharacters)
            .Select(p => (p.Page,
                Fact: p.Facts.Where(facts.Contains).Sum(f => Rarity(_factPages[f])),
                Wording: p.Words.Where(words.Contains).Sum(w => Rarity(_wordPages[w]))))
            .OrderByDescending(p => p.Fact).ThenByDescending(p => p.Wording).ThenBy(p => p.Page.Id, StringComparer.Ordinal)
            .ToList();

        var chosen = ranked.Where(p => p.Fact > 0).Take(MaxPages).Select(p => p.Page).ToList();
        // A new setting is on no page yet, so also offer the pages it would most likely belong on.
        chosen.AddRange(ranked.Where(p => p.Fact == 0 && p.Wording > 0).Take(Math.Min(MaxPagesWithoutFact, MaxPages - chosen.Count)).Select(p => p.Page));
        if (chosen.Count < MaxPages && ranked.FirstOrDefault(p => p.Page.Id == "repo:README.md").Page is { } readme && !chosen.Contains(readme))
            chosen.Add(readme);

        var total = 0;
        return chosen.TakeWhile(p => (total += p.Text.Length) <= MaxCharacters).ToList();
    }
}

/// <summary>Reads Markdown pages from Git repositories and folders.</summary>
internal static partial class DocSource
{
    [GeneratedRegex(@"(^|/)(CHANGELOG|LICENSE|CODE_OF_CONDUCT|node_modules/|\.github/|\.attachments/)", RegexOptions.IgnoreCase)]
    private static partial Regex Ignored();

    private static bool IsPage(string path) => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !Ignored().IsMatch(path);

    /// <summary>Markdown kept beside the code, as it is at a commit.</summary>
    public static List<DocPage> FromRepo(string repo, string commit, IReadOnlyList<string> exclude) =>
        Git.Run(repo, "ls-tree", "-r", "--name-only", "-z", commit).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => IsPage(p) && !Privacy.IsExcluded(p, exclude))
            .Select(p => new DocPage("repo:" + p, p, null, Git.Show(repo, commit, p) ?? "")).ToList();

    /// <summary>A checked-out Azure wiki, or any folder of Markdown.</summary>
    public static List<DocPage> FromFolder(string root, IReadOnlyList<string> exclude, Func<string, string?> url, bool editable)
    {
        if (!Directory.Exists(root)) throw new ErrorSlipException($"{root} was not found.");
        return Directory.EnumerateFiles(root, "*.md", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(f => (File: f, Path: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .Where(f => !f.Path.StartsWith(".git/", StringComparison.Ordinal) && IsPage(f.Path) && !Privacy.IsExcluded(f.Path, exclude))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f =>
            {
                var page = WikiPath(f.Path);
                return new DocPage("wiki:" + page, page.TrimStart('/'), url(page), File.ReadAllText(f.File), editable ? page : null);
            }).ToList();
    }

    /// <summary>Azure writes a page called "Local setup" as Local-setup.md, and a real hyphen as %2D.</summary>
    public static string WikiPath(string file) =>
        "/" + string.Join('/', file[..^3].Split('/').Select(s => Uri.UnescapeDataString(s.Replace('-', ' '))));
}
