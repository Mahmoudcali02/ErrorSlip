using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

internal enum ChangeKind { Modified, Added, Deleted, Renamed }

internal sealed class FileChange
{
    public required string Path { get; set; }
    public string? OldPath { get; set; }
    public ChangeKind Kind { get; set; }
    public bool Binary { get; set; }

    /// <summary>The hunk text exactly as git printed it.</summary>
    public string Patch { get; set; } = "";
    public List<string> Added { get; } = new();
    public List<string> Removed { get; } = new();
    public IEnumerable<string> ChangedLines => Removed.Concat(Added);
}

internal static partial class DiffParser
{
    [GeneratedRegex("^diff --git a/(.*) b/(.*)$")]
    private static partial Regex Header();

    public static List<FileChange> Parse(string diff)
    {
        var files = new List<FileChange>();
        FileChange? current = null;
        var patch = new System.Text.StringBuilder();
        var inHunk = false;

        void Finish()
        {
            if (current is null) return;
            current.Patch = patch.ToString();
            files.Add(current);
            patch.Clear();
        }

        foreach (var line in diff.Replace("\r\n", "\n").Split('\n'))
        {
            var header = Header().Match(line);
            if (header.Success)
            {
                Finish();
                current = new FileChange { Path = header.Groups[2].Value };
                inHunk = false;
                continue;
            }
            if (current is null) continue;

            if (line.StartsWith("@@", StringComparison.Ordinal)) inHunk = true;
            if (!inHunk)
            {
                if (line.StartsWith("new file", StringComparison.Ordinal)) current.Kind = ChangeKind.Added;
                else if (line.StartsWith("deleted file", StringComparison.Ordinal)) current.Kind = ChangeKind.Deleted;
                else if (line.StartsWith("rename from ", StringComparison.Ordinal))
                {
                    current.Kind = ChangeKind.Renamed;
                    current.OldPath = line["rename from ".Length..];
                }
                else if (line.StartsWith("Binary files", StringComparison.Ordinal)) current.Binary = true;
                continue;
            }

            patch.Append(line).Append('\n');
            if (line.StartsWith('+')) current.Added.Add(line[1..]);
            else if (line.StartsWith('-')) current.Removed.Add(line[1..]);
        }
        Finish();
        return files;
    }

    public static List<FileChange> Between(string repo, string baseCommit, string headCommit) =>
        Parse(Git.Run(repo, "diff", "--no-color", "--no-ext-diff", "--no-textconv", "-M",
            "--src-prefix=a/", "--dst-prefix=b/", $"{baseCommit}...{headCommit}", "--"));
}
