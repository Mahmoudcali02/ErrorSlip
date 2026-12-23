using System.Text.Json;
using System.Text.Json.Serialization;

namespace ErrorSlip.Core;

internal sealed class Finding
{
    /// <summary>"wrong" or "missing".</summary>
    public string Type { get; set; } = "";
    /// <summary>Id of the documentation page.</summary>
    public string Page { get; set; } = "";
    public string DocText { get; set; } = "";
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
        IEnumerable<Finding> findings, IReadOnlyDictionary<string, DocPage> pages, IReadOnlyDictionary<string, FileChange> sent)
    {
        var accepted = new List<Finding>();
        var rejected = new List<Rejected>();
        foreach (var f in findings)
        {
            var why = Why(f, pages, sent, accepted);
            if (why is null) accepted.Add(f); else rejected.Add(new(f, why));
        }
        return (accepted, rejected);
    }

    private static string? Why(Finding f, IReadOnlyDictionary<string, DocPage> pages, IReadOnlyDictionary<string, FileChange> sent, List<Finding> accepted)
    {
        if (f.Type is not ("wrong" or "missing")) return "unknown finding type";
        if (!pages.TryGetValue(f.Page, out var page)) return "the page was not one of those sent";
        var text = page.Text.Replace("\r\n", "\n");
        if (!sent.TryGetValue(f.EvidenceFile, out var change)) return "the evidence file was not one of those sent";
        var quote = f.EvidenceLine.Trim();
        if (quote.StartsWith('+') || quote.StartsWith('-')) quote = quote[1..].Trim();
        var renamed = change.Kind == ChangeKind.Renamed && quote == $"rename from {change.OldPath}";
        if (quote.Length == 0 || (!renamed && !change.ChangedLines.Any(l => Privacy.Redact(l).Text.Trim() == quote)))
            return "the quoted evidence line is not in the code";
        if (f.Replacement.Trim().Length == 0 && f.Type == "missing") return "no suggested addition";

        if (f.Type == "wrong")
        {
            var old = f.DocText.Replace("\r\n", "\n");
            if (old.Trim().Length == 0) return "no page text quoted";
            var first = text.IndexOf(old, StringComparison.Ordinal);
            if (first < 0) return "the quoted text is not on the page";
            if (text.IndexOf(old, first + 1, StringComparison.Ordinal) >= 0) return "the quoted text appears more than once";
            if (old == f.Replacement.Replace("\r\n", "\n")) return "the replacement is identical";
            if (accepted.Any(a => a.IsWrong && a.Page == f.Page && Overlaps(text, a.DocText, old))) return "overlaps another fix";
        }
        return null;
    }

    private static bool Overlaps(string text, string a, string b)
    {
        var i = text.IndexOf(a.Replace("\r\n", "\n"), StringComparison.Ordinal);
        var j = text.IndexOf(b, StringComparison.Ordinal);
        return i < j + b.Length && j < i + a.Replace("\r\n", "\n").Length;
    }

    public static bool AppearsOnce(string page, string quote)
    {
        page = page.Replace("\r\n", "\n");
        quote = quote.Replace("\r\n", "\n");
        var first = quote.Length == 0 ? -1 : page.IndexOf(quote, StringComparison.Ordinal);
        return first >= 0 && page.IndexOf(quote, first + 1, StringComparison.Ordinal) < 0;
    }

    /// <summary>Applies the accepted "wrong" fixes, keeping the page's line endings.</summary>
    public static string Apply(string page, IEnumerable<Finding> accepted)
    {
        var crlf = page.Contains("\r\n", StringComparison.Ordinal);
        var text = page.Replace("\r\n", "\n");
        foreach (var f in accepted.Where(f => f.IsWrong))
        {
            var old = f.DocText.Replace("\r\n", "\n");
            var at = text.IndexOf(old, StringComparison.Ordinal);
            if (at >= 0) text = text[..at] + f.Replacement.Replace("\r\n", "\n") + text[(at + old.Length)..];
        }
        return crlf ? text.Replace("\n", "\r\n") : text;
    }
}
