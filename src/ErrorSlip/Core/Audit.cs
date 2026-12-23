using System.Text.Json;
using ErrorSlip.Ai;

namespace ErrorSlip.Core;

/// <summary>One line per run: what was sent, to where, and what it cost. No file contents.</summary>
internal static class Audit
{
    public static void Write(string path, Settings s, Analysis a, string provider, string model, string? error, DateTime utcNow)
    {
        var entry = new
        {
            timeUtc = utcNow.ToString("O"),
            baseRef = s.Base,
            headRef = s.Head,
            provider,
            model,
            filesSent = a.FilesSent,
            charactersSent = a.FilesSent.Count == 0 ? 0 : a.PromptCharacters,
            redactions = a.Redactions,
            inputTokens = a.Reply?.InputTokens,
            outputTokens = a.Reply?.OutputTokens,
            estimatedUsd = a.Reply is null ? 0 : Math.Round(Cost.Of(model, a.Reply.InputTokens, a.Reply.OutputTokens), 4),
            findings = a.Findings.Count,
            rejected = a.Rejected.Count,
            error,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.AppendAllText(path, JsonSerializer.Serialize(entry, Json.Options) + "\n");
    }
}
