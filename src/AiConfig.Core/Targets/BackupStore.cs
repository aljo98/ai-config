using System.Text.Json;

namespace AiConfig.Core.Targets;

public sealed record BackupEntry(DateTime Time, string TargetId, string OriginalPath, string BackupPath);

/// <summary>
/// Varnostne kopije pred vsakim zapisom: &lt;root&gt;/&lt;cilj&gt;/&lt;čas&gt;__&lt;ime&gt;, indeks v index.jsonl.
/// Kopije lahko vsebujejo skrivnosti – zato samo v %LOCALAPPDATA% uporabnika, nikoli v repo.
/// </summary>
public sealed class BackupStore(string root, int keepPerFile = 30)
{
    public string Root { get; } = root;
    private string IndexPath => Path.Combine(Root, "index.jsonl");

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiConfig", "backups");

    public string Create(string targetId, string originalPath)
    {
        var now = DateTime.Now;
        var dir = Path.Combine(Root, Safe(targetId));
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, $"{now:yyyyMMdd-HHmmss-fff}__{Path.GetFileName(originalPath)}");
        for (var n = 2; File.Exists(dest); n++) // več kopij v isti milisekundi
            dest = Path.Combine(dir, $"{now:yyyyMMdd-HHmmss-fff}-{n}__{Path.GetFileName(originalPath)}");
        File.Copy(originalPath, dest, overwrite: false);
        File.AppendAllText(IndexPath, JsonSerializer.Serialize(new BackupEntry(now, targetId, Path.GetFullPath(originalPath), dest)) + "\n");
        Prune(originalPath);
        return dest;
    }

    /// <summary>Kopija cele mape kot .zip (pred brisanjem ali prepisom skilla).</summary>
    public string CreateFolder(string targetId, string folder)
    {
        var now = DateTime.Now;
        var dir = Path.Combine(Root, Safe(targetId));
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var dest = Path.Combine(dir, $"{now:yyyyMMdd-HHmmss-fff}__{name}.zip");
        for (var n = 2; File.Exists(dest); n++)
            dest = Path.Combine(dir, $"{now:yyyyMMdd-HHmmss-fff}-{n}__{name}.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(folder, dest);
        File.AppendAllText(IndexPath, JsonSerializer.Serialize(new BackupEntry(now, targetId, Path.GetFullPath(folder), dest)) + "\n");
        return dest;
    }

    public IReadOnlyList<BackupEntry> List()
    {
        if (!File.Exists(IndexPath)) return [];
        var res = new List<BackupEntry>();
        foreach (var line in File.ReadAllLines(IndexPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<BackupEntry>(line) is { } e && File.Exists(e.BackupPath)) res.Add(e);
            }
            catch (JsonException) { /* poškodovana vrstica – preskoči */ }
        }
        return res.OrderByDescending(e => e.Time).ToList();
    }

    /// <summary>Obnovi kopijo; trenutno stanje se prej shrani kot nova kopija (obnova je povratna).</summary>
    public string? Restore(BackupEntry entry)
    {
        if (entry.BackupPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // Mapa (skill): trenutno stanje najprej v novo kopijo, nato zamenjava.
            string? prev = null;
            if (Directory.Exists(entry.OriginalPath))
            {
                if (new DirectoryInfo(entry.OriginalPath).LinkTarget is not null) Directory.Delete(entry.OriginalPath, false);
                else { prev = CreateFolder(entry.TargetId, entry.OriginalPath); Directory.Delete(entry.OriginalPath, true); }
            }
            System.IO.Compression.ZipFile.ExtractToDirectory(entry.BackupPath, entry.OriginalPath);
            return prev;
        }
        // Vsebino preberi pred novo kopijo – prune bi lahko izbrisal prav to kopijo.
        var content = File.ReadAllText(entry.BackupPath);
        var before = File.Exists(entry.OriginalPath) ? Create(entry.TargetId, entry.OriginalPath) : null;
        ConfigWriter.AtomicWrite(entry.OriginalPath, content);
        return before;
    }

    private void Prune(string originalPath)
    {
        var full = Path.GetFullPath(originalPath);
        var all = List();
        var old = all.Where(e => string.Equals(e.OriginalPath, full, StringComparison.OrdinalIgnoreCase)).Skip(keepPerFile).ToList();
        if (old.Count == 0) return;
        foreach (var e in old)
            try { File.Delete(e.BackupPath); } catch (IOException) { }
        var keep = all.Except(old).OrderBy(e => e.Time).Select(e => JsonSerializer.Serialize(e));
        File.WriteAllLines(IndexPath, keep);
    }

    private static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
