using System.Text.RegularExpressions;

namespace ErrorSlip.Core;

/// <summary>Stops secrets and excluded files from leaving the machine.</summary>
internal static partial class Privacy
{
    private static readonly string[] AlwaysExcluded =
        [".env", "*.pem", "*.pfx", "*.p12", "*.key", "*.keystore", "secrets.json", "id_rsa*", "id_ed25519*", ".npmrc", "*.tfstate*", "*.tfvars"];

    public static bool IsExcluded(string path, IEnumerable<string> extra)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return AlwaysExcluded.Concat(extra).Any(glob => Glob(glob).IsMatch(glob.Contains('/') ? path : name));
    }

    private static Regex Glob(string glob) => new(
        "^" + Regex.Escape(glob).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*").Replace(@"\?", "[^/]") + "$",
        RegexOptions.IgnoreCase);

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|\z)")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b|\bgh[pousr]_[A-Za-z0-9]{20,}\b|\bgithub_pat_\w{20,}\b|\bsk-[A-Za-z0-9_-]{20,}\b|\bxox[abprs]-[A-Za-z0-9-]{10,}\b|\beyJ[\w-]{8,}\.[\w-]{8,}\.[\w-]{5,}\b|\bAIza[\w-]{30,}\b")]
    private static partial Regex Token();

    // name = "value" / name: value / Password=value; where the name says it is a secret.
    [GeneratedRegex(@"(?<name>(password|passwd|pwd|secret|api[_-]?key|access[_-]?key|account[_-]?key|token|client[_-]?secret|connectionstring)[""']?\s*(?<sep>[:=])\s*)(?<value>""[^""\n]{4,}""|'[^'\n]{4,}'|[^\s;,""'(){}<>$]{8,})", RegexOptions.IgnoreCase)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"(?<=://[^/\s:@]+:)[^/\s@]+(?=@)")]
    private static partial Regex UrlPassword();

    public static (string Text, int Count) Redact(string text)
    {
        var count = 0;
        string Hit(Match _) { count++; return "[REDACTED]"; }
        text = PrivateKey().Replace(text, Hit);
        text = Token().Replace(text, Hit);
        text = UrlPassword().Replace(text, Hit);
        text = Assignment().Replace(text, m =>
        {
            var value = m.Groups["value"].Value;
            // Leave type names and method calls alone: only quoted text, or bare text in config style, is a secret.
            var quoted = value[0] is '"' or '\'';
            if (value.Contains("[REDACTED]", StringComparison.Ordinal)) return m.Value;
            if (!quoted && (m.Value.Contains(": string", StringComparison.Ordinal) || value.Contains('.'))) return m.Value;
            count++;
            return m.Groups["name"].Value + "\"[REDACTED]\"";
        });
        return (text, count);
    }
}
