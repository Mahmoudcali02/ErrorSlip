using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ErrorSlip.Core;

namespace ErrorSlip.Hosts;

internal sealed class GitHubHost : IPullRequestHost
{
    private readonly Rest _rest;
    private readonly string _repo;
    private readonly string _owner;

    public GitHubHost(HttpClient http, string repository, string token, string apiUrl = "https://api.github.com")
    {
        var parts = repository.Split('/');
        if (parts.Length != 2) throw new ErrorSlipException("the GitHub repository must look like owner/name.");
        _owner = parts[0];
        _repo = $"repos/{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}";
        _rest = new Rest(http, new Uri(apiUrl.TrimEnd('/') + "/"),
            _ => Task.FromResult(new AuthenticationHeaderValue("Bearer", token)));
    }

    public async Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct)
    {
        var id = int.TryParse(prId, out var n) ? n : throw new ErrorSlipException("the pull request number must be a number.");
        for (var page = 1; page <= 30; page++)
        {
            var (_, comments) = await _rest.SendAsync(HttpMethod.Get, $"{_repo}/issues/{id}/comments?per_page=100&page={page}", null, ct);
            var list = comments!.AsArray();
            // Only a bot's comment is ours; anyone can type the marker.
            var mine = list.FirstOrDefault(c => c!["body"]?.GetValue<string>().StartsWith(Report.Marker, StringComparison.Ordinal) == true
                                                && c["user"]?["type"]?.GetValue<string>() == "Bot");
            if (mine is not null)
            {
                await _rest.SendAsync(HttpMethod.Patch, $"{_repo}/issues/comments/{mine["id"]}", new { body = markdown }, ct);
                return;
            }
            if (list.Count < 100) break;
        }
        if (createIfMissing)
            await _rest.SendAsync(HttpMethod.Post, $"{_repo}/issues/{id}/comments", new { body = markdown }, ct);
    }

    public async Task<OpenFixPr?> FindFixPrAsync(string targetBranch, CancellationToken ct)
    {
        var head = Uri.EscapeDataString($"{_owner}:{HostNames.FixBranch}");
        var (_, prs) = await _rest.SendAsync(HttpMethod.Get,
            $"{_repo}/pulls?state=open&head={head}&base={Uri.EscapeDataString(targetBranch)}", null, ct);
        var pr = prs!.AsArray().FirstOrDefault();
        return pr is null ? null : new OpenFixPr(pr["number"]!.ToString(), pr["body"]?.GetValue<string>() ?? "");
    }

    public async Task<string> UpsertFixPrAsync(FixPr fix, OpenFixPr? existing, CancellationToken ct)
    {
        var (_, commit) = await _rest.SendAsync(HttpMethod.Get, $"{_repo}/git/commits/{fix.HeadCommit}", null, ct);
        var (_, tree) = await _rest.SendAsync(HttpMethod.Post, $"{_repo}/git/trees", new
        {
            base_tree = commit!["tree"]!["sha"]!.GetValue<string>(),
            tree = new[] { new { path = fix.Path, mode = "100644", type = "blob", content = fix.Content } },
        }, ct);
        var (_, created) = await _rest.SendAsync(HttpMethod.Post, $"{_repo}/git/commits", new
        {
            message = fix.Title,
            tree = tree!["sha"]!.GetValue<string>(),
            parents = new[] { fix.HeadCommit },
        }, ct);
        var sha = created!["sha"]!.GetValue<string>();

        var (status, _) = await _rest.SendAsync(HttpMethod.Post, $"{_repo}/git/refs",
            new { @ref = $"refs/heads/{HostNames.FixBranch}", sha }, ct, 422);
        if (status == 422) // the branch exists; it belongs to ErrorSlip, so moving it is safe
            await _rest.SendAsync(HttpMethod.Patch, $"{_repo}/git/refs/heads/{HostNames.FixBranch}", new { sha, force = true }, ct);

        if (existing is not null)
        {
            await _rest.SendAsync(HttpMethod.Patch, $"{_repo}/pulls/{existing.Id}", new { title = fix.Title, body = fix.Body }, ct);
            return existing.Id;
        }
        var (_, pr) = await _rest.SendAsync(HttpMethod.Post, $"{_repo}/pulls",
            new { title = fix.Title, body = fix.Body, head = HostNames.FixBranch, @base = fix.TargetBranch }, ct);
        return pr!["number"]!.ToString();
    }
}
