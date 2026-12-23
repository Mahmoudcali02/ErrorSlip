using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ErrorSlip.Core;

namespace ErrorSlip.Hosts;

internal sealed record OpenFixPr(string Id, string Body);

internal sealed record FixPr(string TargetBranch, string HeadCommit, string Path, string Content, string Title, string Body);

/// <summary>Everything ErrorSlip needs from a code host. It never writes to the target branch.</summary>
internal interface IPullRequestHost
{
    /// <summary>Creates the ErrorSlip comment on a pull request, or updates the one already there.</summary>
    Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct);

    Task<OpenFixPr?> FindFixPrAsync(string targetBranch, CancellationToken ct);

    /// <summary>Puts one commit on the ErrorSlip branch and opens the fix pull request, or updates the open one.</summary>
    Task<string> UpsertFixPrAsync(FixPr fix, OpenFixPr? existing, CancellationToken ct);
}

internal static class HostNames
{
    public const string FixBranch = "errorslip/readme-fix";
}

/// <summary>Small JSON helper for the REST-based hosts. Errors never include request headers.</summary>
internal sealed class Rest(HttpClient http, Uri root, Func<CancellationToken, Task<AuthenticationHeaderValue>> auth)
{
    public async Task<(int Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken ct, params int[] allowed)
    {
        using var request = new HttpRequestMessage(method, new Uri(root, path));
        request.Headers.Authorization = await auth(ct);
        request.Headers.UserAgent.ParseAdd("errorslip/0.1");
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, Json.Options), Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode && !allowed.Contains(status))
            throw new ErrorSlipException($"{method} {request.RequestUri!.AbsolutePath} returned {status}: {Message(text)}");

        JsonNode? node = null;
        if (text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json")
            node = JsonNode.Parse(text);
        return (status, node);
    }

    private static string Message(string body)
    {
        try { return JsonNode.Parse(body)?["message"]?.GetValue<string>() ?? "no message"; }
        catch (JsonException) { return "no message"; }
        catch (InvalidOperationException) { return "no message"; }
    }
}
