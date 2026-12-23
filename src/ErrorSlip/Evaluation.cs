using System.Text.Json;
using ErrorSlip.Ai;
using ErrorSlip.Core;

namespace ErrorSlip;

/// <summary>A labelled example: a README, a diff, and what the right answer is.</summary>
internal sealed class EvalCase
{
    public string Name { get; set; } = "";
    /// <summary>"wrong", "missing" or "fine".</summary>
    public string Label { get; set; } = "";
    public string Readme { get; set; } = "";
    public string Path { get; set; } = "";
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
}

internal static class Evaluation
{
    public static async Task<int> RunAsync(App app, Options o, CancellationToken ct)
    {
        var folder = System.IO.Path.GetFullPath(o.Get("cases") ?? throw new ErrorSlipException("give --cases <folder>."), app.Cwd);
        if (!Directory.Exists(folder)) throw new ErrorSlipException($"{folder} was not found.");
        var cases = Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal)
            .SelectMany(f => JsonSerializer.Deserialize<List<EvalCase>>(File.ReadAllText(f), Json.Options)!)
            .ToList();
        if (cases.Count == 0) throw new ErrorSlipException("no cases found.");

        var filterOnly = o.Has("filter-only");
        var provider = app.ProviderFrom(o);
        var model = app.ModelFrom(o);
        var maxCost = o.MaxCost(new RepoConfig { MaxCost = 1.0 });
        var spent = 0.0;
        int broken = 0, fine = 0, filterMisses = 0, modelMisses = 0, falseAlarms = 0, filtered = 0, errors = 0;
        IAiClient? client = null;

        foreach (var c in cases)
        {
            var isBroken = c.Label is "wrong" or "missing";
            if (!isBroken && c.Label != "fine") throw new ErrorSlipException($"case '{c.Name}' has an unknown label.");
            var scratch = Directory.CreateTempSubdirectory("errorslip-eval-").FullName;
            try
            {
                var settings = Materialise(scratch, c, maxCost);
                var a = Analyzer.Prepare(settings);
                var sent = a.Decisions.Any(d => d.Send);
                if (isBroken) broken++; else { fine++; if (!sent) filtered++; }
                if (isBroken && !sent) { filterMisses++; app.Out.WriteLine($"FILTER MISS  {c.Name}: {a.Decisions.FirstOrDefault()?.Reason}"); }
                if (filterOnly || !sent) continue;

                if (spent + Cost.Ceiling(ClaudeClient.ModelId(provider, model), a.Readme.Length + c.Before.Length + c.After.Length) > maxCost)
                    throw new ErrorSlipException($"stopped before '{c.Name}': the ${maxCost:0.00} limit would be passed. Raise --max-cost.");
                try
                {
                    await Analyzer.RunAsync(a, settings, async () => client ??= await app.AiAsync(provider, model),
                        ClaudeClient.ModelId(provider, model), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Setup problems affect every case, so stop at once.
                    if (client is null) throw ex as ErrorSlipException ?? new ErrorSlipException(ex.Message);
                    errors++;
                    app.Out.WriteLine($"ERROR        {c.Name}: {ex.GetType().Name}");
                    continue;
                }
                spent += Cost.Of(a.Reply!.Model, a.Reply.InputTokens, a.Reply.OutputTokens);
                if (isBroken && a.Findings.Count == 0) { modelMisses++; app.Out.WriteLine($"MODEL MISS   {c.Name}"); }
                if (!isBroken && a.Findings.Count > 0) { falseAlarms++; app.Out.WriteLine($"FALSE ALARM  {c.Name}: {a.Findings[0].Reason}"); }
            }
            finally { Delete(scratch); }
        }

        app.Out.WriteLine();
        app.Out.WriteLine($"cases: {cases.Count} ({broken} broken, {fine} fine)");
        app.Out.WriteLine($"filter: missed {filterMisses}/{broken} broken, removed {filtered}/{fine} fine before any AI call");
        if (!filterOnly)
        {
            app.Out.WriteLine($"model: missed {modelMisses}, false alarms {falseAlarms}/{fine}, errors {errors}");
            app.Out.WriteLine($"estimated cost: ${spent:0.000} with {model}");
        }
        return 0;
    }

    private static Settings Materialise(string dir, EvalCase c, double maxCost)
    {
        void Write(string relative, string text)
        {
            var full = System.IO.Path.GetFullPath(relative, dir);
            if (!full.StartsWith(dir + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ErrorSlipException($"case '{c.Name}' has a path outside its folder.");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        void Commit() => Git.Run(dir, "-c", "user.name=eval", "-c", "user.email=eval@localhost", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", "eval");

        Git.Run(dir, "init", "-q");
        Write("README.md", c.Readme);
        if (c.Before.Length > 0) Write(c.Path, c.Before);
        Git.Run(dir, "add", "-A");
        Commit();
        var before = Git.Resolve(dir, "HEAD");
        if (c.After.Length > 0) Write(c.Path, c.After); else File.Delete(System.IO.Path.Combine(dir, c.Path));
        Git.Run(dir, "add", "-A");
        Commit();
        return new Settings(dir, before, Git.Resolve(dir, "HEAD"), "README.md", maxCost, []);
    }

    private static void Delete(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
