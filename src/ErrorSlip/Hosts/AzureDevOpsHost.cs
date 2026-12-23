using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ErrorSlip.Core;

namespace ErrorSlip.Hosts;

internal sealed class AzureDevOpsHost : IPullRequestHost
{
    private const string Api = "api-version=7.1";
    private const string Zero = "0000000000000000000000000000000000000000";
    private readonly Rest _rest;
    private readonly string _repo;

    public AzureDevOpsHost(HttpClient http, string collectionUrl, string project, string repository,
        Func<CancellationToken, Task<AuthenticationHeaderValue>> auth)
    {
        _repo = $"{Uri.EscapeDataString(project)}/_apis/git/repositories/{Uri.EscapeDataString(repository)}";
        _rest = new Rest(http, new Uri(collectionUrl.TrimEnd('/') + "/"), auth);
    }

    /// <summary>The pipeline's token, then a personal access token, then the machine's Entra ID sign-in.</summary>
    public static Func<CancellationToken, Task<AuthenticationHeaderValue>> Auth(Func<string, string?> env)
    {
        if (env("SYSTEM_ACCESSTOKEN") is { Length: > 0 } pipeline)
            return _ => Task.FromResult(new AuthenticationHeaderValue("Bearer", pipeline));
        if (env("AZURE_DEVOPS_PAT") is { Length: > 0 } pat)
            return _ => Task.FromResult(new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat))));
        var credential = new Azure.Identity.DefaultAzureCredential();
        return async ct =>
        {
            var token = await credential.GetTokenAsync(
                new Azure.Core.TokenRequestContext(["499b84ac-1321-427f-aa17-267ca6975798/.default"]), ct);
            return new AuthenticationHeaderValue("Bearer", token.Token);
        };
    }

    public async Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct)
    {
        var threads = $"{_repo}/pullRequests/{Uri.EscapeDataString(prId)}/threads";
        var (_, list) = await _rest.SendAsync(HttpMethod.Get, $"{threads}?{Api}", null, ct);
        foreach (var thread in list!["value"]!.AsArray())
        {
            var first = thread!["comments"]?.AsArray().FirstOrDefault();
            if (thread["isDeleted"]?.GetValue<bool>() != true && thread["properties"]?["errorslip"] is not null && first is not null)
            {
                await _rest.SendAsync(HttpMethod.Patch, $"{threads}/{thread["id"]}/comments/{first["id"]}?{Api}",
                    new { content = markdown }, ct);
                return;
            }
        }
        if (!createIfMissing) return;
        await _rest.SendAsync(HttpMethod.Post, $"{threads}?{Api}", new
        {
            comments = new[] { new { parentCommentId = 0, content = markdown, commentType = 1 } },
            properties = new { errorslip = "report" },
            status = "closed", // closed threads do not block completion policies
        }, ct);
    }

    public async Task<OpenFixPr?> FindFixPrAsync(string targetBranch, CancellationToken ct)
    {
        var (_, list) = await _rest.SendAsync(HttpMethod.Get,
            $"{_repo}/pullrequests?searchCriteria.status=active&searchCriteria.sourceRefName=refs/heads/{HostNames.FixBranch}"
            + $"&searchCriteria.targetRefName=refs/heads/{Uri.EscapeDataString(targetBranch)}&{Api}", null, ct);
        var pr = list!["value"]!.AsArray().FirstOrDefault();
        return pr is null ? null : new OpenFixPr(pr["pullRequestId"]!.ToString(), pr["description"]?.GetValue<string>() ?? "");
    }

    public async Task<string> UpsertFixPrAsync(FixPr fix, OpenFixPr? existing, CancellationToken ct)
    {
        var (_, refs) = await _rest.SendAsync(HttpMethod.Get, $"{_repo}/refs?filter=heads/{HostNames.FixBranch}&{Api}", null, ct);
        var current = refs!["value"]!.AsArray()
            .FirstOrDefault(r => r!["name"]!.GetValue<string>() == $"refs/heads/{HostNames.FixBranch}")?["objectId"]?.GetValue<string>();

        // Reset the ErrorSlip branch to the new head, then push one commit on top.
        await _rest.SendAsync(HttpMethod.Post, $"{_repo}/refs?{Api}",
            new[] { new { name = $"refs/heads/{HostNames.FixBranch}", oldObjectId = current ?? Zero, newObjectId = fix.HeadCommit } }, ct);
        await _rest.SendAsync(HttpMethod.Post, $"{_repo}/pushes?{Api}", new
        {
            refUpdates = new[] { new { name = $"refs/heads/{HostNames.FixBranch}", oldObjectId = fix.HeadCommit } },
            commits = new[]
            {
                new
                {
                    comment = fix.Title,
                    changes = new[]
                    {
                        new { changeType = "edit", item = new { path = "/" + fix.Path }, newContent = new { content = fix.Content, contentType = "rawtext" } },
                    },
                },
            },
        }, ct);

        // Azure DevOps limits descriptions to 4000 characters. The marker is at the start, so it survives.
        var description = fix.Body.Length > 4000 ? fix.Body[..3990] + "\n..." : fix.Body;
        if (existing is not null)
        {
            await _rest.SendAsync(HttpMethod.Patch, $"{_repo}/pullrequests/{existing.Id}?{Api}", new { title = fix.Title, description }, ct);
            return existing.Id;
        }
        var (_, pr) = await _rest.SendAsync(HttpMethod.Post, $"{_repo}/pullrequests?{Api}", new
        {
            sourceRefName = $"refs/heads/{HostNames.FixBranch}",
            targetRefName = $"refs/heads/{fix.TargetBranch}",
            title = fix.Title,
            description,
        }, ct);
        return pr!["pullRequestId"]!.ToString();
    }
}
