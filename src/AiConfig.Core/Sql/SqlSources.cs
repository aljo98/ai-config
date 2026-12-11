using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiConfig.Core.Mcp;
using AiConfig.Core.Secrets;
using AiConfig.Core.Targets;
using AiConfig.Core.Text;

namespace AiConfig.Core.Sql;

/// <summary>Predlog zapisa baz: predogled + izvedba (z varnostno kopijo).</summary>
public sealed record SqlSourcePlan(ChangePreview Preview, Func<BackupStore, WriteResult> Commit);

/// <summary>Mesto, kjer živi konfiguracija baz ene MCP sql-anywhere instance.</summary>
public interface ISqlDbSource
{
    string Id { get; }
    string DisplayName { get; }
    /// <summary>Katera instanca to bere (Claude, VS Code …) – za jasno ločevanje.</summary>
    string Instance { get; }
    string FilePath { get; }
    bool IsRepoShared { get; }
    /// <summary>Surove vrednosti (lahko s sklici ${…}).</summary>
    IReadOnlyDictionary<string, string> ReadEnv();
    SqlSourcePlan Plan(IReadOnlyDictionary<string, string?> updates);
    /// <summary>Razreši sklic v vrednost (za test povezave); null = ni mogoče.</summary>
    string? Resolve(string value);
}

internal static class EnvMask
{
    public static string Line(string key, string? value) =>
        value is null ? "" : DotEnv.Format(key, SecretMask.Value(key, value));

    public static string Masked(IReadOnlyDictionary<string, string> env, IEnumerable<string> keys) =>
        string.Join("\n", keys.Where(env.ContainsKey).Select(k => Line(k, env[k])));
}

/// <summary>
/// "env" blok MCP vnosa (Claude Desktop, Claude Code, VS Code …). V deljenih datotekah (repo) gesla ne
/// gredo v datoteko: ostane/nastane sklic ${…}, vrednost gre v Credential Manager + uporabniško spremenljivko.
/// </summary>
public sealed partial class McpEnvSource(JsonSectionTarget target, string serverName, string instance,
    ISecretStore secrets, IUserEnvironment userEnv) : ISqlDbSource
{
    public JsonSectionTarget Target => target;
    public string ServerName => serverName;
    public string Id => $"mcp:{target.Id}:{serverName}";
    public string DisplayName => $"{target.DisplayName} → {serverName}";
    public string Instance => instance;
    public string FilePath => target.FilePath;
    public bool IsRepoShared => target.IsRepoShared;

    [GeneratedRegex(@"\$\{(?:env:)?([A-Za-z_][A-Za-z0-9_]*)(?::-[^}]*)?\}")]
    private static partial Regex RefRe();

    public IReadOnlyDictionary<string, string> ReadEnv()
    {
        var env = target.RawEntry(serverName)?["env"] as JsonObject;
        return env?.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "", StringComparer.Ordinal) ?? new();
    }

    public string? Resolve(string value)
    {
        var un = new List<string>();
        var r = StdioMcpTester.ResolvePlaceholders(value, Path.GetDirectoryName(target.FilePath), un);
        return un.Count > 0 ? null : r;
    }

    public SqlSourcePlan Plan(IReadOnlyDictionary<string, string?> updates)
    {
        var raw = target.RawEntry(serverName) ?? throw new InvalidOperationException($"Vnosa '{serverName}' ni več v {target.DisplayName}");
        var envObj = raw["env"] as JsonObject ?? new JsonObject();
        var env = envObj.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "", StringComparer.Ordinal);
        var eff = SqlDbConfig.Effective(env, updates);
        var secretWrites = new List<(SecretMove, string)>();
        var warnings = new List<string>();

        foreach (var (key, value) in eff)
        {
            if (value is null) { envObj.Remove(key); continue; }
            if (target.IsRepoShared && key.EndsWith("_PASS", StringComparison.Ordinal))
            {
                // Geslo nikoli v deljeno datoteko: obstoječi sklic ostane, nov se ustvari.
                var existing = env.GetValueOrDefault(key);
                var var = existing is not null && RefRe().Match(existing) is { Success: true } m ? m.Groups[1].Value : key;
                var placeholder = target.EnvPlaceholder(var)
                    ?? throw new InvalidOperationException($"{target.DisplayName} ne podpira sklicev – gesla ne morem shraniti varno");
                envObj[key] = existing is not null && RefRe().IsMatch(existing) ? existing : placeholder;
                secretWrites.Add((new SecretMove("env", key, var), value));
                warnings.Add($"Geslo {key} → Credential Manager + uporabniška spremenljivka {var} (v datoteki ostane {envObj[key]}).");
                continue;
            }
            envObj[key] = value;
        }
        raw["env"] = envObj;

        var plan = ConfigWriter.Plan(target, [new McpEdit.Upsert(serverName, raw)]);
        var p = plan.ToPreview();
        var preview = p with
        {
            Warnings = warnings.Concat(p.Warnings).ToList(),
            HasChanges = p.HasChanges || secretWrites.Count > 0,
            Summary = $"{eff.Count} ključev v env '{serverName}'",
        };

        return new SqlSourcePlan(preview, backups =>
        {
            if (secretWrites.Count > 0) SecretMover.Persist(secretWrites, secrets, userEnv);
            return plan.HasChanges ? ConfigWriter.Commit(plan, backups) : new WriteResult(target.FilePath, null, false);
        });
    }
}

/// <summary>env tabela strežnika v TOML config datoteki (Codex, Grok CLI; zasebna datoteka – gesla zapisana neposredno, kot jih bere orodje).</summary>
public sealed class TomlEnvSource(TomlMcpTarget target, string serverName, string instance) : ISqlDbSource
{
    public string Id => $"{target.Id}:{serverName}";
    public string DisplayName => $"{target.DisplayName} → {serverName}";
    public string Instance => instance;
    public string FilePath => target.FilePath;
    public bool IsRepoShared => false;

    public IReadOnlyDictionary<string, string> ReadEnv() =>
        target.Load().Servers.FirstOrDefault(s => s.Name == serverName)?.Env.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
        ?? new Dictionary<string, string>();

    public string? Resolve(string value) => value;

    public JsonObject? RawEntry() => target.Load().Servers.FirstOrDefault(s => s.Name == serverName)?.Raw?.DeepClone() as JsonObject;

    public SqlSourcePlan Plan(IReadOnlyDictionary<string, string?> updates)
    {
        var eff = SqlDbConfig.Effective(ReadEnv(), updates);
        var fp = target.PlanEnv(serverName, eff);
        return new SqlSourcePlan(fp.Preview with { HasChanges = eff.Count > 0 }, fp.Commit);
    }
}

public static class SqlSources
{
    /// <summary>
    /// Vsi znani viri: vsak MCP vnos, ki zaganja mcp-sqlanywhere*
    /// (Claude Desktop, Claude Code globalno/po projektih, VS Code, ChatGPT/Codex, Grok CLI).
    /// </summary>
    public static IReadOnlyList<ISqlDbSource> Discover(string? projectDir, IEnumerable<IConfigTarget> targets,
        ISecretStore secrets, IUserEnvironment userEnv, string? claudeJsonPath = null)
    {
        var list = new List<ISqlDbSource>();
        var all = targets.ToList();
        // Claude Code shrani lokalne strežnike po projektih v ~/.claude.json – dodaj tudi projekte izven izbrane mape.
        var claudeJson = claudeJsonPath ?? ClaudeCodeUserTarget.DefaultClaudeJson;
        foreach (var dir in ClaudeCodeProjectStateTarget.ProjectsWithServers(claudeJson))
            if (!all.OfType<ClaudeCodeProjectStateTarget>().Any(t => ClaudeCodeProjectStateTarget.NormalizeDir(t.ProjectDir) == ClaudeCodeProjectStateTarget.NormalizeDir(dir)))
                all.Add(new ClaudeCodeProjectStateTarget(dir, claudeJsonPath));

        foreach (var t in all)
            foreach (var s in t.Load().Servers.Where(IsSqlAnywhere))
            {
                var instance = $"{Owner(t)} · {Code(s)}";
                if (t is JsonSectionTarget j) list.Add(new McpEnvSource(j, s.Name, instance, secrets, userEnv));
                else if (t is TomlMcpTarget c) list.Add(new TomlEnvSource(c, s.Name, instance));
            }
        return list;
    }

    private static string Owner(IConfigTarget t) => t switch
    {
        ClaudeDesktopTarget => "Claude Desktop",
        ClaudeCodeUserTarget => "Claude Code",
        ClaudeCodeProjectStateTarget p => $"Claude Code ({p.ProjectDir})",
        ClaudeCodeProjectFileTarget => "Claude Code (.mcp.json)",
        VsCodeTarget or VsCodeUserTarget => "VS Code",
        TomlMcpTarget toml => toml.Owner,
        AntigravityTarget => "Antigravity",
        MiniMaxTarget => "MiniMax Agent",
        _ => t.DisplayName,
    };

    /// <summary>Katero kodo strežnik zaganja (npr. mcp-sqlanywhere ali sandbox mcp-sqlanywhere-claude).</summary>
    private static string Code(McpServerDef s)
    {
        var cmd = (s.Command + " " + string.Join(' ', s.Args)).Replace('\\', '/');
        var m = System.Text.RegularExpressions.Regex.Match(cmd, @"([\w.-]*sqlanywhere[\w.-]*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "sql-anywhere";
    }

    /// <summary>MCP vnos vira (ukaz, argumenti, env z bazami); null za vir, ki ni MCP vnos.</summary>
    public static JsonObject? McpEntry(ISqlDbSource s) => s switch
    {
        McpEnvSource m => m.Target.RawEntry(m.ServerName),
        TomlEnvSource c => c.RawEntry(),
        _ => null,
    };

    /// <summary>Polja, ki jih pozna samo MiniMax Agent – drugim ciljem jih ne prenašamo.</summary>
    private static readonly string[] MiniMaxOnly = ["enabled", "configured", "builtin"];

    /// <summary>
    /// Nova sql-anywhere instanca v cilju (npr. Claude Code, Antigravity, MiniMax) kot kopija vira:
    /// isti ukaz in baze. Sklici se pretvorijo v sintakso cilja; v deljenih datotekah gredo gesla
    /// v Credential Manager + uporabniško spremenljivko (v datoteki ostane sklic).
    /// </summary>
    public static SqlSourcePlan PlanAddInstance(ISqlDbSource source, JsonSectionTarget to, string name,
        ISecretStore secrets, IUserEnvironment userEnv)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Ime strežnika je prazno.");
        var raw = McpEntry(source)
                  ?? throw new InvalidOperationException("Izbrani vir ni MCP vnos – izberi vir iz Claude Desktop, VS Code, Codex …");
        if (to is not MiniMaxTarget)
            foreach (var k in MiniMaxOnly) raw.Remove(k);

        var (entry, warn) = PlaceholderConverter.Convert(raw, to);
        var warnings = new List<string>(warn);
        IReadOnlyList<(SecretMove, string)> secretWrites = [];
        if (to.IsRepoShared)
        {
            var moves = SecretMover.Find(McpServerDef.FromJson(name, entry));
            (entry, secretWrites) = SecretMover.Prepare(to, entry, moves, userEnv);
            warnings.AddRange(secretWrites.Select(sw => $"{sw.Item1.Key} → Credential Manager + uporabniška spremenljivka {sw.Item1.VarName}."));
        }
        if (to.Load().Servers.Any(s => s.Name == name))
            warnings.Insert(0, $"'{name}' v {to.DisplayName} že obstaja – vnos bo zamenjan.");

        var plan = ConfigWriter.Plan(to, [new McpEdit.Upsert(name, entry)]);
        var p = plan.ToPreview();
        var preview = p with { Warnings = warnings.Concat(p.Warnings).ToList(), Summary = $"Nova instanca '{name}' v {to.DisplayName} (kopija {source.DisplayName})" };
        return new SqlSourcePlan(preview, backups =>
        {
            if (secretWrites.Count > 0) SecretMover.Persist(secretWrites, secrets, userEnv);
            return ConfigWriter.Commit(plan, backups);
        });
    }

    public static bool IsSqlAnywhere(McpServerDef s) =>
        s.Transport == McpTransport.Stdio &&
        (s.Command + " " + string.Join(' ', s.Args)).Contains("sqlanywhere", StringComparison.OrdinalIgnoreCase);
}
