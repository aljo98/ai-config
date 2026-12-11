using AiConfig.Core.Targets;

namespace AiConfig.Core.Mcp;

public sealed record McpOccurrence(IConfigTarget Target, McpServerDef Def);

/// <summary>En strežnik (po imenu) in vsi cilji, kjer je definiran.</summary>
public sealed record McpInventoryItem(string Name, IReadOnlyList<McpOccurrence> Occurrences)
{
    /// <summary>Isto ime, različna definicija med cilji.</summary>
    public bool Differs => Occurrences.Skip(1).Any(o => McpDiff.ChangedFields(Occurrences[0].Def, o.Def).Count > 0);
    public string Where => string.Join(", ", Occurrences.Select(o => o.Target.DisplayName));
}

public static class McpInventory
{
    public static IReadOnlyList<McpInventoryItem> Build(IEnumerable<(IConfigTarget Target, ConfigSnapshot Snapshot)> loaded) =>
        loaded.SelectMany(x => x.Snapshot.Servers.Select(s => new McpOccurrence(x.Target, s)))
              .GroupBy(o => o.Def.Name, StringComparer.Ordinal)
              .Select(g => new McpInventoryItem(g.Key, g.ToList()))
              .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
              .ToList();
}
