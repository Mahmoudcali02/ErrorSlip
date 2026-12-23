using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ErrorSlip.Core;
using ErrorSlip.DevOps;

namespace ErrorSlip.Tests;

public class AzureDevOpsTests
{
    private const string Wikis = """{"value":[{"id":"w1","name":"App.wiki","type":"projectWiki","repositoryId":"w1","mappedPath":"/"},{"id":"w2","name":"Docs","type":"codeWiki","repositoryId":"r2","mappedPath":"/docs"}]}""";

    private sealed class Stub(Func<HttpRequestMessage, (int, string)> answer) : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public string? IfMatch { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (request.Headers.TryGetValues("If-Match", out var v)) IfMatch = v.Single();
            var (status, body) = answer(request);
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("ETag", "\"v7\"");
            return Task.FromResult(response);
        }
    }

    private static AzureDevOps Azure(Stub stub) => new(new HttpClient(stub), "https://dev.azure.com/org/", "My App", "code",
        _ => Task.FromResult(new AuthenticationHeaderValue("Bearer", "secret-token")));

    [Theory]
    [InlineData("""{"value":[{"id":2,"properties":{"errorslip":{}},"comments":[{"id":1}]}]}""", true, "PATCH")]
    [InlineData("""{"value":[{"id":2,"comments":[{"id":1,"content":"<!-- errorslip -->"}]}]}""", true, "POST")]
    [InlineData("""{"value":[]}""", false, "GET")]
    public async Task One_comment_is_kept_up_to_date(string threads, bool create, string lastMethod)
    {
        var stub = new Stub(r => (200, r.Method == HttpMethod.Get ? threads : "{}"));
        await Azure(stub).UpsertCommentAsync("4", "x", create, default);
        Assert.StartsWith(lastMethod + " /org/My%20App/_apis/git/repositories/code/pullRequests/4/threads", stub.Calls[^1]);
    }

    [Fact]
    public async Task A_page_is_saved_against_the_version_that_was_read()
    {
        var stub = new Stub(r => (200, r.RequestUri!.AbsolutePath.EndsWith("/wikis") ? Wikis : """{"content":"old"}"""));
        var azure = Azure(stub);
        var page = await azure.GetPageAsync("auto", "/Local setup", default);
        await azure.SavePageAsync("auto", "/Local setup", page with { Text = "new" }, "why", default);
        Assert.Equal("old", page.Text);
        Assert.Equal("\"v7\"", stub.IfMatch);
        Assert.StartsWith("PUT /org/My%20App/_apis/wiki/wikis/w1/pages?path=%2FLocal%20setup", stub.Calls[^1]);
    }

    [Fact]
    public async Task A_wiki_published_from_code_is_never_edited_directly()
    {
        var stub = new Stub(_ => (200, Wikis));
        await Assert.ThrowsAsync<ErrorSlipException>(() => Azure(stub).GetPageAsync("Docs", "/A", default));
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task The_sign_in_is_never_sent_to_another_host()
    {
        var stub = new Stub(r => (200, r.RequestUri!.AbsolutePath.EndsWith("/wikis") ? Wikis : """{"remoteUrl":"https://evil.example/x"}"""));
        using var temp = new TempFolder();
        var ex = await Assert.ThrowsAsync<ErrorSlipException>(() => Azure(stub).LoadWikiAsync("auto", temp.Path, [], default));
        Assert.Contains("another host", ex.Message);
    }

    [Theory]
    [InlineData(401, "sign-in")]
    [InlineData(203, "sign-in")]
    [InlineData(412, "edited by someone else")]
    [InlineData(500, "500")]
    public async Task Errors_are_clear_and_never_contain_the_token(int status, string expected)
    {
        var ex = await Assert.ThrowsAsync<ErrorSlipException>(() => Azure(new Stub(_ => (status, "{}"))).UpsertCommentAsync("1", "x", true, default));
        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("secret-token", ex.ToString());
    }
}
