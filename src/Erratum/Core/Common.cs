using System.Diagnostics;
using System.Text;

namespace Erratum.Core;

/// <summary>An expected failure with a message that is safe to show.</summary>
internal sealed class ErratumException(string message) : Exception(message);

internal static class Git
{
    public static string Run(string repo, params string[] args) =>
        TryRun(repo, out var output, out var error, args)
            ? output
            : throw new ErratumException($"git {args[0]} failed: {error.Trim()}");

    public static bool TryRun(string repo, out string output, out string error, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=off");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new ErratumException("could not start git");
        var err = p.StandardError.ReadToEndAsync();
        output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        error = err.Result;
        return p.ExitCode == 0;
    }

    /// <summary>The file's text at a commit, or null when it does not exist there.</summary>
    public static string? Show(string repo, string commit, string path) =>
        TryRun(repo, out var text, out _, "show", $"{commit}:{path}") ? text : null;

    /// <summary>Resolves a ref to a commit id. Refs beginning with '-' are rejected so they cannot act as options.</summary>
    public static string Resolve(string repo, string reference)
    {
        if (reference.StartsWith('-')) throw new ErratumException($"'{reference}' is not a valid ref.");
        return TryRun(repo, out var sha, out _, "rev-parse", "--verify", "--quiet", reference + "^{commit}")
            ? sha.Trim()
            : throw new ErratumException($"commit '{reference}' was not found. In CI, fetch full history (fetch-depth: 0).");
    }
}
