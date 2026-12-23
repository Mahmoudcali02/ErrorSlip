using System.Text.Json;
using System.Text.Json.Serialization;

namespace ErrorSlip.Core;

internal sealed class Finding
{
    /// <summary>"wrong" or "missing".</summary>
    public string Type { get; set; } = "";
    public string ReadmeText { get; set; } = "";
    public string Replacement { get; set; } = "";
    public string EvidenceFile { get; set; } = "";
    public string EvidenceLine { get; set; } = "";
    public string Reason { get; set; } = "";
    [JsonIgnore] public bool IsWrong => Type == "wrong";
}

internal sealed class FindingsReply
{
    public List<Finding> Findings { get; set; } = new();
}

internal sealed record Rejected(Finding Finding, string Why);

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}

/// <summary>Code, not the model, decides whether a finding is allowed through.</summary>
internal static class Verifier
{
    public static (List<Finding> Accepted, List<Rejected> Rejected) Check(
        IEnumerable<Finding> findings, string readme, IReadOnlyDictionary<string, FileChange> sent)
    {
        var accepted = new List<Finding>();
        var rejected = new List<Rejected>();
        var text = readme.Replace("\r\n", "\n");

        foreach (var f in findings)
        {
            var why = Why(f, text, sent, accepted);
            if (why is null) accepted.Add(f); else rejected.Add(new(f, why));
        }
        return (accepted, rejected);
    }

    private static string? Why(Finding f, string readme, IReadOnlyDictionary<string, FileChange> sent, List<Finding> accepted)
    {
        if (f.Type is not ("wrong" or "missing")) return "unknown finding type";
        if (!sent.TryGetValue(f.EvidenceFile, out var change)) return "the evidence file was not part of the change sent";
        var quote = f.EvidenceLine.Trim();
        if (quote.StartsWith('+') || quote.StartsWith('-')) quote = quote[1..].Trim();
        var renamed = change.Kind == ChangeKind.Renamed && quote == $"rename from {change.OldPath}";
        if (quote.Length == 0 || (!renamed && !change.ChangedLines.Any(l => Privacy.Redact(l).Text.Trim() == quote)))
            return "the quoted evidence line is not in the diff";
        if (f.Replacement.Trim().Length == 0 && f.Type == "missing") return "no suggested addition";

        if (f.Type == "wrong")
        {
            var old = f.ReadmeText.Replace("\r\n", "\n");
            if (old.Trim().Length == 0) return "no README text quoted";
            var first = readme.IndexOf(old, StringComparison.Ordinal);
            if (first < 0) return "the quoted text is not in the README";
            if (readme.IndexOf(old, first + 1, StringComparison.Ordinal) >= 0) return "the quoted text appears more than once";
            if (old == f.Replacement.Replace("\r\n", "\n")) return "the replacement is identical";
            if (accepted.Any(a => a.IsWrong && Overlaps(readme, a.ReadmeText, old))) return "overlaps another fix";
        }
        return null;
    }

    private static bool Overlaps(string readme, string a, string b)
    {
        var i = readme.IndexOf(a.Replace("\r\n", "\n"), StringComparison.Ordinal);
        var j = readme.IndexOf(b, StringComparison.Ordinal);
        return i < j + b.Length && j < i + a.Replace("\r\n", "\n").Length;
    }

    /// <summary>Applies the accepted "wrong" fixes, keeping the file's line endings.</summary>
    public static string Apply(string readme, IEnumerable<Finding> accepted)
    {
        var crlf = readme.Contains("\r\n", StringComparison.Ordinal);
        var text = readme.Replace("\r\n", "\n");
        foreach (var f in accepted.Where(f => f.IsWrong))
        {
            var old = f.ReadmeText.Replace("\r\n", "\n");
            var at = text.IndexOf(old, StringComparison.Ordinal);
            if (at >= 0) text = text[..at] + f.Replacement.Replace("\r\n", "\n") + text[(at + old.Length)..];
        }
        return crlf ? text.Replace("\n", "\r\n") : text;
    }
}
