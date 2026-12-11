using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiConfig.Core.Mcp;
using AiConfig.Core.Targets;
using AiConfig.Core.Text;

namespace AiConfig.Core.Settings;

/// <summary>Raven nastavitev Claude Code – po naraščajoči prednosti.</summary>
public enum SettingsScope { User = 0, Project = 1, Local = 2, Managed = 3 }

/// <summary>Orodje, čigar nastavitvena datoteka je to (določa obliko in pravila preverjanja).</summary>
public static class SettingsTools
{
    public const string Claude = "claude";
    public const string Antigravity = "antigravity";
}

public sealed record SettingsFile(SettingsScope Scope, string DisplayName, string Path, string Tool = SettingsTools.Claude)
{
    public bool IsClaude => Tool == SettingsTools.Claude;
    public bool Exists => File.Exists(Path);
    /// <summary>Upravljane nastavitve (organizacija) se ne urejajo.</summary>
    public bool Writable => Scope != SettingsScope.Managed;
    /// <summary>.claude/settings.json gre v repozitorij – hooki od tam zaganjajo ukaze pri vseh, ki repo odprejo.</summary>
    public bool IsRepoShared => Scope == SettingsScope.Project;
    public string ScopeText => Scope switch
    {
        SettingsScope.User => "uporabnik (globalno)",
        SettingsScope.Project => "projekt (deljeno)",
        SettingsScope.Local => "lokalno (zasebno)",
        _ => "upravljano (samo branje)",
    };
    public override string ToString() => $"{DisplayName} – {Path}";
}

public sealed record PermissionRow(string Kind, string Rule, SettingsFile Source, IReadOnlyList<SettingsFile> AlsoIn);
public sealed record EnvRow(string Key, string MaskedValue, SettingsFile Source, IReadOnlyList<SettingsFile> Overrides);
public sealed record HookRow(string Event, string Matcher, string Type, string Command, string? Timeout, SettingsFile Source, string Name = "");
public sealed record SettingRow(string Key, string Value, SettingsFile Source, IReadOnlyList<SettingsFile> Overrides);

/// <summary>Efektivne nastavitve: kaj Claude Code dejansko uporabi in iz katere datoteke.</summary>
public sealed record EffectiveSettings(
    IReadOnlyList<PermissionRow> Permissions,
    IReadOnlyList<EnvRow> Env,
    IReadOnlyList<HookRow> Hooks,
    IReadOnlyList<SettingRow> Other,
    IReadOnlyList<(SettingsFile File, string Error)> Errors);

public static partial class ClaudeSettings
{
    public static readonly string[] PermissionKinds = ["allow", "ask", "deny"];

    /// <summary>Znani dogodki hookov (neznan dogodek je opozorilo, ne napaka – seznam se širi).</summary>
    public static readonly string[] HookEvents =
    [
        "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest", "UserPromptSubmit", "Notification",
        "Stop", "SubagentStart", "SubagentStop", "PreCompact", "SessionStart", "SessionEnd",
    ];

    [GeneratedRegex(@"^[A-Za-z_][\w-]*(__[\w-]+)*(\(.*\))?$")] private static partial Regex RuleRe();

    public static IReadOnlyList<SettingsFile> Files(string? projectDir, string? home = null, string? managedPath = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<SettingsFile> { new(SettingsScope.User, "Uporabnik", System.IO.Path.Combine(home, ".claude", "settings.json")) };
        if (projectDir is not null)
        {
            list.Add(new(SettingsScope.Project, "Projekt", System.IO.Path.Combine(projectDir, ".claude", "settings.json")));
            list.Add(new(SettingsScope.Local, "Lokalno", System.IO.Path.Combine(projectDir, ".claude", "settings.local.json")));
        }
        var managed = managedPath ?? (OperatingSystem.IsWindows()
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClaudeCode", "managed-settings.json")
            : "/etc/claude-code/managed-settings.json");
        list.Add(new(SettingsScope.Managed, "Upravljano", managed));
        return list;
    }

    private static readonly JsonDocumentOptions Strict = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static JsonObject? Read(SettingsFile f, out string? error)
    {
        error = null;
        if (!f.Exists) return null;
        try { return JsonNode.Parse(File.ReadAllText(f.Path), documentOptions: Strict) as JsonObject ?? throw new JsonException("Koren ni objekt"); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { error = ex.Message; return null; }
    }

    public static EffectiveSettings Effective(IReadOnlyList<SettingsFile> files)
    {
        var ordered = files.OrderBy(f => f.Scope).ToList();
        var errors = new List<(SettingsFile, string)>();
        var perms = new Dictionary<(string, string), List<SettingsFile>>();
        var env = new Dictionary<string, List<(SettingsFile File, string Value)>>(StringComparer.Ordinal);
        var hooks = new List<HookRow>();
        var other = new Dictionary<string, List<(SettingsFile File, string Value)>>(StringComparer.Ordinal);

        foreach (var f in ordered)
        {
            var root = Read(f, out var err);
            if (err is not null) { errors.Add((f, err)); continue; }
            if (root is null) continue;
            if (!f.IsClaude) { hooks.AddRange(AntigravityHooks.Rows(root, f)); continue; }
            foreach (var (key, node) in root)
            {
                switch (key)
                {
                    case "permissions" when node is JsonObject p:
                        foreach (var (pk, pv) in p)
                        {
                            if (PermissionKinds.Contains(pk) && pv is JsonArray arr)
                                foreach (var r in arr.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0))
                                {
                                    if (!perms.TryGetValue((pk, r), out var srcs)) perms[(pk, r)] = srcs = [];
                                    srcs.Add(f);
                                }
                            else Add(other, $"permissions.{pk}", f, Preview(pv));
                        }
                        break;
                    case "env" when node is JsonObject e:
                        foreach (var (ek, ev) in e)
                        {
                            if (!env.TryGetValue(ek, out var l)) env[ek] = l = [];
                            l.Add((f, ev?.ToString() ?? ""));
                        }
                        break;
                    case "hooks" when node is JsonObject h:
                        foreach (var (ev, groups) in h)
                            foreach (var g in (groups as JsonArray ?? []).OfType<JsonObject>())
                                foreach (var hk in (g["hooks"] as JsonArray ?? []).OfType<JsonObject>())
                                {
                                    var cmd = hk["command"]?.ToString() ?? hk["prompt"]?.ToString() ?? hk["url"]?.ToString() ?? "";
                                    if (hk["args"] is JsonArray a && a.Count > 0) cmd += " " + string.Join(' ', a.Select(x => x?.ToString()));
                                    hooks.Add(new HookRow(ev, g["matcher"]?.ToString() ?? "", hk["type"]?.ToString() ?? "", cmd, hk["timeout"]?.ToString(), f));
                                }
                        break;
                    default:
                        Add(other, key, f, Preview(node));
                        break;
                }
            }
        }

        return new EffectiveSettings(
            perms.Select(kv => new PermissionRow(kv.Key.Item1, kv.Key.Item2, kv.Value[^1], kv.Value.Take(kv.Value.Count - 1).ToList()))
                 // Prikaz po prednosti: deny > ask > allow
                 .OrderBy(r => Array.IndexOf(["deny", "ask", "allow"], r.Kind)).ThenBy(r => r.Rule, StringComparer.OrdinalIgnoreCase).ToList(),
            env.Select(kv => new EnvRow(kv.Key, SecretMask.Value(kv.Key, kv.Value[^1].Value), kv.Value[^1].File,
                     kv.Value.Take(kv.Value.Count - 1).Select(x => x.File).ToList()))
               .OrderBy(r => r.Key, StringComparer.Ordinal).ToList(),
            hooks,
            other.Select(kv => new SettingRow(kv.Key, kv.Value[^1].Value, kv.Value[^1].File, kv.Value.Take(kv.Value.Count - 1).Select(x => x.File).ToList()))
                 .OrderBy(r => r.Key, StringComparer.Ordinal).ToList(),
            errors);
    }

    private static void Add(Dictionary<string, List<(SettingsFile, string)>> d, string key, SettingsFile f, string value)
    {
        if (!d.TryGetValue(key, out var l)) d[key] = l = [];
        l.Add((f, value));
    }

    private static string Preview(JsonNode? n)
    {
        var s = n is JsonValue ? n.ToString() : n?.ToJsonString() ?? "null";
        return s.Length > 200 ? s[..200] + "…" : s;
    }

    /// <summary>Preverjanje besedila settings.json: napake (ni JSON, napačni tipi) in opozorila.</summary>
    public static IReadOnlyList<string> Validate(string text, string tool = SettingsTools.Claude)
    {
        if (tool == SettingsTools.Antigravity) return AntigravityHooks.Validate(text);
        var issues = new List<string>();
        JsonObject root;
        try { root = JsonNode.Parse(text, documentOptions: Strict) as JsonObject ?? throw new JsonException("Koren mora biti objekt { … }"); }
        catch (JsonException ex) { return [$"Neveljaven JSON: {ex.Message}"]; }

        if (root["permissions"] is { } p)
        {
            if (p is not JsonObject po) issues.Add("'permissions' mora biti objekt.");
            else
                foreach (var kind in PermissionKinds)
                {
                    if (po[kind] is null) continue;
                    if (po[kind] is not JsonArray arr) { issues.Add($"permissions.{kind} mora biti seznam nizov."); continue; }
                    foreach (var r in arr)
                    {
                        var s = r?.ToString() ?? "";
                        if (r is not JsonValue || !RuleRe().IsMatch(s)) issues.Add($"permissions.{kind}: nenavadno pravilo '{s}' (pričakovano Orodje ali Orodje(vzorec)).");
                    }
                }
        }
        if (root["env"] is { } e)
        {
            if (e is not JsonObject eo) issues.Add("'env' mora biti objekt.");
            else foreach (var (k, v) in eo) if (v is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String) issues.Add($"env.{k} mora biti niz.");
        }
        if (root["hooks"] is { } h)
        {
            if (h is not JsonObject ho) issues.Add("'hooks' mora biti objekt (dogodek → seznam).");
            else
                foreach (var (ev, groups) in ho)
                {
                    if (!HookEvents.Contains(ev)) issues.Add($"hooks.{ev}: neznan dogodek (opozorilo – preveri črkovanje).");
                    if (groups is not JsonArray ga) { issues.Add($"hooks.{ev} mora biti seznam."); continue; }
                    foreach (var g in ga)
                    {
                        if (g?["hooks"] is not JsonArray hs || hs.Count == 0) { issues.Add($"hooks.{ev}: vsak vnos potrebuje neprazen seznam 'hooks'."); continue; }
                        foreach (var hk in hs)
                        {
                            var type = hk?["type"]?.ToString();
                            if (type == "command" && string.IsNullOrWhiteSpace(hk?["command"]?.ToString())) issues.Add($"hooks.{ev}: hook tipa 'command' potrebuje 'command'.");
                            if (type is null) issues.Add($"hooks.{ev}: hook brez 'type'.");
                        }
                    }
                }
        }
        return issues;
    }

    // ---------------- Urejanje ----------------

    private static void EnsureWritable(SettingsFile f)
    {
        if (!f.Writable) throw new InvalidOperationException($"{f.DisplayName} ({f.Path}) upravlja organizacija – samo branje.");
    }

    public static FilePlan PlanSave(SettingsFile f, string newText)
    {
        EnsureWritable(f);
        var errors = Validate(newText, f.Tool).Where(i => i.StartsWith("Neveljaven JSON", StringComparison.Ordinal)).ToList();
        if (errors.Count > 0) throw new InvalidOperationException(errors[0]);
        var old = f.Exists ? File.ReadAllText(f.Path) : "";
        var warnings = Validate(newText, f.Tool).Select(i => "Preverjanje: " + i).ToList();
        if (!f.Exists) warnings.Insert(0, $"Datoteka še ne obstaja in bo ustvarjena: {f.Path}");
        if (!f.IsClaude)
        {
            if (f.IsRepoShared && JsonNode.Parse(newText, documentOptions: Strict) is JsonObject { Count: > 0 })
                warnings.Add("Hooki v .agents/hooks.json (repo) se zaženejo pri vsakem, ki odpre projekt v Antigravity – za osebne hooke uporabi uporabniško datoteko.");
            warnings.Add("Antigravity hooke prebere ob začetku seje – zaženi novo sejo.");
        }
        else
        {
            if (f.IsRepoShared && JsonNode.Parse(newText, documentOptions: Strict)?["hooks"] is JsonObject { Count: > 0 })
                warnings.Add("Hooki v .claude/settings.json (repo) se zaženejo pri vsakem, ki odpre projekt – za osebne hooke uporabi Lokalno ali Uporabnik.");
            warnings.Add("Claude Code nastavitve prebere ob začetku seje (nekatere tudi sproti).");
        }
        return new FilePlan(new ChangePreview(f.DisplayName, f.Path, f.ScopeText, LineDiff.Unified(MaskEnv(old), MaskEnv(newText)), warnings, old != newText),
            backups =>
            {
                var backup = f.Exists ? backups.Create("settings-" + f.Scope.ToString().ToLowerInvariant(), f.Path) : null;
                ConfigWriter.AtomicWrite(f.Path, newText);
                return new WriteResult(f.Path, backup, false);
            });
    }

    /// <summary>Doda ali odstrani pravilo dovoljenja; ostala vsebina datoteke ostane.</summary>
    public static FilePlan PlanPermission(SettingsFile f, string kind, string rule, bool add)
    {
        EnsureWritable(f);
        if (!f.IsClaude) throw new InvalidOperationException("Dovoljenja obstajajo samo v nastavitvah Claude Code.");
        if (!PermissionKinds.Contains(kind)) throw new InvalidOperationException($"Neznana vrsta '{kind}'.");
        rule = rule.Trim();
        if (!RuleRe().IsMatch(rule)) throw new InvalidOperationException($"Pravilo '{rule}' ni oblike Orodje ali Orodje(vzorec), npr. Bash(npm test:*).");
        var text = f.Exists ? File.ReadAllText(f.Path) : "";
        var root = text.Length == 0 ? new JsonObject() : JsonNode.Parse(text, documentOptions: Strict) as JsonObject
            ?? throw new InvalidOperationException("Koren datoteke ni objekt.");
        if (root["permissions"] is not JsonObject p) { p = new JsonObject(); root["permissions"] = p; }
        if (p[kind] is not JsonArray arr) { arr = new JsonArray(); p[kind] = arr; }
        var existing = arr.Select((x, i) => (x?.ToString(), i)).Where(t => t.Item1 == rule).Select(t => t.i).ToList();
        if (add && existing.Count == 0) arr.Add(rule);
        if (!add) foreach (var i in existing.OrderByDescending(i => i)) arr.RemoveAt(i);
        return PlanSave(f, JsonFile.Serialize(root, text.Length == 0 ? null : text));
    }

    /// <summary>Za predogled: vrednosti env z občutljivimi imeni zakrite.</summary>
    private static string MaskEnv(string text)
    {
        if (text.Length == 0) return "";
        try
        {
            var root = JsonNode.Parse(text, documentOptions: Strict) as JsonObject;
            if (root?["env"] is JsonObject env)
                foreach (var k in env.Select(kv => kv.Key).ToList())
                    env[k] = SecretMask.Value(k, env[k]?.ToString() ?? "");
            return root?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? text;
        }
        catch (JsonException) { return text; }
    }
}
