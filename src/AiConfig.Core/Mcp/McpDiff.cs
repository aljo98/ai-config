namespace AiConfig.Core.Mcp;

public enum DiffKind { Same, Added, Removed, Changed }

public sealed record McpDiffEntry(string Name, DiffKind Kind, IReadOnlyList<string> ChangedFields);

/// <summary>Primerjava dveh seznamov strežnikov po imenu in normaliziranih poljih.</summary>
public sealed record McpDiff(IReadOnlyList<McpDiffEntry> Entries)
{
    public bool HasChanges => Entries.Any(e => e.Kind != DiffKind.Same);

    public static McpDiff Compare(IReadOnlyList<McpServerDef> left, IReadOnlyList<McpServerDef> right)
    {
        var l = left.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var r = right.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var entries = new List<McpDiffEntry>();

        foreach (var name in l.Keys.Union(r.Keys).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (!r.TryGetValue(name, out var b)) { entries.Add(new(name, DiffKind.Removed, [])); continue; }
            if (!l.TryGetValue(name, out var a)) { entries.Add(new(name, DiffKind.Added, [])); continue; }
            var fields = ChangedFields(a, b);
            entries.Add(new(name, fields.Count == 0 ? DiffKind.Same : DiffKind.Changed, fields));
        }
        return new McpDiff(entries);
    }

    /// <summary>Imena polj, ki se razlikujejo (env/headers po ključu, npr. "env.API_KEY").</summary>
    public static List<string> ChangedFields(McpServerDef a, McpServerDef b)
    {
        var f = new List<string>();
        if (a.Transport != b.Transport) f.Add("transport");
        if (!string.Equals(a.Command, b.Command, StringComparison.Ordinal)) f.Add("command");
        if (!a.Args.SequenceEqual(b.Args, StringComparer.Ordinal)) f.Add("args");
        if (!string.Equals(a.Url, b.Url, StringComparison.Ordinal)) f.Add("url");
        f.AddRange(DictDiff("env", a.Env, b.Env));
        f.AddRange(DictDiff("headers", a.Headers, b.Headers));
        return f;
    }

    private static IEnumerable<string> DictDiff(string prefix, IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Keys.Union(b.Keys)
         .Where(k => !a.TryGetValue(k, out var x) || !b.TryGetValue(k, out var y) || x != y)
         .OrderBy(k => k, StringComparer.Ordinal)
         .Select(k => $"{prefix}.{k}");
}
