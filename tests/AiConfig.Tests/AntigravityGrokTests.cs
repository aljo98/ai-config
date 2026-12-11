using AiConfig.Core.Library;
using AiConfig.Core.Secrets;
using AiConfig.Core.Settings;
using AiConfig.Core.Sql;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public class AntigravityGrokTests
{
    private const string GrokToml = """
        [mcp_servers.sql-anywhere]
        command = "node"
        args = ['d:\mcp\mcp-sqlanywhere\dist\index.js']

        [mcp_servers.sql-anywhere.env]
        REMOTE_DATABASES = "dev"
        REMOTE_DB_DEV_HOST = "h"
        REMOTE_DB_DEV_NAME = "PROD"
        REMOTE_DB_DEV_USER = "u"
        REMOTE_DB_DEV_PASS = "p"
        """;

    [Fact]
    public void Grok_target_reads_toml_and_exposes_sql_source()
    {
        using var t = new TempDir();
        var path = t.Write(".grok/config.toml", GrokToml);
        var grok = new GrokTarget(path);
        Assert.Equal("Grok CLI (config.toml)", grok.DisplayName);
        Assert.Equal("sql-anywhere", Assert.Single(grok.Load().Servers).Name);

        var src = Assert.IsType<TomlEnvSource>(Assert.Single(SqlSources.Discover(null, [grok], new NullStore(), new NullEnv(), Path.Combine(t.Path, "none.json"))));
        Assert.StartsWith("grok:", src.Id);
        Assert.Contains("Grok CLI", src.Instance);
        Assert.Equal("PROD", Assert.Single(SqlDbConfig.Read(src.ReadEnv())).Name);
    }

    [Fact]
    public void Grok_home_honours_GROK_HOME()
    {
        var old = Environment.GetEnvironmentVariable("GROK_HOME");
        try
        {
            Environment.SetEnvironmentVariable("GROK_HOME", Path.Combine(Path.GetTempPath(), "grok-home-x"));
            Assert.Equal(Path.Combine(Path.GetTempPath(), "grok-home-x", "config.toml"), new GrokTarget().FilePath);
        }
        finally { Environment.SetEnvironmentVariable("GROK_HOME", old); }
    }

    [Fact]
    public void Antigravity_and_grok_library_locations_appear_only_when_the_tool_exists()
    {
        using var t = new TempDir();
        var home = Path.Combine(t.Path, "home");
        var proj = Path.Combine(t.Path, "proj");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(proj);
        var none = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        Assert.DoesNotContain(none, l => l.Tool != LibraryTools.Claude);

        t.Write("home/.gemini/config/skills/povzetek/SKILL.md", "---\ndescription: Povzame datoteko.\n---\nTelo\n");
        t.Write("home/.grok/agents/pregled.md", "---\nname: pregled\ndescription: Pregled.\nmodel: grok-4\n---\nSi pregledovalec.\n");
        var skills = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        var ag = skills.Single(l => l.Id == "ag-global");
        Assert.Equal(LibraryTools.Antigravity, ag.Tool);
        Assert.Equal(Path.Combine(home, ".gemini", "config", "skills"), ag.Path);
        Assert.Contains(skills, l => l.Id == "ag-local" && l.Writable);
        Assert.Contains(skills, l => l.Id == "grok-local");

        // Antigravity: 'name' ni obvezen, zato skill z samo description nima težav.
        Assert.Empty(Assert.Single(LibraryCatalog.Scan(ag)).Issues);

        var agents = LibraryCatalog.Locations(LibraryKind.Agent, proj, home);
        var grokAgent = Assert.Single(LibraryCatalog.Scan(agents.Single(l => l.Id == "grok-global")));
        Assert.Empty(grokAgent.Issues); // model grok-4 ni Claudov – za Grok se ne preverja
    }

    [Fact]
    public void Agent_model_validation_depends_on_the_tool()
    {
        const string flash = "---\nname: a\ndescription: d\nmodel: flash\n---\nx";
        Assert.Empty(LibraryCatalog.Validate(LibraryKind.Agent, flash, "a", tool: LibraryTools.Antigravity));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Agent, flash, "a"), i => i.Contains("model"));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Agent, "---\nname: a\ndescription: d\nmodel: sonnet\n---\nx", "a", tool: LibraryTools.Antigravity),
            i => i.Contains("Antigravity"));
        // Claude zahteva name, Antigravity ne.
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Skill, "---\ndescription: d\n---\nx", "a"), i => i.Contains("name"));
        Assert.Empty(LibraryCatalog.Validate(LibraryKind.Skill, "---\ndescription: d\n---\nx", "a", tool: LibraryTools.Antigravity));
    }

    [Fact]
    public void Antigravity_hooks_are_listed_with_their_name_and_validated()
    {
        using var t = new TempDir();
        t.Write("home/.gemini/config/hooks.json", """
        {
          "format-on-save": {
            "PostToolUse": [ { "matcher": "write_file", "hooks": [ { "type": "command", "command": "prettier --write", "timeout": 10 } ] } ]
          },
          "izklopljen": { "enabled": false, "Stop": [ { "hooks": [ { "type": "command", "command": "x" } ] } ] }
        }
        """);
        t.Write("proj/.agents/hooks.json", """
        { "repo-hook": { "SessionStart": [ { "hooks": [ { "type": "command", "command": "setup.cmd" } ] } ] } }
        """);
        var files = AntigravityHooks.Files(Path.Combine(t.Path, "proj"), Path.Combine(t.Path, "home"));
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.False(f.IsClaude));

        var eff = ClaudeSettings.Effective(files);
        Assert.Empty(eff.Errors);
        Assert.Empty(eff.Permissions);
        Assert.Equal(2, eff.Hooks.Count); // izključeni hook se ne šteje
        var fmt = eff.Hooks.Single(h => h.Name == "format-on-save");
        Assert.Equal("PostToolUse", fmt.Event);
        Assert.Equal("write_file", fmt.Matcher);
        Assert.Equal("10", fmt.Timeout);
        Assert.True(eff.Hooks.Single(h => h.Name == "repo-hook").Source.IsRepoShared);

        Assert.Empty(ClaudeSettings.Validate(File.ReadAllText(files[0].Path), SettingsTools.Antigravity));
        var bad = ClaudeSettings.Validate("""{ "h": { "Zagon": [ { "hooks": [ { "type": "command" } ] } ], "enabled": "da" } }""", SettingsTools.Antigravity);
        Assert.Contains(bad, i => i.Contains("neznan dogodek"));
        Assert.Contains(bad, i => i.Contains("potrebuje 'command'"));
        Assert.Contains(bad, i => i.Contains("enabled"));
        Assert.Contains("Neveljaven JSON", Assert.Single(ClaudeSettings.Validate("{", SettingsTools.Antigravity)));
    }

    [Fact]
    public void Antigravity_hooks_files_are_hidden_without_the_tool_and_permissions_stay_claude_only()
    {
        using var t = new TempDir();
        var home = Path.Combine(t.Path, "home");
        Directory.CreateDirectory(home);
        Assert.Empty(AntigravityHooks.Files(null, home));

        Directory.CreateDirectory(Path.Combine(home, ".gemini"));
        var f = Assert.Single(AntigravityHooks.Files(null, home));
        Assert.Throws<InvalidOperationException>(() => ClaudeSettings.PlanPermission(f, "allow", "Read", add: true));

        var plan = ClaudeSettings.PlanSave(f, "{ \"h\": { \"Stop\": [ { \"hooks\": [ { \"type\": \"command\", \"command\": \"x\" } ] } ] } }");
        Assert.Contains(plan.Preview.Warnings, w => w.Contains("Antigravity"));
        Assert.DoesNotContain(plan.Preview.Warnings, w => w.Contains("Claude Code nastavitve"));
    }

    private sealed class NullStore : ISecretStore
    {
        public void Write(string name, string secret) { }
        public string? Read(string name) => null;
        public bool Delete(string name) => false;
    }

    private sealed class NullEnv : IUserEnvironment
    {
        public string? Get(string name) => null;
        public void Set(string name, string value) { }
    }
}
