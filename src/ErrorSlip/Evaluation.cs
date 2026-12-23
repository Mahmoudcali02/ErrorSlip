using System.Text.Json;
using ErrorSlip.Ai;
using ErrorSlip.Core;

namespace ErrorSlip;

/// <summary>A labelled example: a page, a code change, and what the right answer is.</summary>
internal sealed class EvalCase
{
    public string Name { get; set; } = "";
    /// <summary>"wrong", "missing" or "fine".</summary>
    public string Label { get; set; } = "";
    public string Readme { get; set; } = "";
    public string File { get; set; } = "";
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
}

internal static class Evaluation
{
    public static async Task<int> RunAsync(App app, Options o, CancellationToken ct)
    {
        var folder = Path.GetFullPath(o.Get("cases") ?? throw new ErrorSlipException("give --cases <folder>."), app.Cwd);
        if (!Directory.Exists(folder)) throw new ErrorSlipException($"{folder} was not found.");
        var cases = Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal)
            .SelectMany(f => JsonSerializer.Deserialize<List<EvalCase>>(File.ReadAllText(f), Json.Options)!)
            .ToList();
        if (cases.Count == 0) throw new ErrorSlipException("no cases found.");

        var filterOnly = o.Has("filter-only");
        var provider = app.ProviderFrom(o);
        var model = app.ModelFrom(o, provider);
        int broken = 0, fine = 0, filterMisses = 0, modelMisses = 0, falseAlarms = 0, filtered = 0, errors = 0;
        var ai = new AiSession(() => app.AiAsync(provider, model), model, o.MaxCost(new RepoConfig()));

        foreach (var c in cases)
        {
            var isBroken = c.Label is "wrong" or "missing";
            if (!isBroken && c.Label != "fine") throw new ErrorSlipException($"case '{c.Name}' has an unknown label.");
            using var scratch = new TempFolder();
            {
                var (before, after) = Materialise(scratch.Path, c);
                var a = Analyzer.Prepare(scratch.Path, before, after, DocSource.FromRepo(scratch.Path, after, []), []);
                var sent = a.Decisions.Any(d => d.Send) && a.Pages.Count > 0;
                if (isBroken) broken++; else { fine++; if (!sent) filtered++; }
                if (isBroken && !sent) { filterMisses++; app.Out.WriteLine($"FILTER MISS  {c.Name}: {a.Decisions.FirstOrDefault()?.Reason}"); }
                if (filterOnly || !sent) continue;

                try
                {
                    await Analyzer.RunAsync(a, ai, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Setup problems affect every case, so stop at once.
                    if (ai.Calls == 0 || ex is ErrorSlipException { Message: var m } && m.Contains("--max-cost", StringComparison.Ordinal))
                        throw ex as ErrorSlipException ?? new ErrorSlipException(ex.Message);
                    errors++;
                    app.Out.WriteLine($"ERROR        {c.Name}: {ex.GetType().Name}");
                    continue;
                }
                if (isBroken && a.Findings.Count == 0) { modelMisses++; app.Out.WriteLine($"MODEL MISS   {c.Name}"); }
                if (!isBroken && a.Findings.Count > 0) { falseAlarms++; app.Out.WriteLine($"FALSE ALARM  {c.Name}: {a.Findings[0].Reason}"); }
            }
        }

        app.Out.WriteLine();
        app.Out.WriteLine($"cases: {cases.Count} ({broken} broken, {fine} fine)");
        app.Out.WriteLine($"filter: missed {filterMisses}/{broken} broken, removed {filtered}/{fine} fine before any AI call");
        if (!filterOnly)
        {
            app.Out.WriteLine($"model: missed {modelMisses}, false alarms {falseAlarms}/{fine}, errors {errors}");
            app.Out.WriteLine($"estimated cost: ${ai.Spent:0.000} with {model}");
        }
        return 0;
    }

    private static (string Before, string After) Materialise(string dir, EvalCase c)
    {
        void Write(string relative, string text)
        {
            var full = Path.GetFullPath(relative, dir);
            if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ErrorSlipException($"case '{c.Name}' has a path outside its folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        void Commit() => Git.Run(dir, "-c", "user.name=eval", "-c", "user.email=eval@localhost", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", "eval");

        Git.Run(dir, "init", "-q");
        Write("README.md", c.Readme);
        if (c.Before.Length > 0) Write(c.File, c.Before);
        Git.Run(dir, "add", "-A");
        Commit();
        var before = Git.Resolve(dir, "HEAD");
        if (c.After.Length > 0) Write(c.File, c.After); else File.Delete(Path.Combine(dir, c.File));
        Git.Run(dir, "add", "-A");
        Commit();
        return (before, Git.Resolve(dir, "HEAD"));
    }
}
