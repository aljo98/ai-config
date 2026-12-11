using System.Diagnostics;
using System.Text.RegularExpressions;
using AiConfig.Core.Targets;
using AiConfig.Core.Text;

namespace AiConfig.Core.Library;

public enum InstallMode { Copy, Link }

/// <summary>
/// Spremembe skillov in agentov – vsaka kot FilePlan (predogled → varnostna kopija → zapis).
/// Brisanje je povratno: mapa gre v .zip, datoteka v kopijo; povezava (junction) se samo odstrani.
/// </summary>
public static partial class LibraryOps
{
    [GeneratedRegex(@"^name\s*:.*$", RegexOptions.Multiline)] private static partial Regex NameLineRe();

    private static ChangePreview Preview(string title, string path, string summary, string diff, List<string> warnings, bool changes = true) =>
        new(title, path, summary, diff, warnings, changes);

    private static void EnsureWritable(LibraryLocation loc)
    {
        if (!loc.Writable) throw new InvalidOperationException($"{loc.DisplayName} je knjižnica v repozitoriju (samo vir za namestitev).");
    }

    public static string TargetFile(LibraryLocation loc, string name) => loc.Layout == LibraryLayout.SkillFolders
        ? Path.Combine(loc.Path, name, "SKILL.md")
        : Path.Combine(loc.Path, name + ".md");

    // ---------------- Urejanje / nov ----------------

    public static FilePlan PlanEdit(LibraryItem item, string newText)
    {
        EnsureWritable(item.Location);
        if (item.IsLink)
            throw new InvalidOperationException($"'{item.Name}' je povezava na {item.LinkTarget} – uredi izvirnik (spremembe veljajo za vse povezave).");
        var old = File.ReadAllText(item.FilePath);
        var warnings = Issues(item.Location.Kind, newText, ExpectedName(item), item.Location.Role, item.Location.Tool);
        return new FilePlan(
            Preview(item.Location.DisplayName, item.FilePath, $"Uredi '{item.Name}'", LineDiff.Unified(old, newText), warnings, old != newText),
            backups =>
            {
                var backup = backups.Create(BackupId(item.Location), item.FilePath);
                ConfigWriter.AtomicWrite(item.FilePath, newText);
                return new WriteResult(item.FilePath, backup, false);
            });
    }

    public static FilePlan PlanCreate(LibraryLocation loc, string name, string text)
    {
        EnsureWritable(loc);
        CheckName(name);
        var file = TargetFile(loc, name);
        if (File.Exists(file) || Directory.Exists(Path.GetDirectoryName(file)!) && loc.Layout == LibraryLayout.SkillFolders)
            throw new InvalidOperationException($"'{name}' v {loc.DisplayName} že obstaja.");
        var warnings = Issues(loc.Kind, text, name, loc.Role, loc.Tool);
        warnings.Insert(0, $"Ustvari {file}");
        return new FilePlan(Preview(loc.DisplayName, file, $"Nov {(loc.Kind == LibraryKind.Skill ? "skill" : "agent")} '{name}'", LineDiff.Unified("", text), warnings),
            _ =>
            {
                ConfigWriter.AtomicWrite(file, text);
                return new WriteResult(file, null, false);
            });
    }

    // ---------------- Namestitev (kopija / povezava) ----------------

    public static FilePlan PlanInstall(LibraryItem source, LibraryLocation target, string name, InstallMode mode)
    {
        EnsureWritable(target);
        CheckName(name);
        if (source.Location.Kind != target.Kind) throw new InvalidOperationException("Skill in agent nista zamenljiva.");
        var file = TargetFile(target, name);
        var folder = target.Layout == LibraryLayout.SkillFolders ? Path.GetDirectoryName(file)! : null;
        if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(source.FilePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Vir in cilj sta ista datoteka.");

        var warnings = new List<string>();
        var exists = folder is not null ? Directory.Exists(folder) : File.Exists(file);

        if (mode == InstallMode.Link)
        {
            if (source.Folder is null || folder is null)
                throw new InvalidOperationException("Povezava je mogoča samo med mapami skillov (SKILL.md v mapi).");
            if (exists) throw new InvalidOperationException($"'{name}' v {target.DisplayName} že obstaja – najprej ga odstrani (povezava ne prepisuje).");
            var src = source.IsLink && source.LinkTarget is not null ? Path.GetFullPath(source.LinkTarget, Path.GetDirectoryName(source.Folder)!) : source.Folder;
            if (name != (source.Meta?.Get("name") ?? name))
                warnings.Add($"Frontmatter v izvirniku ima name '{source.Meta?.Get("name")}' – pri povezavi ga ne morem spremeniti; uporabi isto ime ali kopijo.");
            warnings.Add($"Junction {folder} → {src}. Spremembe izvirnika veljajo takoj; brisanje povezave izvirnika ne pobriše.");
            return new FilePlan(Preview(target.DisplayName, folder, $"Poveži '{source.Name}' → {target.DisplayName}", $"+ {folder}  →  {src}", warnings),
                _ =>
                {
                    CreateJunction(folder, src);
                    return new WriteResult(folder, null, false);
                });
        }

        var text = File.ReadAllText(source.FilePath);
        var newText = Adapt(text, source, name, target.Role, warnings);
        var oldText = File.Exists(file) ? File.ReadAllText(file) : "";
        if (exists) warnings.Insert(0, $"'{name}' v {target.DisplayName} že obstaja – bo zamenjan (prej se naredi varnostna kopija).");
        var extra = source.Folder is not null ? source.ExtraFiles : [];
        if (extra.Count > 0 && folder is null)
            warnings.Add($"Cilj je ena .md datoteka – {extra.Count} dodatnih datotek skilla ({string.Join(", ", extra.Take(5))}…) se ne kopira.");
        else if (extra.Count > 0)
            warnings.Add($"Kopira se tudi {extra.Count} dodatnih datotek: {string.Join(", ", extra.Take(8))}{(extra.Count > 8 ? " …" : "")}");
        warnings.AddRange(Issues(target.Kind, newText, name, target.Role, target.Tool));

        return new FilePlan(
            Preview(target.DisplayName, file, $"Kopiraj '{source.Name}' → {target.DisplayName}" + (name != source.Name ? $" kot '{name}'" : ""),
                LineDiff.Unified(oldText, newText), warnings),
            backups =>
            {
                string? backup = null;
                if (folder is not null)
                {
                    if (Directory.Exists(folder))
                    {
                        if (new DirectoryInfo(folder).LinkTarget is not null) Directory.Delete(folder, false); // samo povezava
                        else { backup = backups.CreateFolder(BackupId(target), folder); Directory.Delete(folder, true); }
                    }
                    if (source.Folder is not null)
                        foreach (var rel in source.ExtraFiles)
                        {
                            var dst = Path.Combine(folder, rel);
                            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                            File.Copy(Path.Combine(source.Folder, rel), dst, overwrite: true);
                        }
                }
                else if (File.Exists(file)) backup = backups.Create(BackupId(target), file);
                ConfigWriter.AtomicWrite(file, newText);
                return new WriteResult(file, backup, false);
            });
    }

    /// <summary>Prilagodi besedilo cilju: ime v frontmatterju, frontmatter za .md brez njega.</summary>
    private static string Adapt(string text, LibraryItem source, string name, LocationRole role, List<string> warnings)
    {
        var fm = Frontmatter.Parse(text);
        if (!fm.Present)
        {
            var desc = fm.Body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'))
                       ?? $"Skill {name} (uvožen iz {source.Location.DisplayName}).";
            warnings.Add("Izvirnik nima frontmatterja – dodan je name in description iz prve vrstice besedila; preveri opis.");
            return Frontmatter.Build([("name", name), ("description", desc)], fm.Body);
        }
        if (fm.Get("name") != name)
        {
            warnings.Add($"name v frontmatterju: '{fm.Get("name")}' → '{name}'.");
            var norm = text.Replace("\r\n", "\n");
            var end = norm.IndexOf("\n---", 4, StringComparison.Ordinal);
            var head = norm[..end];
            head = NameLineRe().IsMatch(head) ? NameLineRe().Replace(head, "name: " + Frontmatter.Quote(name), 1) : head.Replace("---\n", "---\nname: " + Frontmatter.Quote(name) + "\n");
            return head + norm[end..];
        }
        return text;
    }

    // ---------------- Odstranitev ----------------

    public static FilePlan PlanRemove(LibraryItem item)
    {
        EnsureWritable(item.Location);
        var path = item.Folder ?? item.FilePath;
        var warnings = new List<string>();
        if (item.IsLink) warnings.Add($"Odstrani se samo povezava; izvirnik {item.LinkTarget} ostane.");
        else warnings.Add("Pred odstranitvijo se naredi varnostna kopija (obnova v »Varnostne kopije…« v zavihku MCP).");
        var diff = LineDiff.Unified(File.ReadAllText(item.FilePath), "");
        return new FilePlan(Preview(item.Location.DisplayName, path, $"Odstrani '{item.Name}'", diff, warnings),
            backups =>
            {
                string? backup = null;
                if (item.Folder is not null)
                {
                    if (item.IsLink) Directory.Delete(item.Folder, false);
                    else { backup = backups.CreateFolder(BackupId(item.Location), item.Folder); Directory.Delete(item.Folder, true); }
                }
                else { backup = backups.Create(BackupId(item.Location), item.FilePath); File.Delete(item.FilePath); }
                return new WriteResult(path, backup, false);
            });
    }

    // ---------------- Pomožno ----------------

    private static string ExpectedName(LibraryItem item) =>
        item.Folder is not null ? Path.GetFileName(item.Folder) : Path.GetFileNameWithoutExtension(item.FilePath);

    private static List<string> Issues(LibraryKind kind, string text, string expected, LocationRole role, string tool) =>
        LibraryCatalog.Validate(kind, text, expected, role: role, tool: tool).Select(i => "Preverjanje: " + i).ToList();

    private static string BackupId(LibraryLocation loc) => $"{(loc.Kind == LibraryKind.Skill ? "skills" : "agents")}-{loc.Id}";

    private static void CheckName(string name)
    {
        if (!Regex.IsMatch(name, "^[a-z0-9][a-z0-9-]{0,63}$"))
            throw new InvalidOperationException($"Ime '{name}': samo male črke, številke in '-' (do 64 znakov).");
    }

    /// <summary>Directory junction (mklink /J) – ne potrebuje admin pravic ali Developer Mode.</summary>
    public static void CreateJunction(string link, string target)
    {
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var psi = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        if (p.ExitCode != 0 || !Directory.Exists(link)) throw new IOException("mklink /J ni uspel: " + err.Trim());
    }
}
