using System.Text.RegularExpressions;
using Amazon.CodeCommit;
using ErrorSlip.Ai;
using ErrorSlip.Core;
using ErrorSlip.Hosts;

namespace ErrorSlip;

/// <summary>The commands. Everything external is passed in, so tests can replace it.</summary>
internal sealed partial class App
{
    public required TextWriter Out { get; init; }
    public required TextWriter Err { get; init; }
    public required Func<string, string?> Env { get; init; }
    public required string Cwd { get; init; }
    public Func<Provider, string, Task<IAiClient>>? AiFactory { get; init; }
    public Func<string, IPullRequestHost>? HostFactory { get; init; }

    [GeneratedRegex("<!-- errorslip base=([0-9a-f]{40}) -->")]
    private static partial Regex BaseMarker();

    public const string Help = """
        ErrorSlip - finds the parts of a README that a code change has made wrong or incomplete.

          errorslip check --base <ref> --head <ref> [options]   analyse a change
          errorslip facts [--readme <path>]                     show what the README claims
          errorslip eval --cases <folder> [--filter-only]       measure accuracy on labelled cases

        Options for check:
          --mode dry-run|comment|fix-pr   default dry-run, which changes nothing
          --repo <folder>                 default the current folder
          --readme <path>                 default README.md
          --provider anthropic|bedrock|foundry   default anthropic (or ERRORSLIP_PROVIDER)
          --model <id>                    default claude-opus-5-6 (or ERRORSLIP_MODEL)
          --host github|azure|codecommit  detected in CI where possible
          --pr <id>                       pull request to comment on
          --branch <name>                 target branch for fix-pr
          --max-cost <usd>                refuse a run that could cost more (default 1.00)
          --exclude <glob,glob>           more files that must never be sent
          --audit-log <file>              default ~/.errorslip/audit.jsonl (or ERRORSLIP_AUDIT_LOG)
          --filter-only                   stop before the AI and show what would be sent
          --fail-on-findings              exit 1 when something is wrong or missing

        Exit codes: 0 done, 1 findings (with --fail-on-findings), 2 usage or setup error.
        If the AI call fails, ErrorSlip warns and exits 0 so it never blocks a pull request.
        """;

    public async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        try
        {
            var o = Options.Parse(args);
            if (o.Command == "help" || o.Has("help")) { Out.WriteLine(Help); return 0; }
            var repo = Path.GetFullPath(o.Get("repo") ?? ".", Cwd);
            return o.Command switch
            {
                "facts" => Facts(repo, o),
                "eval" => await Evaluation.RunAsync(this, o, ct),
                _ => await CheckAsync(repo, o, ct),
            };
        }
        catch (ErrorSlipException ex)
        {
            Err.WriteLine("errorslip: " + ex.Message);
            return 2;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Err.WriteLine($"errorslip: unexpected {ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }

    private int Facts(string repo, Options o)
    {
        var path = Path.Combine(repo, o.Get("readme") ?? "README.md");
        if (!File.Exists(path)) throw new ErrorSlipException($"{path} was not found.");
        foreach (var f in ReadmeFacts.Extract(File.ReadAllText(path))) Out.WriteLine($"{f.Kind,-8} {f.Value}");
        return 0;
    }

    public Provider ProviderFrom(Options o) =>
        Enum.TryParse<Provider>(o.Get("provider") ?? Value("ERRORSLIP_PROVIDER") ?? "anthropic", true, out var p) && Enum.IsDefined(p)
            ? p
            : throw new ErrorSlipException("--provider must be anthropic, bedrock or foundry.");

    public string ModelFrom(Options o) => o.Get("model") ?? Value("ERRORSLIP_MODEL") ?? ClaudeClient.DefaultModel;

    public async Task<IAiClient> AiAsync(Provider provider, string model) =>
        AiFactory is not null ? await AiFactory(provider, model) : await ClaudeClient.CreateAsync(provider, model, Env);

    private string? Value(string name) => Env(name) is { Length: > 0 } v ? v : null;

    private async Task<int> CheckAsync(string repo, Options o, CancellationToken ct)
    {
        var ci = CiContext.Detect(Env);
        var mode = o.Get("mode") ?? "dry-run";
        if (mode is not ("dry-run" or "comment" or "fix-pr")) throw new ErrorSlipException("--mode must be dry-run, comment or fix-pr.");

        var head = o.Get("head") ?? ci.Head ?? "HEAD";
        var baseRef = o.Get("base") ?? ci.Base ?? throw new ErrorSlipException("give --base, the commit or branch to compare against.");
        if (baseRef.Trim('0').Length == 0) baseRef = head + "~1"; // the first push of a branch has no previous commit

        var prId = o.Get("pr") ?? ci.PullRequest;
        if (mode == "comment" && prId is null) throw new ErrorSlipException("comment mode needs a pull request. Give --pr.");

        IPullRequestHost? host = null;
        OpenFixPr? open = null;
        var branch = o.Get("branch") ?? ci.Branch;
        if (mode != "dry-run") host = CreateHost(o.Get("host") ?? ci.Host);
        if (mode == "fix-pr")
        {
            if (branch is null) throw new ErrorSlipException("fix-pr mode needs the target branch. Give --branch.");
            open = await host!.FindFixPrAsync(branch, ct);
            // Cover every commit since the open fix was started, so earlier fixes are not lost.
            var marker = BaseMarker().Match(open?.Body ?? "");
            if (marker.Success && Git.TryRun(repo, out _, out _, "merge-base", "--is-ancestor", marker.Groups[1].Value, head))
                baseRef = marker.Groups[1].Value;
        }

        var baseCommit = Git.Resolve(repo, baseRef);
        var config = RepoConfig.Load(repo, baseCommit);
        var exclude = config.Exclude.Concat(o.Get("exclude")?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []).ToList();
        var settings = new Settings(repo, baseCommit, Git.Resolve(repo, head), o.Get("readme") ?? "README.md", o.MaxCost(config), exclude);

        var analysis = Analyzer.Prepare(settings);
        foreach (var d in analysis.Decisions)
            Out.WriteLine($"{(d.Send ? "send" : "skip")}  {d.Change.Path}  ({d.Reason})");
        if (o.Has("filter-only")) return 0;

        var provider = ProviderFrom(o);
        var model = ModelFrom(o);
        var audit = o.Get("audit-log") ?? Value("ERRORSLIP_AUDIT_LOG")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".errorslip", "audit.jsonl");
        try
        {
            await Analyzer.RunAsync(analysis, settings, () => AiAsync(provider, model), ClaudeClient.ModelId(provider, model), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A failed check must not block anyone's pull request.
            var why = ex switch
            {
                ErrorSlipException => ex.Message,
                Anthropic.Exceptions.AnthropicUnauthorizedException => "sign-in failed. Run 'ant auth login' or set ANTHROPIC_API_KEY.",
                _ => $"the AI call failed ({ex.GetType().Name}).",
            };
            Audit.Write(audit, settings, analysis, provider.ToString(), model, why, DateTime.UtcNow);
            Err.WriteLine("errorslip: warning: " + why + " The README was not checked.");
            return 0;
        }
        Audit.Write(audit, settings, analysis, provider.ToString(), ClaudeClient.ModelId(provider, model), null, DateTime.UtcNow);

        var report = Report.Markdown(analysis.Findings, analysis.Rejected, settings.ReadmePath);
        Out.WriteLine();
        Out.WriteLine(report);
        foreach (var r in analysis.Rejected) Out.WriteLine($"discarded: {r.Why}");

        if (mode == "comment")
        {
            // Stay quiet on clean pull requests, but do correct an earlier comment.
            await host!.UpsertCommentAsync(prId!, report, analysis.Findings.Count > 0, ct);
            Out.WriteLine($"Pull request {prId} is up to date.");
        }
        else if (mode == "fix-pr")
        {
            var fixedReadme = Verifier.Apply(analysis.Readme, analysis.Findings);
            if (fixedReadme == analysis.Readme)
            {
                Out.WriteLine("Nothing to fix automatically, so no pull request was opened or changed.");
            }
            else
            {
                var body = $"<!-- errorslip base={baseCommit} -->\nCaused by changes up to `{settings.Head[..10]}`. "
                           + "Please review before merging.\n\n" + report.Replace(Report.Marker + "\n", "");
                var id = await host!.UpsertFixPrAsync(new FixPr(branch!, settings.Head, settings.ReadmePath, fixedReadme,
                    $"docs: update {settings.ReadmePath} to match the code", body), open, ct);
                Out.WriteLine($"Fix pull request: {id}");
            }
        }
        return o.Has("fail-on-findings") && analysis.Findings.Count > 0 ? 1 : 0;
    }

    private IPullRequestHost CreateHost(string? name)
    {
        if (name is null) throw new ErrorSlipException("give --host github, azure or codecommit.");
        if (HostFactory is not null) return HostFactory(name);
        string Need(string variable) => Value(variable) ?? throw new ErrorSlipException($"{variable} is not set.");
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        return name switch
        {
            "github" => new GitHubHost(http, Need("GITHUB_REPOSITORY"), Need("GITHUB_TOKEN"),
                Value("GITHUB_API_URL") ?? "https://api.github.com"),
            "azure" => new AzureDevOpsHost(http, Need("SYSTEM_COLLECTIONURI"), Need("SYSTEM_TEAMPROJECT"),
                Need("BUILD_REPOSITORY_NAME"), AzureDevOpsHost.Auth(Env)),
            "codecommit" => new CodeCommitHost(new AmazonCodeCommitClient(), Need("ERRORSLIP_CODECOMMIT_REPOSITORY")),
            _ => throw new ErrorSlipException("--host must be github, azure or codecommit."),
        };
    }
}
