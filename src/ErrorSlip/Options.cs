using System.Globalization;
using System.Text.Json;
using ErrorSlip.Core;

namespace ErrorSlip;

/// <summary>Command line options, with defaults taken from the CI system's own variables.</summary>
internal sealed class Options
{
    private static readonly string[] Values =
        ["base", "head", "repo", "readme", "mode", "provider", "model", "host", "pr", "branch", "max-cost", "audit-log", "cases", "exclude"];
    private static readonly string[] Flags = ["filter-only", "fail-on-findings", "help"];

    private readonly Dictionary<string, string> _values = new();
    private readonly HashSet<string> _flags = new();

    public string Command { get; private set; } = "help";
    public string? Get(string name) => _values.GetValueOrDefault(name);
    public bool Has(string flag) => _flags.Contains(flag);

    public static Options Parse(string[] args)
    {
        var o = new Options();
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") return o;
        o.Command = args[0];
        if (o.Command is not ("check" or "facts" or "eval"))
            throw new ErrorSlipException($"unknown command '{o.Command}'. Run errorslip --help.");
        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : null;
            if (name is not null && Flags.Contains(name)) o._flags.Add(name);
            else if (name is not null && Values.Contains(name))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ErrorSlipException($"--{name} needs a value.");
                o._values[name] = args[++i];
            }
            else throw new ErrorSlipException($"unknown argument '{args[i]}'.");
        }
        return o;
    }

    public double MaxCost(RepoConfig config)
    {
        var text = Get("max-cost");
        if (text is null) return config.MaxCost ?? 1.0;
        return double.TryParse(text, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v
            : throw new ErrorSlipException("--max-cost must be a number of US dollars above 0.");
    }
}

/// <summary>.errorslip.json, read from the base commit so a pull request cannot loosen its own rules.</summary>
internal sealed class RepoConfig
{
    public List<string> Exclude { get; set; } = new();
    public double? MaxCost { get; set; }

    public static RepoConfig Load(string repo, string baseCommit)
    {
        var text = Git.Show(repo, baseCommit, ".errorslip.json");
        if (text is null) return new RepoConfig();
        try { return JsonSerializer.Deserialize<RepoConfig>(text, Json.Options) ?? new RepoConfig(); }
        catch (JsonException ex) { throw new ErrorSlipException($".errorslip.json is not valid JSON ({ex.Message})."); }
    }
}

/// <summary>What the CI system says about this run.</summary>
internal sealed record CiContext(string? Host, string? Base, string? Head, string? PullRequest, string? Branch)
{
    public static CiContext Detect(Func<string, string?> env)
    {
        string? Value(string name) => env(name) is { Length: > 0 } v ? v : null;

        if (Value("GITHUB_ACTIONS") is not null)
        {
            string? baseSha = null, headSha = null, number = null;
            if (Value("GITHUB_EVENT_PATH") is { } path && File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.TryGetProperty("pull_request", out var pr))
                {
                    baseSha = pr.GetProperty("base").GetProperty("sha").GetString();
                    headSha = pr.GetProperty("head").GetProperty("sha").GetString();
                    number = pr.GetProperty("number").GetRawText();
                }
                else if (root.TryGetProperty("before", out var before))
                {
                    baseSha = before.GetString();
                    headSha = root.GetProperty("after").GetString();
                }
            }
            return new("github", baseSha, headSha, number, Value("GITHUB_REF_NAME"));
        }

        if (Value("TF_BUILD") is not null)
        {
            var target = Value("SYSTEM_PULLREQUEST_TARGETBRANCH")?.Replace("refs/heads/", "");
            return new("azure", target is null ? null : "origin/" + target,
                Value("SYSTEM_PULLREQUEST_SOURCECOMMITID") ?? Value("BUILD_SOURCEVERSION"),
                Value("SYSTEM_PULLREQUEST_PULLREQUESTID"),
                Value("BUILD_SOURCEBRANCH")?.Replace("refs/heads/", ""));
        }

        if (Value("CODEBUILD_BUILD_ID") is not null)
        {
            var trigger = Value("CODEBUILD_WEBHOOK_TRIGGER");
            return new(null, Value("CODEBUILD_WEBHOOK_BASE_REF")?.Replace("refs/heads/", "origin/"),
                Value("CODEBUILD_RESOLVED_SOURCE_VERSION"),
                Value("ERRORSLIP_PR_ID") ?? (trigger?.StartsWith("pr/", StringComparison.Ordinal) == true ? trigger[3..] : null),
                Value("CODEBUILD_WEBHOOK_HEAD_REF")?.Replace("refs/heads/", ""));
        }

        return new(null, null, null, null, null);
    }
}
