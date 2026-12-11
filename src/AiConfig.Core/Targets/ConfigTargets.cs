using System.Text.Json;
using System.Text.Json.Nodes;
using AiConfig.Core.Mcp;

namespace AiConfig.Core.Targets;

public enum ConfigScope { Global, Local }

/// <summary>Stanje enega cilja ob branju.</summary>
public sealed record ConfigSnapshot(
    string TargetId,
    string FilePath,
    bool Exists,
    IReadOnlyList<McpServerDef> Servers,
    string? Error = null);

/// <summary>Ena konfiguracijska datoteka (ali del datoteke), ki vsebuje MCP strežnike.</summary>
public interface IConfigTarget
{
    string Id { get; }
    string DisplayName { get; }
    ConfigScope Scope { get; }
    string FilePath { get; }
    /// <summary>Datoteka pride iz repozitorija (deljena) – ukazov iz nje ne zaganjamo brez potrditve.</summary>
    bool IsRepoShared => false;
    ConfigSnapshot Load();
    /// <summary>Razlika med trenutnim stanjem na disku in predlaganim seznamom.</summary>
    McpDiff Diff(IReadOnlyList<McpServerDef> proposed) => McpDiff.Compare(Load().Servers, proposed);
}

internal static class JsonFile
{
    private static readonly JsonDocumentOptions Lenient = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>JSONC branje (komentarji + trailing vejice, kot jih dovoli VS Code).</summary>
    public static JsonObject Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        return JsonNode.Parse(text, documentOptions: Lenient) as JsonObject
               ?? throw new InvalidDataException("Koren JSON ni objekt");
    }

    public static JsonObject? Read(string path) => Parse(File.ReadAllText(path));

    /// <summary>Ali je besedilo JSONC (komentarji ali odvečne vejice), ki se ob zapisu izgubijo.</summary>
    public static bool HasJsoncExtras(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try { using var _ = JsonDocument.Parse(text); return false; }
        catch (JsonException) { return true; }
    }

    public static string Serialize(JsonObject root, string? originalText)
    {
        var crlf = originalText?.Contains("\r\n") ?? Environment.NewLine == "\r\n";
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentSize = 2,
            NewLine = crlf ? "\r\n" : "\n",
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var text = root.ToJsonString(opts);
        var trailing = originalText is null || originalText.EndsWith('\n');
        return trailing ? text + opts.NewLine : text;
    }

    public static IReadOnlyList<McpServerDef> Servers(JsonNode? section)
    {
        if (section is not JsonObject o) return [];
        return o.Where(kv => kv.Value is JsonObject)
                .Select(kv => McpServerDef.FromJson(kv.Key, (JsonObject)kv.Value!))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}

/// <summary>Skupna logika: datoteka → sekcija s strežniki (branje in zapis samo te sekcije).</summary>
public abstract class JsonSectionTarget : IConfigTarget
{
    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract ConfigScope Scope { get; }
    public abstract string FilePath { get; }
    public virtual bool IsRepoShared => false;
    /// <summary>Sintaksa za sklic na spremenljivko okolja v tem cilju; null = cilj je ne podpira.</summary>
    public virtual string? EnvPlaceholder(string varName) => null;
    /// <summary>Opomba po zapisu (npr. ponovni zagon aplikacije).</summary>
    public virtual string? AfterWriteHint => null;
    /// <summary>Dopolni nov vnos s polji, ki jih cilj zahteva (npr. MiniMax "enabled").</summary>
    public virtual void CompleteNewEntry(JsonObject entry) { }

    protected abstract JsonNode? Section(JsonObject root);
    /// <summary>Vrne sekcijo, po potrebi jo ustvari (vse ostalo v datoteki ostane nedotaknjeno).</summary>
    protected abstract JsonObject EnsureSection(JsonObject root);

    internal JsonObject? SectionOf(JsonObject root) => Section(root) as JsonObject;
    internal JsonObject EnsureSectionOf(JsonObject root) => EnsureSection(root);

    public ConfigSnapshot Load()
    {
        var path = FilePath;
        if (!File.Exists(path)) return new ConfigSnapshot(Id, path, false, []);
        try
        {
            var root = JsonFile.Read(path)!;
            return new ConfigSnapshot(Id, path, true, JsonFile.Servers(Section(root)));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new ConfigSnapshot(Id, path, true, [], ex.Message);
        }
    }

    /// <summary>Surov JSON vnos strežnika z diska (nezakrit) – za urejanje.</summary>
    public JsonObject? RawEntry(string name)
    {
        if (!File.Exists(FilePath)) return null;
        var sec = SectionOf(JsonFile.Read(FilePath)!);
        return sec?[name] is JsonObject o ? (JsonObject)o.DeepClone() : null;
    }
}

/// <summary>Claude Desktop: %APPDATA%\Claude ali MSIX LocalCache\Roaming\Claude.</summary>
public sealed class ClaudeDesktopTarget(string? overridePath = null) : JsonSectionTarget
{
    public override string Id => "claude-desktop";
    public override string DisplayName => "Claude Desktop";
    public override ConfigScope Scope => ConfigScope.Global;
    public override string FilePath => overridePath ?? ResolveDefaultPath();
    public override string? AfterWriteHint => "Claude Desktop prebere konfiguracijo samo ob zagonu – zapri ga (tudi iz sistemske vrstice) in znova zaženi.";
    protected override JsonNode? Section(JsonObject root) => root["mcpServers"];
    protected override JsonObject EnsureSection(JsonObject root) => Ensure(root, "mcpServers");

    internal static JsonObject Ensure(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject o) return o;
        var n = new JsonObject();
        parent[key] = n;
        return n;
    }

    public static IEnumerable<string> CandidatePaths()
    {
        // Novejši Claude Desktop (Windows): %LOCALAPPDATA%\Claude-Data\<paket>\claude_desktop_config.json
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
        if (Directory.Exists(data))
            foreach (var dir in Directory.EnumerateDirectories(data))
                yield return Path.Combine(dir, "claude_desktop_config.json");
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (Directory.Exists(packages))
            foreach (var dir in Directory.EnumerateDirectories(packages, "Claude_*"))
                yield return Path.Combine(dir, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json");
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(roaming, "Claude", "claude_desktop_config.json");
    }

    /// <summary>Obstoječa datoteka; sicer MSIX mapa, če obstaja (trgovinska namestitev); sicer %APPDATA%.</summary>
    private static string ResolveDefaultPath()
    {
        var all = CandidatePaths().ToList();
        return all.FirstOrDefault(File.Exists)
               ?? all.FirstOrDefault(p => Directory.Exists(Path.GetDirectoryName(p)))
               ?? all[^1];
    }
}

/// <summary>Claude Code, uporabniški obseg: ~/.claude.json → mcpServers.</summary>
public sealed class ClaudeCodeUserTarget(string? claudeJsonPath = null) : JsonSectionTarget
{
    public override string Id => "claude-code-user";
    public override string DisplayName => "Claude Code (globalno)";
    public override ConfigScope Scope => ConfigScope.Global;
    public override string FilePath => claudeJsonPath ?? DefaultClaudeJson;
    public override string? AfterWriteHint => "Claude Code prebere MCP ob začetku seje – odpri novo sejo.";
    protected override JsonNode? Section(JsonObject root) => root["mcpServers"];
    protected override JsonObject EnsureSection(JsonObject root) => ClaudeDesktopTarget.Ensure(root, "mcpServers");

    public static string DefaultClaudeJson =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
}

/// <summary>Claude Code, lokalni (zasebni) obseg: ~/.claude.json → projects[mapa].mcpServers.</summary>
public sealed class ClaudeCodeProjectStateTarget(string projectDir, string? claudeJsonPath = null) : JsonSectionTarget
{
    public override string Id => "claude-code-local";
    public override string DisplayName => "Claude Code (lokalno, zasebno)";
    public override ConfigScope Scope => ConfigScope.Local;
    public override string FilePath => claudeJsonPath ?? ClaudeCodeUserTarget.DefaultClaudeJson;
    public override string? AfterWriteHint => "Claude Code prebere MCP ob začetku seje – odpri novo sejo v tej mapi.";
    public string ProjectDir => projectDir;

    protected override JsonNode? Section(JsonObject root)
    {
        if (root["projects"] is not JsonObject projects) return null;
        // Ključi so lahko "C:/x" ali "C:\\x" – vzemi prvi zadetek z mcpServers.
        return Matching(projects).Select(kv => kv.Value?["mcpServers"])
                                 .FirstOrDefault(s => s is JsonObject o && o.Count > 0);
    }

    protected override JsonObject EnsureSection(JsonObject root)
    {
        var projects = ClaudeDesktopTarget.Ensure(root, "projects");
        var matches = Matching(projects).ToList();
        var withServers = matches.FirstOrDefault(kv => kv.Value?["mcpServers"] is JsonObject o && o.Count > 0);
        var hit = withServers.Value is JsonObject ? withServers : matches.FirstOrDefault(kv => kv.Value is JsonObject);
        JsonObject project;
        if (hit.Value is JsonObject p) project = p;
        else
        {
            // Claude Code na Windows uporablja ključe s poševnicami naprej (npr. "C:/Users/x").
            project = new JsonObject();
            projects[projectDir.Replace('\\', '/').TrimEnd('/')] = project;
        }
        return ClaudeDesktopTarget.Ensure(project, "mcpServers");
    }

    private IEnumerable<KeyValuePair<string, JsonNode?>> Matching(JsonObject projects)
    {
        var want = NormalizeDir(projectDir);
        return projects.Where(kv => NormalizeDir(kv.Key) == want);
    }

    /// <summary>Projekti v ~/.claude.json, ki imajo lastne MCP strežnike.</summary>
    public static IReadOnlyList<string> ProjectsWithServers(string claudeJsonPath)
    {
        try
        {
            if (!File.Exists(claudeJsonPath) || JsonFile.Read(claudeJsonPath)?["projects"] is not JsonObject projects) return [];
            return projects.Where(kv => kv.Value?["mcpServers"] is JsonObject o && o.Count > 0)
                           .Select(kv => kv.Key)
                           .DistinctBy(NormalizeDir).ToList();
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException) { return []; }
    }

    public static string NormalizeDir(string dir) =>
        dir.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
}

/// <summary>Claude Code, projektni (deljen) obseg: &lt;mapa&gt;/.mcp.json.</summary>
public sealed class ClaudeCodeProjectFileTarget(string projectDir) : JsonSectionTarget
{
    public override string Id => "claude-code-project";
    public override string DisplayName => "Claude Code (.mcp.json)";
    public override ConfigScope Scope => ConfigScope.Local;
    public override string FilePath => Path.Combine(projectDir, ".mcp.json");
    public override bool IsRepoShared => true;
    public override string? EnvPlaceholder(string varName) => "${" + varName + "}";
    public override string? AfterWriteHint => "Claude Code ob naslednji seji vpraša za odobritev strežnikov iz .mcp.json.";
    protected override JsonNode? Section(JsonObject root) => root["mcpServers"];
    protected override JsonObject EnsureSection(JsonObject root) => ClaudeDesktopTarget.Ensure(root, "mcpServers");
}

/// <summary>VS Code: &lt;mapa&gt;/.vscode/mcp.json → servers.</summary>
public sealed class VsCodeTarget(string projectDir) : JsonSectionTarget
{
    public override string Id => "vscode";
    public override string DisplayName => "VS Code (.vscode/mcp.json)";
    public override ConfigScope Scope => ConfigScope.Local;
    public override string FilePath => Path.Combine(projectDir, ".vscode", "mcp.json");
    public override bool IsRepoShared => true;
    public override string? EnvPlaceholder(string varName) => "${env:" + varName + "}";
    protected override JsonNode? Section(JsonObject root) => root["servers"];
    protected override JsonObject EnsureSection(JsonObject root) => ClaudeDesktopTarget.Ensure(root, "servers");
}

/// <summary>VS Code, uporabniški obseg: %APPDATA%\Code\User\mcp.json → servers.</summary>
public sealed class VsCodeUserTarget(string? overridePath = null) : JsonSectionTarget
{
    public override string Id => "vscode-user";
    public override string DisplayName => "VS Code (uporabniško)";
    public override ConfigScope Scope => ConfigScope.Global;
    public override string FilePath => overridePath ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Code", "User", "mcp.json");
    public override string? EnvPlaceholder(string varName) => "${env:" + varName + "}";
    protected override JsonNode? Section(JsonObject root) => root["servers"];
    protected override JsonObject EnsureSection(JsonObject root) => ClaudeDesktopTarget.Ensure(root, "servers");
}

/// <summary>Google Antigravity: ~/.gemini/antigravity/mcp_config.json (starejše) ali ~/.gemini/config/mcp_config.json → mcpServers.</summary>
public sealed class AntigravityTarget(string? overridePath = null) : JsonSectionTarget
{
    public override string Id => "antigravity";
    public override string DisplayName => "Antigravity";
    public override ConfigScope Scope => ConfigScope.Global;
    public override string FilePath => overridePath ?? ResolveDefaultPath();
    public override string? AfterWriteHint => "Antigravity: v pogledu MCP strežnikov klikni Refresh ali znova zaženi Antigravity.";
    protected override JsonNode? Section(JsonObject root) => root["mcpServers"];
    protected override JsonObject EnsureSection(JsonObject root) => ClaudeDesktopTarget.Ensure(root, "mcpServers");

    public static IEnumerable<string> CandidatePaths()
    {
        var gemini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        yield return Path.Combine(gemini, "config", "mcp_config.json");
        yield return Path.Combine(gemini, "antigravity", "mcp_config.json");
    }

    private static string ResolveDefaultPath()
    {
        var all = CandidatePaths().ToList();
        return all.FirstOrDefault(File.Exists)
               ?? all.FirstOrDefault(p => Directory.Exists(Path.GetDirectoryName(p)))
               ?? all[0];
    }

    public static bool Installed() => CandidatePaths().Any(p => Directory.Exists(Path.GetDirectoryName(p)));
}

/// <summary>MiniMax Agent: ~/.minimax/mcp.json → mcpServers (z dodatnimi polji type/enabled/configured).</summary>
public sealed class MiniMaxTarget(string? overridePath = null) : JsonSectionTarget
{
    public override string Id => "minimax";
    public override string DisplayName => "MiniMax Agent";
    public override ConfigScope Scope => ConfigScope.Global;
    public override string FilePath => overridePath ?? DefaultPath;
    public override string? AfterWriteHint => "MiniMax Agent prebere MCP ob zagonu – znova zaženi MiniMax Agent.";
    protected override JsonNode? Section(JsonObject root) => root["mcpServers"];
    protected override JsonObject EnsureSection(JsonObject root) => ClaudeDesktopTarget.Ensure(root, "mcpServers");

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minimax", "mcp.json");

    public static bool Installed() => Directory.Exists(Path.GetDirectoryName(DefaultPath));

    public override void CompleteNewEntry(JsonObject entry)
    {
        if (entry["type"] is null) entry["type"] = entry["url"] is null ? "stdio" : "http";
        entry["enabled"] ??= true;
        entry["configured"] ??= true;
        entry["builtin"] ??= false;
    }
}

public static class TargetCatalog
{
    /// <summary>Vsi cilji, tudi tisti, ki niso JSON (ChatGPT/Codex, Grok CLI config.toml) – za branje, test in SQL vire.</summary>
    public static IReadOnlyList<IConfigTarget> All(string? projectDir)
    {
        var list = new List<IConfigTarget>(For(projectDir)) { new CodexTarget() };
        if (GrokTarget.Installed()) list.Add(new GrokTarget());
        return list;
    }

    /// <summary>Poišče korensko mapo repozitorija nad izvršljivo datoteko (.vscode/mcp.json).</summary>
    public static string? DetectProjectDir(string? start = null)
    {
        for (var d = new DirectoryInfo(start ?? AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, ".vscode", "mcp.json")))
                return d.FullName;
        return null;
    }

    /// <summary>JSON cilji (urejanje v zavihku MCP): globalni + lokalni za izbrano mapo (če je podana).</summary>
    public static IReadOnlyList<JsonSectionTarget> For(string? projectDir)
    {
        var list = new List<JsonSectionTarget> { new ClaudeDesktopTarget(), new ClaudeCodeUserTarget(), new VsCodeUserTarget() };
        if (AntigravityTarget.Installed()) list.Add(new AntigravityTarget());
        if (MiniMaxTarget.Installed()) list.Add(new MiniMaxTarget());
        if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
        {
            list.Add(new ClaudeCodeProjectStateTarget(projectDir));
            list.Add(new ClaudeCodeProjectFileTarget(projectDir));
            list.Add(new VsCodeTarget(projectDir));
        }
        return list;
    }
}
