using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AiConfig.Core.Library;

public enum LibraryKind { Skill, Agent }

/// <summary>Oblika zapisa: mapa na skill z SKILL.md, ali ena .md datoteka na element.</summary>
public enum LibraryLayout { SkillFolders, FlatMarkdown }

public enum LocationRole { Global, Local, Library }

/// <summary>Orodje, ki bere mapo (določa pravila preverjanja: model agenta, obveznost imena).</summary>
public static class LibraryTools
{
    public const string Claude = "claude";
    public const string Antigravity = "antigravity";
    public const string Grok = "grok";
}

/// <summary>Mapa s skilli ali agenti.</summary>
public sealed record LibraryLocation(string Id, string DisplayName, LibraryKind Kind, LibraryLayout Layout, LocationRole Role, string Path,
    string Tool = LibraryTools.Claude)
{
    /// <summary>Knjižnice v repozitoriju so samo vir za namestitev.</summary>
    public bool Writable => Role != LocationRole.Library;
    public bool Exists => Directory.Exists(Path);
    public string RoleText => Role switch
    {
        LocationRole.Global => "globalno",
        LocationRole.Local => "lokalno",
        _ => "knjižnica",
    };
    public override string ToString() => $"{DisplayName} – {Path}";
}

/// <summary>En skill ali agent na disku.</summary>
public sealed record LibraryItem
{
    public required LibraryLocation Location { get; init; }
    /// <summary>Ime po frontmatterju, sicer po mapi/datoteki.</summary>
    public required string Name { get; init; }
    public required string FilePath { get; init; }
    /// <summary>Mapa skilla (SkillFolders) ali null.</summary>
    public string? Folder { get; init; }
    public string Description { get; init; } = "";
    public bool IsLink { get; init; }
    public string? LinkTarget { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = [];
    public IReadOnlyList<string> ExtraFiles { get; init; } = [];
    public string Hash { get; init; } = "";
    public Frontmatter? Meta { get; init; }
}

public static partial class LibraryCatalog
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")] private static partial Regex NameRe();

    public static readonly IReadOnlyList<string> AgentModels = ["inherit", "sonnet", "opus", "haiku", "fable"];
    /// <summary>Antigravity subagenti: model je inherit | flash | pro.</summary>
    public static readonly IReadOnlyList<string> AntigravityAgentModels = ["inherit", "flash", "pro"];

    public static string UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static IReadOnlyList<LibraryLocation> Locations(LibraryKind kind, string? projectDir, string? home = null)
    {
        home ??= UserHome;
        var list = new List<LibraryLocation>();
        var isSkill = kind == LibraryKind.Skill;
        var layout = isSkill ? LibraryLayout.SkillFolders : LibraryLayout.FlatMarkdown;
        var sub = isSkill ? "skills" : "agents";
        string P(params string[] parts) => System.IO.Path.Combine(parts);

        list.Add(new("global", "Claude Code (globalno)", kind, layout, LocationRole.Global, P(home, ".claude", sub)));
        if (projectDir is not null)
            list.Add(new("local", "Claude Code (lokalno)", kind, layout, LocationRole.Local, P(projectDir, ".claude", sub)));
        if (isSkill && projectDir is not null)
        {
            list.Add(new("lib-skills", "Repo: skills/", kind, LibraryLayout.SkillFolders, LocationRole.Library, P(projectDir, "skills")));
            list.Add(new("lib-ai-system", "Repo: ai-system/skills/", kind, LibraryLayout.FlatMarkdown, LocationRole.Library, P(projectDir, "ai-system", "skills")));
        }

        // Antigravity: ~/.gemini/config/{skills,agents}, starejše ~/.gemini/antigravity/skills; v projektu .agents/{skills,agents}.
        var gemini = P(home, ".gemini");
        var agHome = Directory.Exists(gemini);
        list.Add(new("ag-global", "Antigravity (globalno)", kind, layout, LocationRole.Global, P(gemini, "config", sub), LibraryTools.Antigravity));
        if (isSkill)
            list.Add(new("ag-global-legacy", "Antigravity (globalno, starejše)", kind, layout, LocationRole.Global, P(gemini, "antigravity", "skills"), LibraryTools.Antigravity));
        if (projectDir is not null)
            list.Add(new("ag-local", "Antigravity (lokalno)", kind, layout, LocationRole.Local, P(projectDir, ".agents", sub), LibraryTools.Antigravity));

        // Grok CLI: ~/.grok/{skills,agents} (ali $GROK_HOME), .grok/{skills,agents}; bere tudi .agents/skills in .claude/skills.
        var grok = Environment.GetEnvironmentVariable("GROK_HOME") is { Length: > 0 } gh && home == UserHome ? gh : P(home, ".grok");
        var grokHome = Directory.Exists(grok);
        list.Add(new("grok-global", "Grok CLI (globalno)", kind, layout, LocationRole.Global, P(grok, sub), LibraryTools.Grok));
        if (projectDir is not null)
            list.Add(new("grok-local", "Grok CLI (lokalno)", kind, layout, LocationRole.Local, P(projectDir, ".grok", sub), LibraryTools.Grok));

        // Knjižnice samo, če obstajajo; mape orodij, ki ga na računalniku ni, samo, če že obstajajo.
        return list.Where(l => l.Role != LocationRole.Library || l.Exists)
            .Where(l => l.Tool switch
            {
                LibraryTools.Antigravity => agHome || l.Exists,
                LibraryTools.Grok => grokHome || l.Exists,
                _ => true,
            }).ToList();
    }

    public static IReadOnlyList<LibraryItem> Scan(LibraryLocation loc)
    {
        if (!loc.Exists) return [];
        var items = new List<LibraryItem>();
        if (loc.Layout == LibraryLayout.SkillFolders)
        {
            foreach (var dir in Directory.EnumerateDirectories(loc.Path).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var file = System.IO.Path.Combine(dir, "SKILL.md");
                if (!File.Exists(file)) continue; // npr. ~/.claude/skills/synced (upravlja Claude)
                items.Add(Load(loc, file, dir));
            }
        }
        else
        {
            foreach (var file in Directory.EnumerateFiles(loc.Path, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                items.Add(Load(loc, file, null));
        }
        return items;
    }

    public static LibraryItem Load(LibraryLocation loc, string file, string? folder)
    {
        var text = File.ReadAllText(file);
        var fm = Frontmatter.Parse(text);
        var fallback = folder is not null ? System.IO.Path.GetFileName(folder) : System.IO.Path.GetFileNameWithoutExtension(file);
        var name = string.IsNullOrWhiteSpace(fm.Get("name")) ? fallback : fm.Get("name")!.Trim();
        var info = folder is not null ? new DirectoryInfo(folder) : null;
        var isLink = info?.LinkTarget is not null;
        return new LibraryItem
        {
            Location = loc,
            Name = name,
            FilePath = file,
            Folder = folder,
            Description = fm.Get("description") ?? "",
            IsLink = isLink,
            LinkTarget = info?.LinkTarget,
            Issues = Validate(loc.Kind, text, fallback, loc.Role != LocationRole.Library || loc.Layout == LibraryLayout.SkillFolders, loc.Role, loc.Tool),
            ExtraFiles = folder is null ? [] : Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => !string.Equals(f, file, StringComparison.OrdinalIgnoreCase))
                .Select(f => System.IO.Path.GetRelativePath(folder, f)).Take(200).ToList(),
            Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")))),
            Meta = fm,
        };
    }

    /// <summary>Pravila: name (male črke, številke, -; do 64; enako imenu mape), description (obvezno, do 1024).</summary>
    public static IReadOnlyList<string> Validate(LibraryKind kind, string text, string expectedName, bool strict = true,
        LocationRole role = LocationRole.Global, string tool = LibraryTools.Claude)
    {
        var fm = Frontmatter.Parse(text);
        var issues = new List<string>();
        if (!fm.Present) { if (strict) issues.Add("Manjka frontmatter (--- name / description ---)."); return issues; }
        if (fm.Error is not null) issues.Add(fm.Error);
        var name = fm.Get("name");
        // Antigravity in Grok: 'name' ni obvezen (ime = mapa/datoteka); če je naveden, velja enako pravilo.
        if (string.IsNullOrWhiteSpace(name)) { if (tool == LibraryTools.Claude) issues.Add("Manjka 'name'."); }
        else
        {
            if (!NameRe().IsMatch(name)) issues.Add($"'name' naj vsebuje samo male črke, številke in '-' (do 64 znakov): '{name}'.");
            if (!string.Equals(name, expectedName, StringComparison.Ordinal))
                issues.Add($"'name' ({name}) se ne ujema z imenom {(kind == LibraryKind.Skill ? "mape" : "datoteke")} ({expectedName}).");
        }
        var desc = fm.Get("description");
        if (string.IsNullOrWhiteSpace(desc)) issues.Add("Manjka 'description' (po njem se odloča, kdaj se uporabi).");
        else if (desc.Length > 1024) issues.Add($"'description' je predolg ({desc.Length} > 1024 znakov).");
        if (kind == LibraryKind.Agent)
        {
            var model = fm.Get("model");
            if (!string.IsNullOrWhiteSpace(model))
            {
                if (tool == LibraryTools.Claude && !AgentModels.Contains(model) && !model.StartsWith("claude-", StringComparison.Ordinal))
                    issues.Add($"Neznan 'model': '{model}' (inherit, sonnet, opus, haiku, fable ali polni ID claude-…).");
                else if (tool == LibraryTools.Antigravity && !AntigravityAgentModels.Contains(model))
                    issues.Add($"Neznan 'model': '{model}' (Antigravity: inherit, flash ali pro).");
            }
        }
        if (fm.Body.Trim().Length == 0) issues.Add("Vsebina (navodila) je prazna.");
        return issues;
    }

    public static string Template(LibraryKind kind, string name) => kind == LibraryKind.Skill
        ? Frontmatter.Build([("name", name), ("description", "Kaj skill naredi in KDAJ naj se uporabi (sprožilci).")],
            $"# {name}\n\n## Namen\n\n## Koraki\n\n1. \n")
        : Frontmatter.Build([("name", name), ("description", "Kdaj naj glavni agent preda delo temu agentu."), ("model", "inherit")],
            "Si specializiran agent za …\n\n## Postopek\n\n1. \n");
}
