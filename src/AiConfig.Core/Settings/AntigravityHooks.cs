using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiConfig.Core.Settings;

/// <summary>
/// Antigravity hooki: ~/.gemini/config/hooks.json (uporabnik) in &lt;projekt&gt;/.agents/hooks.json (deljeno).
/// Oblika: imeHooka → { enabled?, Dogodek: [ { matcher?, hooks: [ { type, command, timeout } ] } ] }.
/// </summary>
public static class AntigravityHooks
{
    public static readonly string[] Events = ["SessionStart", "PreToolUse", "PostToolUse", "PreInvocation", "PostInvocation", "Stop"];

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static IReadOnlyList<SettingsFile> Files(string? projectDir, string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<SettingsFile>();
        var user = new SettingsFile(SettingsScope.User, "Antigravity (uporabnik)", Path.Combine(home, ".gemini", "config", "hooks.json"), SettingsTools.Antigravity);
        var project = projectDir is null ? null
            : new SettingsFile(SettingsScope.Project, "Antigravity (projekt)", Path.Combine(projectDir, ".agents", "hooks.json"), SettingsTools.Antigravity);

        // Ne kažemo datotek orodja, ki ga na računalniku ni.
        if (user.Exists || Directory.Exists(Path.Combine(home, ".gemini"))) list.Add(user);
        if (project is not null && (project.Exists || Directory.Exists(Path.GetDirectoryName(project.Path)!))) list.Add(project);
        return list;
    }

    public static IEnumerable<HookRow> Rows(JsonObject root, SettingsFile source)
    {
        foreach (var (name, node) in root)
        {
            if (node is not JsonObject def) continue;
            if (def["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var on) && !on) continue; // izključen hook se ne izvede
            foreach (var (evName, groups) in def)
            {
                if (evName == "enabled") continue;
                foreach (var g in (groups as JsonArray ?? []).OfType<JsonObject>())
                    foreach (var hk in (g["hooks"] as JsonArray ?? []).OfType<JsonObject>())
                        yield return new HookRow(evName, g["matcher"]?.ToString() ?? "", hk["type"]?.ToString() ?? "",
                            hk["command"]?.ToString() ?? "", hk["timeout"]?.ToString(), source, name);
            }
        }
    }

    public static IReadOnlyList<string> Validate(string text)
    {
        JsonObject root;
        try { root = JsonNode.Parse(text, documentOptions: Lenient) as JsonObject ?? throw new JsonException("Koren mora biti objekt { … }"); }
        catch (JsonException ex) { return [$"Neveljaven JSON: {ex.Message}"]; }

        var issues = new List<string>();
        foreach (var (name, node) in root)
        {
            if (node is not JsonObject def) { issues.Add($"{name}: hook mora biti objekt (dogodek → seznam)."); continue; }
            foreach (var (evName, groups) in def)
            {
                if (evName == "enabled")
                {
                    if (groups is not JsonValue v || !v.TryGetValue<bool>(out _)) issues.Add($"{name}.enabled mora biti true ali false.");
                    continue;
                }
                if (!Events.Contains(evName)) issues.Add($"{name}.{evName}: neznan dogodek (opozorilo – znani: {string.Join(", ", Events)}).");
                if (groups is not JsonArray ga) { issues.Add($"{name}.{evName} mora biti seznam."); continue; }
                foreach (var g in ga)
                {
                    if (g?["hooks"] is not JsonArray hs || hs.Count == 0) { issues.Add($"{name}.{evName}: vsak vnos potrebuje neprazen seznam 'hooks'."); continue; }
                    foreach (var hk in hs)
                    {
                        var type = hk?["type"]?.ToString();
                        if (type is null) issues.Add($"{name}.{evName}: hook brez 'type'.");
                        else if (type == "command" && string.IsNullOrWhiteSpace(hk?["command"]?.ToString())) issues.Add($"{name}.{evName}: hook tipa 'command' potrebuje 'command'.");
                        if (hk?["timeout"] is { } t && (t is not JsonValue tv || !tv.TryGetValue<double>(out _))) issues.Add($"{name}.{evName}: 'timeout' mora biti število.");
                    }
                }
            }
        }
        return issues;
    }
}
