using System.Text.Json;
using ErrorSlip.Ai;

namespace ErrorSlip.Core;

internal sealed record Settings(
    string Repo, string Base, string Head, string ReadmePath, double MaxCost, IReadOnlyList<string> Exclude);

internal sealed class Analysis
{
    public string Readme { get; init; } = "";
    public List<Decision> Decisions { get; init; } = new();
    public List<Finding> Findings { get; set; } = new();
    public List<Rejected> Rejected { get; set; } = new();
    public List<string> FilesSent { get; init; } = new();
    public int Redactions { get; set; }
    public int PromptCharacters { get; set; }
    public AiReply? Reply { get; set; }
}

/// <summary>Diff, filter, redact, ask, verify. Knows nothing about any hosting platform.</summary>
internal static class Analyzer
{
    private const int MaxPatch = 60_000;
    private const int MaxTotal = 400_000;

    public static Analysis Prepare(Settings s)
    {
        var head = Git.Resolve(s.Repo, s.Head);
        var baseCommit = Git.Resolve(s.Repo, s.Base);
        var mergeBase = Git.Run(s.Repo, "merge-base", baseCommit, head).Trim();
        var readme = Git.Show(s.Repo, head, s.ReadmePath)
                     ?? throw new ErrorSlipException($"{s.ReadmePath} does not exist at {s.Head}.");

        // Facts come from the old README too, so editing the README cannot hide a change.
        var facts = ReadmeFacts.Extract(readme + "\n" + (Git.Show(s.Repo, mergeBase, s.ReadmePath) ?? ""));
        var decisions = ChangeFilter.Apply(DiffParser.Between(s.Repo, baseCommit, head), facts, s.ReadmePath,
            p => Git.Show(s.Repo, mergeBase, p), p => Git.Show(s.Repo, head, p));

        for (var i = 0; i < decisions.Count; i++)
        {
            var d = decisions[i];
            if (Privacy.IsExcluded(d.Change.Path, s.Exclude) || d.Change.OldPath is { } old && Privacy.IsExcluded(old, s.Exclude))
                decisions[i] = d with { Send = false, Reason = "excluded: never sent to the AI" };
            else if (d.Send && d.Change.Patch.Length > MaxPatch)
                decisions[i] = d with { Send = false, Reason = "diff too large to send" };
        }
        return new Analysis { Readme = readme, Decisions = decisions };
    }

    public static async Task RunAsync(Analysis a, Settings s, Func<Task<IAiClient>> ai, string model, CancellationToken ct)
    {
        var sent = new List<FileChange>();
        var total = 0;
        foreach (var d in a.Decisions.Where(d => d.Send).ToList())
        {
            var (patch, n) = Privacy.Redact(d.Change.Patch);
            if (total + patch.Length > MaxTotal)
            {
                a.Decisions[a.Decisions.IndexOf(d)] = d with { Send = false, Reason = "total size limit reached" };
                continue;
            }
            total += patch.Length;
            a.Redactions += n;
            var copy = new FileChange { Path = d.Change.Path, OldPath = d.Change.OldPath, Kind = d.Change.Kind, Patch = patch };
            copy.Added.AddRange(d.Change.Added);
            copy.Removed.AddRange(d.Change.Removed);
            sent.Add(copy);
        }
        if (sent.Count == 0) return;

        var (readme, readmeRedactions) = Privacy.Redact(a.Readme);
        a.Redactions += readmeRedactions;
        var prompt = Prompt.User(readme, sent);
        a.PromptCharacters = prompt.Length + Prompt.System.Length;

        var ceiling = Cost.Ceiling(model, a.PromptCharacters);
        if (ceiling > s.MaxCost)
            throw new ErrorSlipException($"this run could cost up to ${ceiling:0.00}, over the ${s.MaxCost:0.00} limit (--max-cost).");

        a.FilesSent.AddRange(sent.Select(c => c.Path));
        var client = await ai();
        a.Reply = await client.AnalyseAsync(Prompt.System, prompt, ct);

        FindingsReply reply;
        try
        {
            reply = JsonSerializer.Deserialize<FindingsReply>(a.Reply.Json, Json.Options) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ErrorSlipException("the model's reply did not match the expected format.");
        }
        (a.Findings, a.Rejected) = Verifier.Check(reply.Findings, a.Readme, sent.ToDictionary(c => c.Path));
    }
}
