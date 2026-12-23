using System.Text.Json;

namespace ErrorSlip.Core;

/// <summary>Wiki corrections waiting for a person to approve them.</summary>
internal sealed class Plan
{
    public string Wiki { get; set; } = "";
    public List<PlannedFix> Fixes { get; set; } = new();

    public static Plan? From(string? wiki, IEnumerable<Finding> findings, IEnumerable<DocPage> pages)
    {
        if (wiki is null) return null;
        var paths = pages.Where(p => p.WikiPath is not null).ToDictionary(p => p.Id, p => p.WikiPath!);
        var fixes = findings.Where(f => f.IsWrong && paths.ContainsKey(f.Page))
            .Select(f => new PlannedFix { Path = paths[f.Page], OldText = f.DocText, NewText = f.Replacement, Reason = f.Reason }).ToList();
        return fixes.Count == 0 ? null : new Plan { Wiki = wiki, Fixes = fixes };
    }

    public static Plan Load(string path)
    {
        if (!File.Exists(path)) throw new ErrorSlipException($"{path} was not found.");
        try { return JsonSerializer.Deserialize<Plan>(File.ReadAllText(path), Json.Options) ?? throw new JsonException("empty"); }
        catch (JsonException ex) { throw new ErrorSlipException($"{path} is not a valid plan ({ex.Message})."); }
    }

    public void Save(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
}

internal sealed class PlannedFix
{
    public string Path { get; set; } = "";
    public string OldText { get; set; } = "";
    public string NewText { get; set; } = "";
    public string Reason { get; set; } = "";
}
