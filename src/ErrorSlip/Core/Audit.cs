using System.Text.Json;
using ErrorSlip.Ai;

namespace ErrorSlip.Core;

/// <summary>One line per run: what was sent, to where, and what it cost. No contents.</summary>
internal static class Audit
{
    public static void Write(string path, string command, string commit, string provider, AiSession ai, int findings, int rejected, string? error)
    {
        var entry = new
        {
            timeUtc = DateTime.UtcNow.ToString("O"),
            command,
            commit,
            provider,
            model = ai.Model,
            calls = ai.Calls,
            filesSent = ai.FilesSent.Distinct(),
            pagesSent = ai.PagesSent,
            charactersSent = ai.Characters,
            redactions = ai.Redactions,
            inputTokens = ai.InputTokens,
            outputTokens = ai.OutputTokens,
            estimatedUsd = Math.Round(ai.Spent, 4),
            findings,
            rejected,
            error,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.AppendAllText(path, JsonSerializer.Serialize(entry, Json.Options) + "\n");
    }
}
