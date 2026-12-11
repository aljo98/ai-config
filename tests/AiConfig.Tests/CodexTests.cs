using AiConfig.Core.Mcp;
using AiConfig.Core.Secrets;
using AiConfig.Core.Sql;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public class CodexTests
{
    private const string Toml = """
        model = "gpt-5"   # komentar

        [features]
        x = true

        [mcp_servers.node_repl]
        command = "node"
        args = [
          'C:\tools\repl.js',
          "--flag",
        ]
        env = { A = "1", "B C" = 'dva' }

        [mcp_servers.sql-anywhere]
        command = "node"
        args = ['c:\tools\mcp-sqlanywhere\dist\index.js']
        startup_timeout_sec = 60

        [mcp_servers.sql-anywhere.env]
        REMOTE_DATABASES = "dev"
        REMOTE_DB_DEV_HOST = "db.example.com"
        REMOTE_DB_DEV_NAME = "PROD"
        REMOTE_DB_DEV_USER = "u"
        REMOTE_DB_DEV_PASS = "p\"#x"

        [projects.'c:\work\app']
        trust_level = "trusted"
        """;

    [Fact]
    public void Parses_servers_arrays_inline_tables_and_strings()
    {
        var servers = MiniToml.McpServers(Toml);
        Assert.Equal(["node_repl", "sql-anywhere"], servers.Keys.Order());
        var repl = McpServerDef.FromJson("node_repl", servers["node_repl"]);
        Assert.Equal([@"C:\tools\repl.js", "--flag"], repl.Args);
        Assert.Equal("dva", repl.Env["B C"]);
        var sql = McpServerDef.FromJson("sql-anywhere", servers["sql-anywhere"]);
        Assert.Equal(@"c:\tools\mcp-sqlanywhere\dist\index.js", sql.Args[0]);
        Assert.Equal("p\"#x", sql.Env["REMOTE_DB_DEV_PASS"]);
        Assert.True(SqlSources.IsSqlAnywhere(sql));
    }

    [Fact]
    public void ApplyEnv_edits_only_env_lines_and_keeps_rest()
    {
        var res = MiniToml.ApplyEnv(Toml, "sql-anywhere", new Dictionary<string, string?>
        {
            ["REMOTE_DB_DEV_NAME"] = "DevDb",
            ["REMOTE_DB_DEV_USER"] = null,
            ["REMOTE_DB_DEV_LABEL"] = "Dev \\ test",
        });
        Assert.Contains("REMOTE_DB_DEV_NAME = \"DevDb\"", res);
        Assert.DoesNotContain("REMOTE_DB_DEV_USER", res);
        Assert.Contains("REMOTE_DB_DEV_LABEL = \"Dev \\\\ test\"", res);
        Assert.Contains("model = \"gpt-5\"   # komentar", res);
        Assert.Contains("[projects.'c:\\work\\app']", res);
        Assert.Contains("startup_timeout_sec = 60", res);
        // nova vrstica je v env tabeli, pred naslednjo glavo
        Assert.True(res.IndexOf("REMOTE_DB_DEV_LABEL", StringComparison.Ordinal) < res.IndexOf("[projects.", StringComparison.Ordinal));
        var env = MiniToml.McpServers(res)["sql-anywhere"]["env"]!;
        Assert.Equal("Dev \\ test", env["REMOTE_DB_DEV_LABEL"]!.ToString());
        Assert.Equal("p\"#x", env["REMOTE_DB_DEV_PASS"]!.ToString());
    }

    [Fact]
    public void ApplyEnv_creates_env_table_or_refuses_inline()
    {
        var t = "[mcp_servers.x]\ncommand = \"node\"\n\n[other]\na = 1\n";
        var res = MiniToml.ApplyEnv(t, "x", new Dictionary<string, string?> { ["K"] = "v" });
        Assert.Contains("[mcp_servers.x.env]\nK = \"v\"", res);
        Assert.True(res.IndexOf("[mcp_servers.x.env]", StringComparison.Ordinal) < res.IndexOf("[other]", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => MiniToml.ApplyEnv(Toml, "node_repl", new Dictionary<string, string?> { ["A"] = "2" }));
    }

    [Fact]
    public void Codex_source_edits_databases_with_backup_and_masked_preview()
    {
        using var t = new TempDir();
        var path = t.Write(".codex/config.toml", Toml);
        var codex = new CodexTarget(path);
        var src = Assert.IsType<TomlEnvSource>(Assert.Single(SqlSources.Discover(null, [codex], new NullStore(), new NullEnv(), Path.Combine(t.Path, "none.json"))));
        Assert.Contains("ChatGPT / Codex", src.Instance);
        Assert.Contains("mcp-sqlanywhere", src.Instance);

        var env = src.ReadEnv();
        var db = Assert.Single(SqlDbConfig.Read(env));
        Assert.Equal("PROD", db.Name);
        Assert.Equal("p\"#x", src.Resolve(SqlDbConfig.Get(env, "dev", "PASS")!));

        var plan = src.Plan(SqlDbConfig.PlanUpdate(env, [db with { Label = "Dev" }]));
        Assert.True(plan.Preview.HasChanges);
        Assert.DoesNotContain("p\\\"#x", plan.Preview.MaskedDiff);
        Assert.NotNull(plan.Commit(new BackupStore(Path.Combine(t.Path, "_b"))).BackupPath);
        Assert.Equal("Dev", SqlDbConfig.Read(src.ReadEnv())[0].Label);
        Assert.False(src.Plan(SqlDbConfig.PlanUpdate(src.ReadEnv(), SqlDbConfig.Read(src.ReadEnv()))).Preview.HasChanges);
    }

    [Fact]
    public void Discovery_includes_other_claude_projects_and_new_desktop_location()
    {
        using var t = new TempDir();
        var cj = t.Write(".claude.json", """
            { "projects": {
              "D:/Drugo": { "mcpServers": { "sql": { "command": "node", "args": ["x/mcp-sqlanywhere-claude/dist/index.js"], "env": { "REMOTE_DATABASES": "" } } } },
              "D:/Prazno": { "allowedTools": [] } } }
            """);
        var sources = SqlSources.Discover(null, [], new NullStore(), new NullEnv(), cj);
        var s = Assert.Single(sources);
        Assert.Contains("D:/Drugo", s.Instance);
        Assert.Contains("mcp-sqlanywhere-claude", s.Instance);

        Assert.Contains(ClaudeDesktopTarget.CandidatePaths(), p => p.Contains("Claude-Data") || !Directory.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data")));
    }

    [Fact]
    public void DetectProjectDir_walks_up_to_repo_root()
    {
        using var t = new TempDir();
        t.Write("repo/.vscode/mcp.json", "{}");
        var deep = Path.Combine(t.Path, "repo", "tools", "app", "bin");
        Directory.CreateDirectory(deep);
        Assert.Equal(Path.Combine(t.Path, "repo"), TargetCatalog.DetectProjectDir(deep));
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
