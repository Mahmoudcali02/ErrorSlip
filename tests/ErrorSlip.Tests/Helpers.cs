using ErrorSlip.Ai;
using ErrorSlip.Core;
using ErrorSlip.DevOps;

namespace ErrorSlip.Tests;

internal sealed class TempRepo : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("errorslip-test-").FullName;

    public TempRepo() => Git.Run(Dir, "init", "-q", "-b", "main");

    public void Write(string path, string text)
    {
        var full = Path.Combine(Dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    public string Commit()
    {
        Git.Run(Dir, "add", "-A");
        Git.Run(Dir, "-c", "user.name=t", "-c", "user.email=t@localhost", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", "c");
        return Git.Resolve(Dir, "HEAD");
    }

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(Dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(Dir, true);
    }
}

internal sealed class FakeAi(string json) : IAiClient
{
    public List<string> Prompts { get; } = new();
    public Exception? Fail { get; init; }

    public Task<AiReply> AnalyseAsync(string system, string user, CancellationToken ct)
    {
        Prompts.Add(user);
        return Fail is null ? Task.FromResult(new AiReply(json, 1000, 100, "claude-opus-5-6")) : Task.FromException<AiReply>(Fail);
    }
}

internal sealed class FakePlatform : IPlatform
{
    public List<string> Comments { get; } = new();
    public Dictionary<string, WikiPage> Wiki { get; } = new();

    public Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct)
    {
        if (createIfMissing) Comments.Add(markdown);
        return Task.CompletedTask;
    }

    public Task<List<DocPage>> LoadWikiAsync(string wiki, string folder, IReadOnlyList<string> exclude, CancellationToken ct) =>
        Task.FromResult(Wiki.Select(p => new DocPage("wiki:" + p.Key, p.Key.TrimStart('/'), "https://wiki" + p.Key, p.Value.Text, p.Key)).ToList());

    public Task<WikiPage> GetPageAsync(string wiki, string path, CancellationToken ct) => Task.FromResult(Wiki[path]);

    public Task SavePageAsync(string wiki, string path, WikiPage page, string comment, CancellationToken ct)
    {
        Wiki[path] = page;
        return Task.CompletedTask;
    }
}
