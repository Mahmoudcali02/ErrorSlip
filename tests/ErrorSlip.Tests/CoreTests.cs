using ErrorSlip.Core;

namespace ErrorSlip.Tests;

public class CoreTests
{
    private const string Readme = "Set `DATABASE_URL`. Runs on localhost:5000.\n\n```\nerr run --seed\n```\nSee src/app/main.cs and GET /api/rooms.\n";

    [Fact]
    public void Facts_are_extracted_from_a_page()
    {
        var facts = DocFacts.Extract(Readme);
        Assert.Contains(new Fact("env", "DATABASE_URL"), facts);
        Assert.Contains(new Fact("port", "5000"), facts);
        Assert.Contains(new Fact("option", "--seed"), facts);
        Assert.Contains(new Fact("path", "src/app/main.cs"), facts);
        Assert.Contains(new Fact("route", "/api/rooms"), facts);
        Assert.Contains(new Fact("command", "err run --seed"), facts);
    }

    [Fact]
    public void Long_file_names_are_kept_whole() =>
        Assert.Equal(["data/app.rules.2026-12-23T01.json"],
            DocFacts.Extract("Saved as data/app.rules.2026-12-23T01.json.").Where(f => f.Kind == "path").Select(f => f.Value));

    [Theory]
    [InlineData("class A { void M() { } }", "class A { /* x */ void M() { } }", "TriviaOnly")]
    [InlineData("class A { }", "using System;\nclass A { }", "ImportsOnly")]
    [InlineData("public class A { public int M() => 1; }", "public class A { public int N() => 1; }", "PublicApi")]
    [InlineData("public class A { private int M() => 1; }", "public class A { private int N() => 1; }", "Internal")]
    [InlineData("class A { string S = \"a\"; }", "class A { string S = \"b\"; }", "Literals")]
    [InlineData("public interface I { void M(); }", "public interface I { void M(int x); }", "PublicApi")]
    public void CSharp_changes_are_classified(string before, string after, string expected) =>
        Assert.Equal(expected, CSharpInspector.Compare(before, after).ToString());

    [Fact]
    public void Diff_parser_reads_renames_and_lines_that_look_like_headers()
    {
        var changes = DiffParser.Parse(
            "diff --git a/old.txt b/new.txt\nsimilarity index 90%\nrename from old.txt\nrename to new.txt\n@@ -1 +1 @@\n--- not a header\n+++ also content\n");
        var c = Assert.Single(changes);
        Assert.Equal(ChangeKind.Renamed, c.Kind);
        Assert.Equal("old.txt", c.OldPath);
        Assert.Equal("-- not a header", Assert.Single(c.Removed));
        Assert.Equal("++ also content", Assert.Single(c.Added));
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("src/certs/server.pem")]
    [InlineData("config/secrets.json")]
    [InlineData("internal/plan.txt")]
    public void Sensitive_files_are_never_sent(string path) =>
        Assert.True(Privacy.IsExcluded(path, ["internal/**"]));

    [Theory]
    [InlineData("var k = \"AKIAABCDEFGHIJKLMNOP\";", "AKIAABCDEFGHIJKLMNOP")]
    [InlineData("\"ApiKey\": \"hunter2-very-secret\"", "hunter2")]
    [InlineData("Server=db;Password=Sup3rSecretValue;", "Sup3rSecretValue")]
    [InlineData("postgres://admin:p4ssw0rd!@db:5432/x", "p4ssw0rd")]
    public void Secrets_are_redacted(string text, string secret)
    {
        var (clean, count) = Privacy.Redact(text);
        Assert.DoesNotContain(secret, clean);
        Assert.True(count > 0);
    }

    [Fact]
    public void Ordinary_code_is_not_redacted() =>
        Assert.Equal(0, Privacy.Redact("public void Log(string token) { token = Token.Next(); }").Count);

    private static DocPage Page(string id, string text) => new(id, id, null, text);

    private static (List<Finding>, List<Rejected>) Verify(Finding f, string readme)
    {
        var change = new FileChange { Path = "a.cs" };
        change.Added.Add("  var port = 8080;");
        return Verifier.Check([f], new Dictionary<string, DocPage> { ["p"] = Page("p", readme) }, new Dictionary<string, FileChange> { ["a.cs"] = change });
    }

    private static Finding Wrong(string old, string evidence = "var port = 8080;") =>
        new() { Type = "wrong", Page = "p", DocText = old, Replacement = "port 8080", EvidenceFile = "a.cs", EvidenceLine = evidence, Reason = "r" };

    [Theory]
    [InlineData("port 5000 and port 5000", "port 5000", "var port = 8080;", "more than once")]
    [InlineData("port 5000", "port 9999", "var port = 8080;", "not on the page")]
    [InlineData("port 5000", "port 5000", "var port = 1;", "not in the code")]
    public void Unprovable_findings_are_rejected(string readme, string old, string evidence, string why)
    {
        var (accepted, rejected) = Verify(Wrong(old, evidence), readme);
        Assert.Empty(accepted);
        Assert.Contains(why, Assert.Single(rejected).Why);
    }

    [Fact]
    public void Accepted_fix_changes_only_the_quoted_text_and_keeps_line_endings()
    {
        var readme = "# T\r\nUse port 5000.\r\nDone\r\n";
        var (accepted, _) = Verify(Wrong("port 5000"), readme);
        Assert.Equal("# T\r\nUse port 8080.\r\nDone\r\n", Verifier.Apply(readme, accepted));
    }

    [Fact]
    public void Report_contains_model_text_safely()
    {
        var f = Wrong("```bash\nrun\n```");
        f.Reason = "ping @someone <img src=x>";
        var text = Report.Markdown([f], [], new Dictionary<string, DocPage> { ["p"] = new("p", "Setup] (x", "https://x/y", "") });
        Assert.Contains("````\n```bash", text);
        // Ordinal: a culture-aware search ignores the zero-width space that breaks the mention.
        Assert.DoesNotContain("@someone", text, StringComparison.Ordinal);
        Assert.Contains("@\u200Bsomeone", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", text);
        Assert.Contains("[Setup) (x](https://x/y)", text);
    }

    [Theory]
    [InlineData("Local-setup.md", "/Local setup")]
    [InlineData("Team/Set%2Dup-guide.md", "/Team/Set-up guide")]
    [InlineData("FAQ%3A0525.md", "/FAQ:0525")]
    public void Azure_wiki_file_names_become_page_paths(string file, string page) =>
        Assert.Equal(page, DocSource.WikiPath(file));

    [Fact]
    public void Only_the_affected_pages_of_a_large_wiki_are_chosen()
    {
        var pages = Enumerable.Range(0, 300)
            .Select(i => Page($"wiki:/Page {i}", $"Notes about team {i}. The service uses `SHARED_FLAG` and the usual booking process."))
            .Append(Page("wiki:/Local setup", "Set `DATABASE_URL` and `SHARED_FLAG` before starting."))
            .ToList();
        var index = new DocIndex(pages);
        var change = new FileChange { Path = "src/Db.cs" };
        change.Removed.Add("Get(\"DATABASE_URL\"); Get(\"SHARED_FLAG\");");
        change.Added.Add("Get(\"BOOKING_DB\"); Get(\"OTHER_FLAG\");");
        var facts = index.Touched(change);
        Assert.Equal(new Fact("env", "DATABASE_URL"), Assert.Single(facts)); // SHARED_FLAG is on every page
        var chosen = index.Select([new Decision(change, true, "") { Facts = facts }]);
        Assert.Equal("wiki:/Local setup", chosen[0].Id);
        Assert.True(chosen.Count <= 4);
    }

    [Fact]
    public void Documented_methods_are_matched_by_class_and_name()
    {
        var index = new DocIndex([Page("p", "Call `BookingService.Create`.")]);
        var change = new FileChange { Path = "src/BookingService.cs" };
        change.Removed.Add("public int Create(string room)");
        Assert.Single(index.Touched(change));
        Assert.Empty(index.Touched(new FileChange { Path = "src/Other.cs" }));
    }
}
