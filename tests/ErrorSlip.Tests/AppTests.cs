using ErrorSlip.Core;

namespace ErrorSlip.Tests;

public class AppTests
{
    private const string Finding = """
        {"findings":[{"type":"wrong","readmeText":"localhost:5000","replacement":"localhost:8080",
          "evidenceFile":"Program.cs","evidenceLine":"app.Run(\"http://localhost:8080\");","reason":"The port changed."}]}
        """;

    private static (string Base, string Head) Seed(TempRepo repo)
    {
        repo.Write("README.md", "# App\nOpen localhost:5000.\n");
        repo.Write("Program.cs", "app.Run(\"http://localhost:5000\");\n");
        repo.Write(".env", "TOKEN=abc\n");
        var a = repo.Commit();
        repo.Write("Program.cs", "app.Run(\"http://localhost:8080\");\n");
        repo.Write(".env", "TOKEN=do-not-send-this\n");
        return (a, repo.Commit());
    }

    private static async Task<(int Code, string Out, string Err)> Run(TempRepo repo, FakeAi ai, FakeHost host, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var app = new App
        {
            Out = output,
            Err = error,
            Env = _ => null,
            Cwd = repo.Dir,
            AiFactory = (_, _) => Task.FromResult<ErrorSlip.Ai.IAiClient>(ai),
            HostFactory = _ => host,
        };
        var code = await app.RunAsync([.. args, "--audit-log", Path.Combine(repo.Dir, ".git", "audit.jsonl")], CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Dry_run_reports_and_changes_nothing()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var ai = new FakeAi(Finding);
        var host = new FakeHost();
        var result = await Run(repo, ai, host, "check", "--base", a, "--head", b);
        Assert.Equal(0, result.Code);
        Assert.Contains("The port changed.", result.Out);
        Assert.Empty(host.Comments);
        Assert.Empty(host.Fixes);
        Assert.DoesNotContain("do-not-send-this", Assert.Single(ai.Prompts));
    }

    [Fact]
    public async Task Comment_and_fix_modes_use_the_host()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var host = new FakeHost();
        await Run(repo, new FakeAi(Finding), host, "check", "--base", a, "--head", b, "--mode", "comment", "--pr", "1", "--host", "github");
        await Run(repo, new FakeAi(Finding), host, "check", "--base", a, "--head", b, "--mode", "fix-pr", "--branch", "main", "--host", "github");
        Assert.StartsWith(Report.Marker, Assert.Single(host.Comments));
        var fix = Assert.Single(host.Fixes);
        Assert.Equal("# App\nOpen localhost:8080.\n", fix.Content);
        Assert.Contains($"base={a}", fix.Body);
    }

    [Fact]
    public async Task A_failed_AI_call_warns_but_does_not_block()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var result = await Run(repo, new FakeAi("") { Fail = new HttpRequestException("boom") }, new FakeHost(), "check", "--base", a, "--head", b);
        Assert.Equal(0, result.Code);
        Assert.Contains("warning", result.Err);
    }

    [Fact]
    public async Task The_spend_limit_stops_the_call()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var ai = new FakeAi(Finding);
        var result = await Run(repo, ai, new FakeHost(), "check", "--base", a, "--head", b, "--max-cost", "0.0001");
        Assert.Empty(ai.Prompts);
        Assert.Contains("limit", result.Err);
    }

    [Fact]
    public async Task A_pull_request_cannot_loosen_the_config()
    {
        using var repo = new TempRepo();
        repo.Write("README.md", "Open localhost:5000.\n");
        repo.Write("Program.cs", "var p = \"localhost:5000\";\n");
        repo.Write(".errorslip.json", "{\"exclude\":[\"Program.cs\"]}");
        var a = repo.Commit();
        repo.Write("Program.cs", "var p = \"localhost:8080\";\n");
        repo.Write(".errorslip.json", "{}");
        var b = repo.Commit();
        var ai = new FakeAi(Finding);
        await Run(repo, ai, new FakeHost(), "check", "--base", a, "--head", b);
        Assert.Empty(ai.Prompts);
    }
}
