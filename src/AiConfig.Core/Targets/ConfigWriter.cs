using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AiConfig.Core.Mcp;
using AiConfig.Core.Text;

namespace AiConfig.Core.Targets;

/// <summary>Sprememba ene sekcije strežnikov.</summary>
public abstract record McpEdit(string Name)
{
    public sealed record Upsert(string Name, JsonObject Entry) : McpEdit(Name);
    public sealed record Remove(string Name) : McpEdit(Name);
}

/// <summary>Predlog zapisa: kaj se bo zgodilo, preden se karkoli zapiše.</summary>
public sealed record WritePlan(
    JsonSectionTarget Target,
    IReadOnlyList<McpEdit> Edits,
    string? BaseHash,
    string NewText,
    string MaskedDiff,
    McpDiff Diff,
    IReadOnlyList<string> Warnings)
{
    public bool HasChanges => Diff.HasChanges;
}

public sealed record WriteResult(string FilePath, string? BackupPath, bool Merged);

/// <summary>
/// Zapis sekcije MCP strežnikov: vse ostalo v datoteki ostane, kot je. Pred zapisom varnostna kopija,
/// zapis atomaren (temp + replace). Če se je datoteka med predogledom in zapisom spremenila
/// (npr. Claude Code piše ~/.claude.json), se spremembe ponovno uveljavijo na sveži vsebini.
/// </summary>
public static class ConfigWriter
{
    private static readonly object Gate = new();

    public static string? HashOf(string path) =>
        File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;

    public static WritePlan Plan(JsonSectionTarget target, IReadOnlyList<McpEdit> edits)
    {
        var path = target.FilePath;
        var exists = File.Exists(path);
        var text = exists ? File.ReadAllText(path) : null;
        var root = JsonFile.Parse(text ?? "");

        var beforeSec = target.SectionOf(root);
        var before = JsonFile.Servers(beforeSec);
        var beforeMasked = SecretMask.MaskedSection(beforeSec);

        Apply(target, root, edits);
        var afterSec = target.SectionOf(root) ?? target.EnsureSectionOf(root);
        var after = JsonFile.Servers(afterSec);
        var newText = JsonFile.Serialize(root, text);

        var warnings = new List<string>();
        if (!exists) warnings.Add($"Datoteka še ne obstaja in bo ustvarjena: {path}");
        if (text is not null && JsonFile.HasJsoncExtras(text))
            warnings.Add("Datoteka vsebuje komentarje ali odvečne vejice – ob zapisu bodo odstranjeni (kopija ostane v varnostni kopiji).");
        if (target.IsRepoShared)
            foreach (var s in after)
                foreach (var f in SecretScanner.Plaintext(s))
                    warnings.Add($"'{s.Name}': {f} je odprto besedilo v deljeni datoteki (repo) – uporabi »Premakni skrivnosti«.");
        if (target.AfterWriteHint is { } hint) warnings.Add(hint);

        return new WritePlan(
            target, edits, exists ? HashOf(path) : null, newText,
            LineDiff.Unified(beforeMasked, SecretMask.MaskedSection(afterSec)),
            McpDiff.Compare(before, after), warnings);
    }

    public static WriteResult Commit(WritePlan plan, BackupStore backups)
    {
        lock (Gate)
        {
            var path = plan.Target.FilePath;
            var current = HashOf(path);
            var text = plan.NewText;
            var merged = false;
            if (current != plan.BaseHash)
            {
                // Datoteka se je vmes spremenila: iste spremembe sekcije na sveži vsebini.
                text = Plan(plan.Target, plan.Edits).NewText;
                merged = true;
            }

            var backup = File.Exists(path) ? backups.Create(plan.Target.Id, path) : null;
            AtomicWrite(path, text);
            return new WriteResult(path, backup, merged);
        }
    }

    internal static void Apply(JsonSectionTarget target, JsonObject root, IEnumerable<McpEdit> edits)
    {
        foreach (var e in edits)
        {
            switch (e)
            {
                case McpEdit.Upsert u:
                    // Indeksni zapis obdrži položaj obstoječega ključa; nov ključ gre na konec.
                    var sec = target.EnsureSectionOf(root);
                    var entry = (JsonObject)u.Entry.DeepClone();
                    if (sec[u.Name] is null) target.CompleteNewEntry(entry);
                    sec[u.Name] = entry;
                    break;
                case McpEdit.Remove r:
                    target.SectionOf(root)?.Remove(r.Name);
                    break;
            }
        }
    }

    public static void AtomicWrite(string path, string text)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.aicfg-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        try
        {
            if (File.Exists(path)) File.Replace(tmp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}

/// <summary>Iskanje skrivnosti v odprtem besedilu (env/headers/args).</summary>
public static class SecretScanner
{
    public static IEnumerable<string> Plaintext(McpServerDef d)
    {
        foreach (var (k, v) in d.Env)
            if (SecretMask.IsSensitiveName(k) && !string.IsNullOrEmpty(v) && !SecretMask.ContainsPlaceholder(v)) yield return $"env.{k}";
        foreach (var (k, v) in d.Headers)
            if (SecretMask.IsSensitiveName(k) && !string.IsNullOrEmpty(v) && !SecretMask.ContainsPlaceholder(v)) yield return $"headers.{k}";
        var masked = SecretMask.Args(d.Args);
        for (var i = 0; i < d.Args.Count; i++)
            if (masked[i] != d.Args[i]) yield return $"args[{i}]";
    }
}
