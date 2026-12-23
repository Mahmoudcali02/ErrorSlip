using ErrorSlip.Ai;
using ErrorSlip.Core;
using ErrorSlip.DevOps;

namespace ErrorSlip;

/// <summary>The commands. Everything external is passed in, so tests can replace it.</summary>
internal sealed class App
{
    public required TextWriter Out { get; init; }
    public required TextWriter Err { get; init; }
    public required Func<string, string?> Env { get; init; }
    public required string Cwd { get; init; }
    public Func<IAiClient>? AiFactory { get; init; }
    public Func<IPlatform>? PlatformFactory { get; init; }

    public const string Help = """
        ErrorSlip - finds the documentation pages that a code change has made wrong or incomplete.

          errorslip check --base <ref> [options]    check a code change against the docs
          errorslip scan [options]                  find docs that are already out of date
          errorslip apply --plan <file>             make approved corrections in the wiki
          errorslip eval --cases <folder>           measure accuracy on labelled cases

        Where the documentation is (Markdown in the repository is always included):
          --wiki <name>        an Azure DevOps wiki: auto, a name, or project/name
          --docs <folder>      a folder of Markdown, such as a wiki you have cloned
          --org <url>          default SYSTEM_COLLECTIONURI, set by Azure Pipelines
          --project <name>     default SYSTEM_TEAMPROJECT, set by Azure Pipelines

        check:
          --base, --head <ref> found automatically in Azure Pipelines
          --comment            report on the pull request instead of only printing
          --pr <id>            found automatically in Azure Pipelines

        scan:
          --repo <a,b,c>       every repository the docs describe
          --ai                 let Claude confirm the leads and suggest corrections

        General:
          --plan <file>        write wiki corrections here for someone to approve
          --repo <folder>      default the current folder
          --provider <name>    anthropic (default) or foundry
          --model <id>         default claude-opus-5-6, or claude-opus-5-5 on Foundry
          --max-cost <usd>     refuse to spend more than this (default 1.00)
          --exclude <globs>    more files that must never be sent, separated by commas
          --audit-log <file>   default ~/.errorslip/audit.jsonl
          --filter-only        stop before the AI and show what would be sent
          --fail-on-findings   exit 1 when something is wrong or missing

        Only apply changes the wiki. If the AI fails, check warns and exits 0, so it never blocks a pull request.
        Exit codes: 0 done, 1 findings (with --fail-on-findings), 2 usage or setup error.
        """;

    public async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        try
        {
            var o = Options.Parse(args);
            if (o.Command == "help" || o.Has("help")) { Out.WriteLine(Help); return 0; }
            return o.Command switch
            {
                "scan" => await ScanAsync(o, ct),
                "apply" => await ApplyAsync(o, ct),
                "eval" => await Evaluation.RunAsync(this, o, ct),
                _ => await CheckAsync(o, ct),
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Say(Err, "errorslip: " + (ex is ErrorSlipException ? ex.Message : $"unexpected {ex.GetType().Name}: {ex.Message}"));
            return 2;
        }
    }

    /// <summary>Prints text that may come from code, docs or the model, without letting it issue pipeline commands.</summary>
    private static void Say(TextWriter to, string text) => to.WriteLine(text.Replace("##vso[", "## vso[").Replace("##[", "## ["));

    private string? Value(string name) => Env(name) is { Length: > 0 } v ? v : null;

    public Provider ProviderFrom(Options o) =>
        Enum.TryParse<Provider>(o.Get("provider") ?? Value("ERRORSLIP_PROVIDER") ?? "anthropic", true, out var p) && Enum.IsDefined(p)
            ? p
            : throw new ErrorSlipException("--provider must be anthropic or foundry.");

    public string ModelFrom(Options o, Provider provider) => o.Get("model") ?? Value("ERRORSLIP_MODEL") ?? ClaudeClient.DefaultModel(provider);

    public Task<IAiClient> AiAsync(Provider provider, string model) =>
        Task.FromResult(AiFactory is not null ? AiFactory() : ClaudeClient.Create(provider, model, Env));

    private IPlatform Platform(Options o)
    {
        if (PlatformFactory is not null) return PlatformFactory();
        string Need(string option, string variable) => o.Get(option) ?? Value(variable)
            ?? throw new ErrorSlipException($"give --{option} (in Azure Pipelines it comes from {variable}).");
        // Redirects mean a failed sign-in, and must not carry the token elsewhere.
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
        return new AzureDevOps(http, Need("org", "SYSTEM_COLLECTIONURI"), Need("project", "SYSTEM_TEAMPROJECT"),
            Value("BUILD_REPOSITORY_NAME"), AzureDevOps.Auth(Env));
    }

    private async Task<List<DocPage>> LoadDocsAsync(Options o, IEnumerable<(string Repo, string Commit)> repos, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        if (o.Get("docs") is not null && o.Get("wiki") is not null) throw new ErrorSlipException("give --wiki or --docs, not both.");
        var list = repos.ToList();
        var pages = list.SelectMany(r =>
        {
            var found = DocSource.FromRepo(r.Repo, r.Commit, exclude);
            var name = Path.GetFileName(r.Repo.TrimEnd('/', '\\'));
            return list.Count == 1 ? found : found.Select(p => p with { Id = $"repo:{name}/{p.Title}", Title = $"{name}/{p.Title}" });
        }).ToList();
        if (o.Get("docs") is { } folder) pages.AddRange(DocSource.FromFolder(Path.GetFullPath(folder, Cwd), exclude, _ => null, editable: false));
        if (o.Get("wiki") is { } wiki)
        {
            using var temp = new TempFolder();
            pages.AddRange(await Platform(o).LoadWikiAsync(wiki, temp.Path, exclude, ct));
        }
        if (pages.Count == 0) throw new ErrorSlipException("no documentation found. Give --wiki or --docs.");
        foreach (var p in pages.Where(p => p.Text.Length > DocIndex.MaxPageCharacters))
            Say(Err, $"errorslip: warning: '{p.Title}' is too long to check.");
        return pages;
    }

    private string AuditPath(Options o) => o.Get("audit-log") ?? Value("ERRORSLIP_AUDIT_LOG")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".errorslip", "audit.jsonl");

    private static List<string> Exclude(Options o, RepoConfig config) =>
        config.Exclude.Concat(o.Get("exclude")?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []).ToList();

    private static string Explain(Exception ex) => ex switch
    {
        ErrorSlipException => ex.Message,
        Anthropic.Exceptions.AnthropicUnauthorizedException => "sign-in failed. Run 'ant auth login' or set ANTHROPIC_API_KEY.",
        _ => $"the AI call failed ({ex.GetType().Name}).",
    };

    private async Task<int> CheckAsync(Options o, CancellationToken ct)
    {
        var repo = Path.GetFullPath(o.Get("repo") ?? ".", Cwd);
        var pipeline = PipelineContext.Detect(Env);
        var head = Git.Resolve(repo, o.Get("head") ?? pipeline.Head ?? "HEAD");
        var baseCommit = Git.Resolve(repo, o.Get("base") ?? pipeline.Base
            ?? throw new ErrorSlipException("give --base, the commit or branch to compare against."));
        var prId = o.Get("pr") ?? pipeline.PullRequest;
        if (o.Has("comment") && prId is null) throw new ErrorSlipException("--comment needs a pull request. Give --pr.");

        var config = RepoConfig.Load(repo, baseCommit);
        var exclude = Exclude(o, config);
        var pages = await LoadDocsAsync(o, [(repo, head)], exclude, ct);
        var a = Analyzer.Prepare(repo, baseCommit, head, pages, exclude);

        foreach (var d in a.Decisions) Say(Out, $"{(d.Send ? "send" : "skip")}  {d.Change.Path}  ({d.Reason})");
        Say(Out, $"\n{a.Pages.Count} of {pages.Count} documentation pages could be affected.");
        foreach (var p in a.Pages) Say(Out, $"page  {p.Title}");
        if (o.Has("filter-only")) return 0;

        var provider = ProviderFrom(o);
        var model = ModelFrom(o, provider);
        var ai = new AiSession(() => AiAsync(provider, model), model, o.MaxCost(config));
        string? error = null;
        try { await Analyzer.RunAsync(a, ai, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { error = Explain(ex); }
        Audit.Write(AuditPath(o), "check", head, provider.ToString(), ai, a.Findings.Count, a.Rejected.Count, error);
        if (error is not null)
        {
            Say(Err, "errorslip: warning: " + error + " The documentation was not checked.");
            return 0;
        }

        var report = Report.Markdown(a.Findings, a.Rejected, a.Pages.ToDictionary(p => p.Id));
        Say(Out, "\n" + report);
        foreach (var r in a.Rejected) Say(Out, $"discarded: {r.Why}");
        SavePlan(o, a.Findings, a.Pages, report);
        if (o.Has("comment"))
        {
            // Stay quiet on clean pull requests, but do correct an earlier comment.
            await Platform(o).UpsertCommentAsync(prId!, report, a.Findings.Count > 0, ct);
            Out.WriteLine("The pull request comment is up to date.");
        }
        return o.Has("fail-on-findings") && a.Findings.Count > 0 ? 1 : 0;
    }

    private async Task<int> ScanAsync(Options o, CancellationToken ct)
    {
        var repos = (o.Get("repo") ?? ".").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => Path.GetFullPath(r.Trim(), Cwd)).ToList();
        var commits = repos.Select(r => (Repo: r, Commit: Git.Resolve(r, "HEAD"))).ToList();
        var configs = commits.Select(c => RepoConfig.Load(c.Repo, c.Commit)).ToList();
        var exclude = configs.SelectMany(c => Exclude(o, c)).Distinct().ToList();
        var pages = await LoadDocsAsync(o, commits, exclude, ct);
        var scanner = new Scanner(repos, exclude);
        var leads = scanner.FindLeads(pages);

        Say(Out, $"Checked {pages.Count} pages against {scanner.FileCount} code files. {leads.Count} mention something the code does not have:\n");
        foreach (var l in leads)
        {
            Say(Out, l.Page.Title + (l.Page.Url is null ? "" : $"  {l.Page.Url}"));
            foreach (var f in l.NotFound) Say(Out, $"  {f.Kind} {f.Value}");
        }
        if (!o.Has("ai") || o.Has("filter-only"))
        {
            if (leads.Count > 0) Out.WriteLine("\nThese are leads, not proof. Add --ai to have Claude check them.");
            return o.Has("fail-on-findings") && leads.Count > 0 ? 1 : 0;
        }

        var provider = ProviderFrom(o);
        var model = ModelFrom(o, provider);
        var ai = new AiSession(() => AiAsync(provider, model), model, o.MaxCost(configs[0]));
        var findings = new List<Finding>();
        var rejected = new List<Rejected>();
        string? error = null;
        var done = 0;
        foreach (var lead in leads.Where(l => l.Page.Text.Length <= DocIndex.MaxPageCharacters))
        {
            try
            {
                var (accepted, dropped) = await scanner.ConfirmAsync(lead, ai, ct);
                findings.AddRange(accepted);
                rejected.AddRange(dropped);
                done++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { error = Explain(ex); break; }
        }
        Audit.Write(AuditPath(o), "scan", commits[0].Commit, provider.ToString(), ai, findings.Count, rejected.Count, error);
        if (error is not null) Say(Err, $"errorslip: warning: stopped after {done} of {leads.Count} pages. {error}");
        var report = Report.Markdown(findings, rejected, pages.ToDictionary(p => p.Id), scan: true);
        Say(Out, "\n" + report);
        SavePlan(o, findings, pages, report);
        return error is not null ? 2 : o.Has("fail-on-findings") && findings.Count > 0 ? 1 : 0;
    }

    private void SavePlan(Options o, IEnumerable<Finding> findings, IEnumerable<DocPage> pages, string report)
    {
        if (o.Get("plan") is not { } file) return;
        file = Path.GetFullPath(file, Cwd);
        // An old plan must never be approved by mistake.
        File.Delete(file);
        var plan = Plan.From(o.Get("wiki"), findings, pages);
        if (plan is null) { Out.WriteLine("There are no wiki corrections to approve."); return; }
        plan.Save(file);
        Out.WriteLine($"{plan.Fixes.Count} wiki correction(s) are waiting for approval in {file}");
        if (Value("TF_BUILD") is null) return;
        File.WriteAllText(file + ".md", report);
        Out.WriteLine($"##vso[task.uploadsummary]{file}.md");
        Out.WriteLine("##vso[task.setvariable variable=hasFixes;isOutput=true]true");
    }

    private async Task<int> ApplyAsync(Options o, CancellationToken ct)
    {
        var plan = Plan.Load(Path.GetFullPath(o.Get("plan") ?? throw new ErrorSlipException("give --plan <file>."), Cwd));
        var platform = Platform(o);
        var failed = 0;
        foreach (var group in plan.Fixes.GroupBy(f => f.Path))
        {
            try
            {
                var page = await platform.GetPageAsync(plan.Wiki, group.Key, ct);
                var text = page.Text;
                foreach (var fix in group)
                {
                    // The page may have changed since the plan was made.
                    if (!Verifier.AppearsOnce(text, fix.OldText)) throw new ErrorSlipException("the text to correct is no longer there exactly once, so the page was left alone.");
                    text = Verifier.Apply(text, [new Finding { Type = "wrong", DocText = fix.OldText, Replacement = fix.NewText }]);
                }
                await platform.SavePageAsync(plan.Wiki, group.Key, page with { Text = text }, "ErrorSlip: approved correction", ct);
                Say(Out, $"updated  {group.Key}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failed++;
                Say(Err, $"errorslip: {group.Key}: {(ex is ErrorSlipException ? ex.Message : ex.GetType().Name)}");
            }
        }
        return failed == 0 ? 0 : 2;
    }
}
