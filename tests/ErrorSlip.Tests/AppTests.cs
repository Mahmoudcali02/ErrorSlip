using ErrorSlip.DevOps;

namespace ErrorSlip.Tests;

public class AppTests
{
    private const string Finding = """
        {"findings":[{"type":"wrong","page":"wiki:/Local setup","docText":"localhost:5000","replacement":"localhost:8080",
          "evidenceFile":"Program.cs","evidenceLine":"app.Run(\"http://localhost:8080\");","reason":"The port changed."}]}
        """;

    private static (string Base, string Head) Seed(TempRepo repo)
    {
        repo.Write("Program.cs", "app.Run(\"http://localhost:5000\");\n");
        repo.Write(".env", "TOKEN=abc\n");
        var a = repo.Commit();
        repo.Write("Program.cs", "app.Run(\"http://localhost:8080\");\n");
        repo.Write(".env", "TOKEN=do-not-send-this\n");
        return (a, repo.Commit());
    }

    private static FakePlatform Wiki() => new()
    {
        Wiki =
        {
            ["/Local setup"] = new WikiPage("# Setup\nOpen localhost:5000.\n", "v1"),
            ["/Holidays"] = new WikiPage("Ask your manager.\n", "v1"),
        },
    };

    private static async Task<(int Code, string Out, string Err)> Run(TempRepo repo, FakeAi ai, FakePlatform platform, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var app = new App
        {
            Out = output, Err = error, Env = _ => null, Cwd = repo.Dir,
            AiFactory = () => ai, PlatformFactory = () => platform,
        };
        var log = args[0] == "apply" ? [] : new[] { "--audit-log", Path.Combine(repo.Dir, ".git", "audit.jsonl") };
        var code = await app.RunAsync([.. args, .. log], CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task A_check_finds_the_wiki_page_and_changes_nothing()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var ai = new FakeAi(Finding);
        var wiki = Wiki();
        var result = await Run(repo, ai, wiki, "check", "--base", a, "--head", b, "--wiki", "auto");
        Assert.Equal(0, result.Code);
        Assert.Contains("The port changed.", result.Out);
        Assert.Empty(wiki.Comments);
        Assert.Contains("5000", wiki.Wiki["/Local setup"].Text);
        var prompt = Assert.Single(ai.Prompts);
        Assert.DoesNotContain("do-not-send-this", prompt);
        Assert.DoesNotContain("Ask your manager", prompt);
    }

    [Fact]
    public async Task A_correction_reaches_the_wiki_only_through_an_approved_plan()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var wiki = Wiki();
        var plan = Path.Combine(repo.Dir, ".git", "plan.json");
        await Run(repo, new FakeAi(Finding), wiki, "check", "--base", a, "--head", b, "--wiki", "auto", "--comment", "--pr", "1", "--plan", plan);
        Assert.Contains("[Local setup](https://wiki/Local setup)", Assert.Single(wiki.Comments));
        Assert.Contains("5000", wiki.Wiki["/Local setup"].Text);

        Assert.Equal(0, (await Run(repo, new FakeAi(""), wiki, "apply", "--plan", plan)).Code);
        Assert.Equal("# Setup\nOpen localhost:8080.\n", wiki.Wiki["/Local setup"].Text);

        // The text is gone now, so approving the same plan again must not touch the page.
        var again = await Run(repo, new FakeAi(""), wiki, "apply", "--plan", plan);
        Assert.Equal(2, again.Code);
        Assert.Contains("left alone", again.Err);
    }

    [Fact]
    public async Task A_run_without_corrections_removes_an_old_plan()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var plan = Path.Combine(repo.Dir, ".git", "plan.json");
        File.WriteAllText(plan, "{}");
        await Run(repo, new FakeAi("{\"findings\":[]}"), Wiki(), "check", "--base", a, "--head", b, "--wiki", "auto", "--plan", plan);
        Assert.False(File.Exists(plan));
    }

    [Fact]
    public async Task A_failed_AI_call_warns_but_does_not_block()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var result = await Run(repo, new FakeAi("") { Fail = new HttpRequestException("boom") }, Wiki(), "check", "--base", a, "--head", b, "--wiki", "auto");
        Assert.Equal(0, result.Code);
        Assert.Contains("warning", result.Err);
    }

    [Fact]
    public async Task The_spend_limit_stops_the_call()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var ai = new FakeAi(Finding);
        var result = await Run(repo, ai, Wiki(), "check", "--base", a, "--head", b, "--wiki", "auto", "--max-cost", "0.0001");
        Assert.Empty(ai.Prompts);
        Assert.Contains("limit", result.Err);
    }

    [Fact]
    public async Task A_pull_request_cannot_loosen_the_config()
    {
        using var repo = new TempRepo();
        repo.Write("Program.cs", "var p = \"localhost:5000\";\n");
        repo.Write(".errorslip.json", "{\"exclude\":[\"Program.cs\"]}");
        var a = repo.Commit();
        repo.Write("Program.cs", "var p = \"localhost:8080\";\n");
        repo.Write(".errorslip.json", "{}");
        var b = repo.Commit();
        var ai = new FakeAi(Finding);
        await Run(repo, ai, Wiki(), "check", "--base", a, "--head", b, "--wiki", "auto");
        Assert.Empty(ai.Prompts);
    }

    [Fact]
    public async Task Text_from_the_model_cannot_issue_pipeline_commands()
    {
        using var repo = new TempRepo();
        var (a, b) = Seed(repo);
        var ai = new FakeAi(Finding.Replace("The port changed.", "##vso[task.setvariable variable=x]y"));
        var result = await Run(repo, ai, Wiki(), "check", "--base", a, "--head", b, "--wiki", "auto");
        Assert.DoesNotContain("##vso[", result.Out);
    }

    [Fact]
    public async Task A_scan_finds_docs_that_were_already_out_of_date()
    {
        using var repo = new TempRepo();
        repo.Write("src/Program.cs", "app.Run(\"http://localhost:8080\");\nvar db = Env(\"BOOKING_DB\");\n");
        repo.Commit();
        var wiki = Wiki();
        wiki.Wiki["/Database"] = new WikiPage("Set `BOOKING_DB`. See src/Program.cs. Run `docker run --rm`.\n", "v1");
        var ai = new FakeAi(Finding.Replace("Program.cs", "src/Program.cs"));

        var free = await Run(repo, ai, wiki, "scan", "--wiki", "auto");
        Assert.Contains("Local setup", free.Out);
        Assert.Contains("port 5000", free.Out);
        Assert.DoesNotContain("Database", free.Out);
        Assert.Empty(ai.Prompts);

        var full = await Run(repo, ai, wiki, "scan", "--wiki", "auto", "--ai");
        Assert.Contains("The port changed.", full.Out);
        Assert.Single(ai.Prompts);
    }
}
