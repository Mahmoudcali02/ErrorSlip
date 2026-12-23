using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ErrorSlip.Core;

namespace ErrorSlip.DevOps;

internal sealed record WikiPage(string Text, string Version);

/// <summary>What ErrorSlip needs from a platform. Another one, such as GitHub, would implement this.</summary>
internal interface IPlatform
{
    /// <summary>Updates ErrorSlip's one comment on a pull request. Creates it only when asked to.</summary>
    Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct);

    /// <summary>Reads every page of a wiki, using the folder as working space.</summary>
    Task<List<DocPage>> LoadWikiAsync(string wiki, string folder, IReadOnlyList<string> exclude, CancellationToken ct);

    Task<WikiPage> GetPageAsync(string wiki, string path, CancellationToken ct);

    /// <summary>Saves a page only if it is still at the version that was read.</summary>
    Task SavePageAsync(string wiki, string path, WikiPage page, string comment, CancellationToken ct);
}

internal sealed class AzureDevOps : IPlatform
{
    private const string Api = "api-version=7.1";
    private readonly HttpClient _http;
    private readonly Uri _root;
    private readonly string _project;
    private readonly string? _repository;
    private readonly Func<CancellationToken, Task<AuthenticationHeaderValue>> _auth;

    public AzureDevOps(HttpClient http, string organisationUrl, string project, string? repository,
        Func<CancellationToken, Task<AuthenticationHeaderValue>> auth)
    {
        if (!Uri.TryCreate(organisationUrl.TrimEnd('/') + "/", UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps)
            throw new ErrorSlipException("the organisation must be an https address, such as https://dev.azure.com/your-organisation.");
        (_http, _root, _project, _repository, _auth) = (http, root, project, repository, auth);
    }

    /// <summary>The pipeline's own token, then a personal access token, then the machine's Entra ID sign-in.</summary>
    public static Func<CancellationToken, Task<AuthenticationHeaderValue>> Auth(Func<string, string?> env)
    {
        if (env("SYSTEM_ACCESSTOKEN") is { Length: > 0 } pipeline)
            return _ => Task.FromResult(new AuthenticationHeaderValue("Bearer", pipeline));
        if (env("AZURE_DEVOPS_PAT") is { Length: > 0 } pat)
            return _ => Task.FromResult(new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat))));
        var credential = new global::Azure.Identity.DefaultAzureCredential();
        return async ct =>
        {
            // The fixed application id of Azure DevOps.
            var token = await credential.GetTokenAsync(
                new global::Azure.Core.TokenRequestContext(["499b84ac-1321-427f-aa17-267ca6975798/.default"]), ct);
            return new AuthenticationHeaderValue("Bearer", token.Token);
        };
    }

    public async Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct)
    {
        if (_repository is null) throw new ErrorSlipException("BUILD_REPOSITORY_NAME is not set, so the pull request cannot be found.");
        var threads = $"{Part(_project)}/_apis/git/repositories/{Part(_repository)}/pullRequests/{Part(prId)}/threads";
        var (list, _) = await SendAsync(HttpMethod.Get, $"{threads}?{Api}", null, null, ct);
        foreach (var thread in list!["value"]!.AsArray())
        {
            var first = thread!["comments"]?.AsArray().FirstOrDefault();
            if (thread["isDeleted"]?.GetValue<bool>() == true || thread["properties"]?["errorslip"] is null || first is null) continue;
            await SendAsync(HttpMethod.Patch, $"{threads}/{thread["id"]}/comments/{first["id"]}?{Api}", new { content = markdown }, null, ct);
            return;
        }
        if (!createIfMissing) return;
        await SendAsync(HttpMethod.Post, $"{threads}?{Api}", new
        {
            comments = new[] { new { parentCommentId = 0, content = markdown, commentType = 1 } },
            properties = new { errorslip = "report" },
            status = "closed", // closed threads do not block completion policies
        }, null, ct);
    }

    public async Task<List<DocPage>> LoadWikiAsync(string wiki, string folder, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        var (project, info) = await FindWikiAsync(wiki, ct);
        var name = info["name"]!.GetValue<string>();
        var isProjectWiki = info["type"]?.GetValue<string>() == "projectWiki";
        var (repo, _) = await SendAsync(HttpMethod.Get,
            $"{Part(project)}/_apis/git/repositories/{Part(info["repositoryId"]!.GetValue<string>())}?{Api}", null, null, ct);
        var clone = new Uri(repo!["remoteUrl"]!.GetValue<string>());
        if (clone.Host != _root.Host || clone.Scheme != Uri.UriSchemeHttps)
            throw new ErrorSlipException($"the wiki's Git address is on another host ({clone.Host}), so the sign-in was not sent to it.");

        var args = new List<string> { "clone", "--quiet", "--depth", "1" };
        if (!isProjectWiki && info["versions"]?.AsArray().FirstOrDefault()?["version"]?.GetValue<string>() is { } branch)
            args.Add("--branch=" + branch);
        args.AddRange(["--", clone.AbsoluteUri, "wiki"]);
        if (!Git.TryRun(folder, (await _auth(ct)).ToString(), out _, out var error, [.. args]))
            throw new ErrorSlipException($"the wiki '{name}' could not be read: {error.Trim()}");

        var root = Path.GetFullPath(Path.Combine(folder, "wiki", info["mappedPath"]?.GetValue<string>().Trim('/') ?? ""));
        // Pages of a "code wiki" belong to a normal repository, where they are changed by pull request.
        return DocSource.FromFolder(root, exclude,
            page => $"{_root}{Part(project)}/_wiki/wikis/{Part(name)}?pagePath={Part(page)}", editable: isProjectWiki);
    }

    public async Task<WikiPage> GetPageAsync(string wiki, string path, CancellationToken ct)
    {
        var (page, version) = await SendAsync(HttpMethod.Get, await PageUrlAsync(wiki, path, ct) + "&includeContent=true", null, null, ct);
        return new WikiPage(page!["content"]?.GetValue<string>() ?? "",
            version ?? throw new ErrorSlipException($"Azure gave no version for '{path}', so it cannot be edited safely."));
    }

    public async Task SavePageAsync(string wiki, string path, WikiPage page, string comment, CancellationToken ct) =>
        await SendAsync(HttpMethod.Put, await PageUrlAsync(wiki, path, ct) + "&comment=" + Part(comment), new { content = page.Text }, page.Version, ct);

    private async Task<string> PageUrlAsync(string wiki, string path, CancellationToken ct)
    {
        var (project, info) = await FindWikiAsync(wiki, ct);
        if (info["type"]?.GetValue<string>() != "projectWiki")
            throw new ErrorSlipException("this wiki is published from a code repository. Change its pages with a pull request there.");
        return $"{Part(project)}/_apis/wiki/wikis/{Part(info["id"]!.GetValue<string>())}/pages?path={Part(path)}&{Api}";
    }

    /// <summary>Accepts "auto", a wiki name, or "project/wiki name".</summary>
    private async Task<(string Project, JsonNode Wiki)> FindWikiAsync(string wiki, CancellationToken ct)
    {
        var slash = wiki.IndexOf('/');
        var (project, name) = slash < 0 ? (_project, wiki) : (wiki[..slash], wiki[(slash + 1)..]);
        var (list, _) = await SendAsync(HttpMethod.Get, $"{Part(project)}/_apis/wiki/wikis?{Api}", null, null, ct);
        var all = list!["value"]!.AsArray().Select(w => w!).ToList();
        var found = name == "auto"
            ? all.FirstOrDefault(w => w["type"]?.GetValue<string>() == "projectWiki") ?? all.FirstOrDefault()
            : all.FirstOrDefault(w => string.Equals(w["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase));
        return (project, found ?? throw new ErrorSlipException(all.Count == 0
            ? $"project '{project}' has no wiki, or this sign-in cannot see it."
            : $"no wiki called '{name}'. Found: {string.Join(", ", all.Select(w => w["name"]))}."));
    }

    private static string Part(string text) => Uri.EscapeDataString(text);

    private async Task<(JsonNode? Body, string? Version)> SendAsync(HttpMethod method, string path, object? body, string? ifMatch, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(_root, path));
        request.Headers.Authorization = await _auth(ct);
        request.Headers.Accept.ParseAdd("application/json");
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, Json.Options), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        var isJson = response.Content.Headers.ContentType?.MediaType == "application/json";
        // Azure answers a bad sign-in with 203 or a redirect to an HTML page instead of an error.
        if ((int)response.StatusCode is 203 or 302 or 401 || response.IsSuccessStatusCode && text.Length > 0 && !isJson)
            throw new ErrorSlipException("Azure DevOps did not accept the sign-in. Check the token and its permissions.");
        if ((int)response.StatusCode == 412)
            throw new ErrorSlipException("the page was edited by someone else in the meantime, so it was left alone.");
        if (!response.IsSuccessStatusCode)
            throw new ErrorSlipException($"{method} {request.RequestUri!.AbsolutePath} returned {(int)response.StatusCode}: {Message(text)}");
        return (text.Length == 0 ? null : JsonNode.Parse(text),
            response.Headers.TryGetValues("ETag", out var tags) ? tags.FirstOrDefault() : null);
    }

    private static string Message(string body)
    {
        try { return JsonNode.Parse(body)?["message"]?.GetValue<string>() ?? "no message"; }
        catch (JsonException) { return "no message"; }
        catch (InvalidOperationException) { return "no message"; }
    }
}
