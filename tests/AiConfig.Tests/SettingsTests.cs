using System.Text.Json.Nodes;
using AiConfig.Core.Settings;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public class SettingsTests
{
    private static (TempDir T, IReadOnlyList<SettingsFile> Files) Setup()
    {
        var t = new TempDir();
        t.Write("home/.claude/settings.json", """
        {
          "model": "sonnet",
          "env": { "API_TOKEN": "tajno-123", "LOG": "1" },
          "permissions": { "allow": ["Read", "Bash(git status:*)"] },
          "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "x.exe", "args": ["hook"], "timeout": 5 } ] } ] }
        }
        """);
        t.Write("proj/.claude/settings.json", """
        { "permissions": { "deny": ["Bash(rm:*)"], "allow": ["Read"] },
          "hooks": { "SessionStart": [ { "hooks": [ { "type": "command", "command": "repo-hook.cmd" } ] } ] } }
        """);
        t.Write("proj/.claude/settings.local.json", """
        { "model": "opus", "env": { "LOG": "2" }, "permissions": { "allow": ["mcp__sql-anywhere__schema_list_tables"] } }
        """);
        var files = ClaudeSettings.Files(Path.Combine(t.Path, "proj"), Path.Combine(t.Path, "home"), Path.Combine(t.Path, "managed.json"));
        return (t, files);
    }

    [Fact]
    public void Effective_merges_by_precedence()
    {
        var (t, files) = Setup();
        using var _ = t;
        var eff = ClaudeSettings.Effective(files);

        Assert.Empty(eff.Errors);
        var read = eff.Permissions.Single(p => p.Rule == "Read");
        Assert.Equal(SettingsScope.Project, read.Source.Scope);      // najvišja raven, ki ga vsebuje
        Assert.Single(read.AlsoIn);
        Assert.Equal("deny", eff.Permissions.First().Kind);           // prikaz po prednosti: deny > ask > allow
        Assert.Contains(eff.Permissions, p => p.Kind == "deny" && p.Rule == "Bash(rm:*)");

        var log = eff.Env.Single(e => e.Key == "LOG");
        Assert.Equal("2", log.MaskedValue);
        Assert.Equal(SettingsScope.Local, log.Source.Scope);
        Assert.Equal("••••••", eff.Env.Single(e => e.Key == "API_TOKEN").MaskedValue);

        var model = eff.Other.Single(o => o.Key == "model");
        Assert.Equal("opus", model.Value);
        Assert.Single(model.Overrides);

        Assert.Equal(2, eff.Hooks.Count);
        Assert.Equal("x.exe hook", eff.Hooks.Single(h => h.Event == "PreToolUse").Command);
        Assert.True(eff.Hooks.Single(h => h.Event == "SessionStart").Source.IsRepoShared);
    }

    [Fact]
    public void Validate_reports_types_and_unknown_events()
    {
        Assert.Empty(ClaudeSettings.Validate("""{ "permissions": { "allow": ["Read", "Bash(npm test:*)", "mcp__a__b"] } }"""));
        Assert.Contains(ClaudeSettings.Validate("{ nope"), i => i.StartsWith("Neveljaven JSON"));
        Assert.Contains(ClaudeSettings.Validate("""{ "permissions": { "allow": "Read" } }"""), i => i.Contains("seznam"));
        Assert.Contains(ClaudeSettings.Validate("""{ "env": { "A": 1 } }"""), i => i.Contains("niz"));
        Assert.Contains(ClaudeSettings.Validate("""{ "hooks": { "PreTooluse": [ { "hooks": [ { "type": "command", "command": "x" } ] } ] } }"""), i => i.Contains("neznan dogodek"));
        Assert.Contains(ClaudeSettings.Validate("""{ "hooks": { "Stop": [ { "hooks": [ { "type": "command" } ] } ] } }"""), i => i.Contains("potrebuje 'command'"));
    }

    [Fact]
    public void Add_and_remove_permission_keeps_other_content_and_backs_up()
    {
        var (t, files) = Setup();
        using var _ = t;
        var local = files.Single(f => f.Scope == SettingsScope.Local);
        var store = new BackupStore(Path.Combine(t.Path, "_b"));

        var plan = ClaudeSettings.PlanPermission(local, "ask", "Bash(git push:*)", add: true);
        Assert.Contains("+", plan.Preview.MaskedDiff);
        Assert.NotNull(plan.Commit(store).BackupPath);
        var root = JsonNode.Parse(File.ReadAllText(local.Path))!;
        Assert.Equal("Bash(git push:*)", root["permissions"]!["ask"]![0]!.ToString());
        Assert.Equal("opus", root["model"]!.ToString());

        Assert.False(ClaudeSettings.PlanPermission(local, "ask", "Bash(git push:*)", add: true).Preview.HasChanges); // že obstaja
        ClaudeSettings.PlanPermission(local, "ask", "Bash(git push:*)", add: false).Commit(store);
        Assert.Empty(JsonNode.Parse(File.ReadAllText(local.Path))!["permissions"]!["ask"]!.AsArray());

        Assert.Throws<InvalidOperationException>(() => ClaudeSettings.PlanPermission(local, "allow", "ne veljavno pravilo", true));
        Assert.Throws<InvalidOperationException>(() => ClaudeSettings.PlanPermission(local, "maybe", "Read", true));
    }

    [Fact]
    public void Save_masks_env_warns_repo_hooks_and_creates_file()
    {
        var (t, files) = Setup();
        using var _ = t;
        var user = files.Single(f => f.Scope == SettingsScope.User);
        var text = File.ReadAllText(user.Path).Replace("tajno-123", "novo-456");
        var plan = ClaudeSettings.PlanSave(user, text);
        Assert.DoesNotContain("tajno-123", plan.Preview.MaskedDiff);
        Assert.DoesNotContain("novo-456", plan.Preview.MaskedDiff);

        var project = files.Single(f => f.Scope == SettingsScope.Project);
        var p2 = ClaudeSettings.PlanSave(project, File.ReadAllText(project.Path).Replace("repo-hook.cmd", "drug.cmd"));
        Assert.Contains(p2.Preview.Warnings, w => w.Contains("pri vsakem"));

        Assert.Throws<InvalidOperationException>(() => ClaudeSettings.PlanSave(user, "{ ni json"));
        var managed = files.Single(f => f.Scope == SettingsScope.Managed);
        Assert.Throws<InvalidOperationException>(() => ClaudeSettings.PlanSave(managed, "{}"));

        File.Delete(files.Single(f => f.Scope == SettingsScope.Local).Path);
        var created = ClaudeSettings.PlanPermission(files.Single(f => f.Scope == SettingsScope.Local), "allow", "Edit", true);
        Assert.Contains(created.Preview.Warnings, w => w.Contains("ustvarjena"));
        Assert.Null(created.Commit(new BackupStore(Path.Combine(t.Path, "_b"))).BackupPath);
    }

    [Fact]
    public void Broken_file_is_reported_not_thrown()
    {
        var (t, files) = Setup();
        using var _ = t;
        File.WriteAllText(files.Single(f => f.Scope == SettingsScope.Project).Path, "{ broken");
        var eff = ClaudeSettings.Effective(files);
        Assert.Single(eff.Errors);
        Assert.Contains(eff.Permissions, p => p.Rule == "Read"); // ostale datoteke se še preberejo
    }
}
