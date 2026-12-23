using System.Text.Json;
using ErrorSlip.Ai;

namespace ErrorSlip.Core;

/// <summary>Everything one run sends to the AI, with its running cost. Refuses to pass the limit.</summary>
internal sealed class AiSession(Func<Task<IAiClient>> connect, string model, double maxCost)
{
    private IAiClient? _client;

    public string Model => model;
    public List<string> FilesSent { get; } = new();
    public List<string> PagesSent { get; } = new();
    public int Calls { get; private set; }
    public int Redactions { get; private set; }
    public long Characters { get; private set; }
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public double Spent => Cost.Of(model, InputTokens, OutputTokens);

    public async Task<(List<Finding> Accepted, List<Rejected> Rejected)> AskAsync(
        string system, IReadOnlyList<DocPage> pages, IReadOnlyList<FileChange> files, CancellationToken ct)
    {
        string Clean(string text)
        {
            var (clean, n) = Privacy.Redact(text);
            Redactions += n;
            return clean;
        }

        var prompt = Prompt.User(pages.Select(p => p with { Text = Clean(p.Text) }), files.Select(f => (f, Clean(f.Patch))));
        var ceiling = Cost.Ceiling(model, prompt.Length + system.Length);
        if (Spent + ceiling > maxCost)
            throw new ErrorSlipException($"the next AI call could bring this run to ${Spent + ceiling:0.00}, over the ${maxCost:0.00} limit (--max-cost).");

        _client ??= await connect();
        FilesSent.AddRange(files.Select(f => f.Path));
        PagesSent.AddRange(pages.Select(p => p.Id));
        Characters += prompt.Length + system.Length;
        Calls++;
        var reply = await _client.AnalyseAsync(system, prompt, ct);
        InputTokens += reply.InputTokens;
        OutputTokens += reply.OutputTokens;

        FindingsReply parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<FindingsReply>(reply.Json, Json.Options) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ErrorSlipException("the model's reply did not match the expected format.");
        }
        return Verifier.Check(parsed.Findings, pages.ToDictionary(p => p.Id), files.ToDictionary(f => f.Path));
    }
}

internal sealed class Analysis
{
    public List<Decision> Decisions { get; init; } = new();
    public List<DocPage> Pages { get; init; } = new();
    public List<Finding> Findings { get; set; } = new();
    public List<Rejected> Rejected { get; set; } = new();
}

/// <summary>Checks one code change against the documentation. Knows nothing about any hosting platform.</summary>
internal static class Analyzer
{
    private const int MaxPatch = 60_000;
    private const int MaxTotal = 300_000;

    /// <summary>Filters the change and picks the pages. No AI, no cost.</summary>
    public static Analysis Prepare(string repo, string baseCommit, string head, IEnumerable<DocPage> pages, IReadOnlyList<string> exclude)
    {
        var mergeBase = Git.Run(repo, "merge-base", baseCommit, head).Trim();
        var docs = new DocIndex(pages);
        var decisions = ChangeFilter.Apply(DiffParser.Between(repo, baseCommit, head), docs,
            p => Git.Show(repo, mergeBase, p), p => Git.Show(repo, head, p));

        var total = 0;
        for (var i = 0; i < decisions.Count; i++)
        {
            var d = decisions[i];
            if (Privacy.IsExcluded(d.Change.Path, exclude) || d.Change.OldPath is { } old && Privacy.IsExcluded(old, exclude))
                decisions[i] = d with { Send = false, Reason = "excluded: never sent to the AI" };
            else if (d.Send && d.Change.Patch.Length > MaxPatch)
                decisions[i] = d with { Send = false, Reason = "NOT CHECKED: diff too large to send" };
            else if (d.Send && (total += d.Change.Patch.Length) > MaxTotal)
                decisions[i] = d with { Send = false, Reason = "NOT CHECKED: total size limit reached" };
        }
        var sent = decisions.Where(d => d.Send).ToList();
        return new Analysis { Decisions = decisions, Pages = sent.Count == 0 ? [] : docs.Select(sent) };
    }

    public static async Task RunAsync(Analysis a, AiSession ai, CancellationToken ct)
    {
        var sent = a.Decisions.Where(d => d.Send).Select(d => d.Change).ToList();
        if (sent.Count == 0 || a.Pages.Count == 0) return;
        (a.Findings, a.Rejected) = await ai.AskAsync(Prompt.Change, a.Pages, sent, ct);
    }
}
