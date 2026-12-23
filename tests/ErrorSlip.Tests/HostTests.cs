using System.Net;
using System.Text;
using ErrorSlip.Core;
using ErrorSlip.Hosts;

namespace ErrorSlip.Tests;

public class HostTests
{
    private sealed class Stub(Func<HttpRequestMessage, (int, string)> answer) : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static GitHubHost GitHub(Stub stub) => new(new HttpClient(stub), "me/app", "secret-token");

    [Theory]
    [InlineData("Bot", "PATCH /repos/me/app/issues/comments/5")]
    [InlineData("User", "POST /repos/me/app/issues/1/comments")]
    public async Task GitHub_updates_only_its_own_comment(string author, string expected)
    {
        var stub = new Stub(r => r.Method == HttpMethod.Get
            ? (200, "[{\"id\":5,\"body\":\"<!-- errorslip -->\",\"user\":{\"type\":\"" + author + "\"}}]")
            : (200, "{}"));
        await GitHub(stub).UpsertCommentAsync("1", Report.Marker, true, default);
        Assert.Equal(expected, stub.Calls[^1]);
    }

    [Fact]
    public async Task GitHub_never_writes_to_the_target_branch()
    {
        var stub = new Stub(r => (200, """{"sha":"abc","number":3,"tree":{"sha":"t"}}"""));
        await GitHub(stub).UpsertFixPrAsync(new FixPr("main", "head", "README.md", "x", "t", "b"), null, default);
        Assert.DoesNotContain(stub.Calls, c => c.Contains("refs/heads/main"));
        Assert.Equal("POST /repos/me/app/pulls", stub.Calls[^1]);
    }

    [Fact]
    public async Task Errors_do_not_contain_the_token()
    {
        var stub = new Stub(_ => (401, """{"message":"Bad credentials"}"""));
        var ex = await Assert.ThrowsAsync<ErrorSlipException>(() => GitHub(stub).UpsertCommentAsync("1", "x", true, default));
        Assert.DoesNotContain("secret-token", ex.ToString());
    }

    [Fact]
    public async Task Azure_DevOps_updates_the_existing_thread()
    {
        var stub = new Stub(r => r.Method == HttpMethod.Get
            ? (200, """{"value":[{"id":2,"properties":{"errorslip":{}},"comments":[{"id":1}]}]}""")
            : (200, "{}"));
        var host = new AzureDevOpsHost(new HttpClient(stub), "https://dev.azure.com/org/", "proj", "repo",
            _ => Task.FromResult(new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "t")));
        await host.UpsertCommentAsync("4", "x", true, default);
        Assert.EndsWith("/pullRequests/4/threads/2/comments/1", stub.Calls[^1]);
    }
}
