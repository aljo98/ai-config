using System.Text.Json.Nodes;
using AiConfig.Core.Secrets;
using AiConfig.Core.Sql;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public class SqlTests
{
    private sealed class FakeStore : ISecretStore
    {
        public Dictionary<string, string> Data { get; } = [];
        public void Write(string name, string secret) => Data[name] = secret;
        public string? Read(string name) => Data.GetValueOrDefault(name);
        public bool Delete(string name) => Data.Remove(name);
    }

    private sealed class FakeEnv : IUserEnvironment
    {
        public Dictionary<string, string> Vars { get; } = [];
        public string? Get(string name) => Vars.GetValueOrDefault(name);
        public void Set(string name, string value) => Vars[name] = value;
    }

    private const string Env = """
        # Comment
        PORT=4173
        REMOTE_DATABASES=dev,prod
        REMOTE_DB_DEV_HOST=db.example.com
        REMOTE_DB_DEV_PORT=2642
        REMOTE_DB_DEV_NAME=DevDb
        REMOTE_DB_DEV_USER=dba
        REMOTE_DB_DEV_PASS='s#cret'
        REMOTE_DB_DEV_READ_ONLY=false
        REMOTE_DB_PROD_HOST=10.0.0.5
        REMOTE_DB_PROD_NAME=PROD
        REMOTE_DB_PROD_USER=ro
        REMOTE_DB_PROD_PASS=x
        REMOTE_DB_PROD_LABEL=Produkcija
        """;

    [Fact]
    public void DotEnv_parses_quotes_and_comments()
    {
        var d = DotEnv.Parse(Env + "\nexport A=1 # komentar\nB=\"dva tri\"\n");
        Assert.Equal("s#cret", d["REMOTE_DB_DEV_PASS"]);
        Assert.Equal("1", d["A"]);
        Assert.Equal("dva tri", d["B"]);
        Assert.False(d.ContainsKey("# Comment"));
    }

    [Fact]
    public void DotEnv_apply_keeps_comments_order_and_line_endings()
    {
        var text = "# glava\r\nA=1\r\nB=2\r\n";
        var res = DotEnv.Apply(text, new Dictionary<string, string?> { ["A"] = "x y", ["B"] = null, ["C"] = "3" });
        Assert.Equal("# glava\r\nA='x y'\r\nC=3\r\n", res);
    }

    [Fact]
    public void Read_matches_dbConfig_defaults()
    {
        var dbs = SqlDbConfig.Read(DotEnv.Parse(Env));
        Assert.Equal(["dev", "prod"], dbs.Select(d => d.Alias));
        var r = dbs[0];
        Assert.False(r.ReadOnly);
        Assert.True(r.HasPassword);
        var b = dbs[1];
        Assert.Equal(2642, b.Port);
        Assert.True(b.ReadOnly);
        Assert.Equal("both", b.Role);
        Assert.Equal(5, b.MaxConnections);
        Assert.Equal("Produkcija", b.Label);
    }

    [Fact]
    public void Legacy_remote_keys_are_read_for_alias_remote()
    {
        var env = DotEnv.Parse("REMOTE_DATABASES=remote\nREMOTE_DB_HOST=h\nREMOTE_DB_NAME=n\nREMOTE_DB_USER=u\nREMOTE_DB_PASS=p");
        var d = Assert.Single(SqlDbConfig.Read(env));
        Assert.Equal("h", d.Host);
        Assert.True(d.HasPassword);
    }

    [Fact]
    public void PlanUpdate_keeps_password_removes_deleted_alias_and_validates()
    {
        var env = DotEnv.Parse(Env);
        var list = SqlDbConfig.Read(env).Take(1).Select(d => d with { Label = "Dev" }).ToList();
        var up = SqlDbConfig.PlanUpdate(env, list);

        Assert.Equal("dev", up["REMOTE_DATABASES"]);
        Assert.Equal("Dev", up["REMOTE_DB_DEV_LABEL"]);
        Assert.False(up.ContainsKey("REMOTE_DB_DEV_PASS"));      // geslo ohranjeno
        Assert.Null(up["REMOTE_DB_PROD_HOST"]);                       // odstranjena baza
        Assert.Null(up["REMOTE_DB_PROD_PASS"]);

        Assert.Throws<SqlConfigException>(() => SqlDbConfig.PlanUpdate(env, [list[0] with { Alias = "Dev" }]));
        Assert.Throws<SqlConfigException>(() => SqlDbConfig.PlanUpdate(env, [list[0], list[0]]));
        Assert.Throws<SqlConfigException>(() => SqlDbConfig.PlanUpdate(env, [new SqlDatabase { Alias = "nova", Host = "h", Name = "n", User = "u" }]));
        Assert.Throws<SqlConfigException>(() => SqlDbConfig.PlanUpdate(env, [list[0] with { NewPassword = "a;b" }]));
        Assert.Throws<SqlConfigException>(() => SqlDbConfig.PlanUpdate(env, [list[0] with { Port = 70000 }]));
        Assert.Throws<SqlConfigException>(() => SqlDbConfig.PlanUpdate(env, [list[0] with { Host = "a b" }]));
    }

    [Fact]
    public void McpEnvSource_in_repo_file_keeps_passwords_out_of_file()
    {
        using var t = new TempDir();
        t.Write(".vscode/mcp.json", """
        { "servers": { "sql-anywhere": { "command": "node", "args": ["mcp-sqlanywhere/dist/index.js"], "env": {
            "LOCAL_LARA_DB_HOST": "localhost",
            "REMOTE_DATABASES": "dev",
            "REMOTE_DB_DEV_HOST": "h", "REMOTE_DB_DEV_NAME": "n", "REMOTE_DB_DEV_USER": "u",
            "REMOTE_DB_DEV_PASS": "${env:MOJE_GESLO}" } } } }
        """);
        var target = new VsCodeTarget(t.Path);
        var store = new FakeStore(); var userEnv = new FakeEnv();
        var src = Assert.Single(SqlSources.Discover(null, [target], store, userEnv, Path.Combine(t.Path, "none.json")));
        Assert.IsType<McpEnvSource>(src);
        Assert.Equal("VS Code · mcp-sqlanywhere", src.Instance);

        var env = src.ReadEnv();
        var list = SqlDbConfig.Read(env).Select(d => d with { NewPassword = "p1" })
            .Append(new SqlDatabase { Alias = "nova", Host = "h2", Name = "n2", User = "u2", NewPassword = "p2" }).ToList();
        var plan = src.Plan(SqlDbConfig.PlanUpdate(env, list));
        Assert.Empty(store.Data); // nič pred potrditvijo
        plan.Commit(new BackupStore(Path.Combine(t.Path, "_b")));

        var raw = target.RawEntry("sql-anywhere")!["env"]!.AsObject();
        Assert.Equal("${env:MOJE_GESLO}", raw["REMOTE_DB_DEV_PASS"]!.ToString());       // obstoječi sklic ostane
        Assert.Equal("${env:REMOTE_DB_NOVA_PASS}", raw["REMOTE_DB_NOVA_PASS"]!.ToString()); // nov sklic
        Assert.Equal("localhost", raw["LOCAL_LARA_DB_HOST"]!.ToString());                   // drugi ključi nedotaknjeni
        Assert.Equal("p1", store.Data["MOJE_GESLO"]);
        Assert.Equal("p2", userEnv.Vars["REMOTE_DB_NOVA_PASS"]);
        Assert.DoesNotContain("p1", File.ReadAllText(target.FilePath));
        Assert.DoesNotContain("p2", File.ReadAllText(target.FilePath));
    }

    [Fact]
    public void McpEnvSource_in_private_file_writes_literal()
    {
        using var t = new TempDir();
        var file = t.Write("claude_desktop_config.json", """
        { "mcpServers": { "sql": { "command": "node", "args": ["D:/x/mcp-sqlanywhere-claude/dist/index.js"], "env": { "REMOTE_DATABASES": "" } } } }
        """);
        var target = new ClaudeDesktopTarget(file);
        var src = Assert.Single(SqlSources.Discover(null, [target], new FakeStore(), new FakeEnv(), Path.Combine(t.Path, "none.json")));
        Assert.Equal("Claude Desktop · mcp-sqlanywhere-claude", src.Instance);
        var plan = src.Plan(SqlDbConfig.PlanUpdate(src.ReadEnv(), [new SqlDatabase { Alias = "a", Host = "h", Name = "n", User = "u", NewPassword = "pw" }]));
        plan.Commit(new BackupStore(Path.Combine(t.Path, "_b")));
        Assert.Equal("pw", target.RawEntry("sql")!["env"]!["REMOTE_DB_A_PASS"]!.ToString());
    }

    [Fact]
    public void PlanUpdate_noop_is_empty_even_with_legacy_keys()
    {
        var env = DotEnv.Parse(Env + "\nREMOTE_DATABASES=dev,prod,remote\nREMOTE_DB_HOST=h\nREMOTE_DB_NAME=n\nREMOTE_DB_USER=u\nREMOTE_DB_PASS=p");
        var up = SqlDbConfig.Effective(env, SqlDbConfig.PlanUpdate(env, SqlDbConfig.Read(env)));
        Assert.Empty(up);

        var changed = SqlDbConfig.Read(env).Select(d => d.Alias == "remote" ? d with { Host = "nov" } : d).ToList();
        var up2 = SqlDbConfig.Effective(env, SqlDbConfig.PlanUpdate(env, changed));
        Assert.Equal("nov", Assert.Single(up2).Value);
        Assert.Equal("REMOTE_DB_REMOTE_HOST", up2.Keys.Single());
    }

    [Fact]
    public async Task Incomplete_entry_test_fails_cleanly()
    {
        var r = await OdbcTester.TestAsync(new SqlDatabase { Alias = "remote" }, null);
        Assert.False(r.Success);
        Assert.Contains("nedokončan", r.Error);
    }

    [Fact]
    public void Connection_string_matches_mcp_builder()
    {
        var db = new SqlDatabase { Host = "db.example.com", Port = 2642, Name = "PROD", User = "ro" };
        var cs = OdbcTester.BuildConnectionString(db, "pw", 7);
        Assert.Equal("Driver={SQL Anywhere 17};ENG=ASALIN17;CommLinks=TCPIP{Host=db.example.com;Port=2642;DoBroadcast=NONE};DBN=PROD;UID=ro;PWD=pw;CHARSET=UTF-8;ConnectionTimeout=7", cs);
        Assert.Contains("PWD=••••••", OdbcTester.Masked(cs));

        var local = OdbcTester.BuildConnectionString(db with { Host = "LOCAL_DB_SERVER", Engine = "X" }, "pw");
        Assert.Contains("ServerName=LOCAL_DB_SERVER", local);
        Assert.DoesNotContain("ENG=", local);
    }

    [Fact]
    public async Task Odbc_missing_driver_is_reported_without_password()
    {
        var r = await OdbcTester.TestAsync(new SqlDatabase { Host = "127.0.0.1", Port = 1, Name = "n", User = "u", Driver = "Ne Obstaja 99" }, "tajno-geslo", 3);
        Assert.False(r.Success);
        Assert.DoesNotContain("tajno-geslo", r.Error);
        Assert.DoesNotContain("tajno-geslo", r.ConnectionString);
    }

    private const string MiniMaxJson = """
        {
          "mcpServers": {
            "sql-anywhere": {
              "type": "stdio", "enabled": true, "configured": true, "builtin": false,
              "command": "node", "args": ["C:/mcp/mcp-sqlanywhere/dist/index.js"],
              "env": { "REMOTE_DATABASES": "dev", "REMOTE_DB_DEV_HOST": "db.example.com", "REMOTE_DB_DEV_PASS": "geslo-mm" }
            }
          }
        }
        """;

    [Fact]
    public void MiniMax_and_Antigravity_sources_are_discovered()
    {
        using var t = new TempDir();
        var mm = new MiniMaxTarget(t.Write(".minimax/mcp.json", MiniMaxJson));
        var ag = new AntigravityTarget(t.Write(".gemini/config/mcp_config.json", MiniMaxJson.Replace("sql-anywhere\"", "sql\"")));
        var list = SqlSources.Discover(null, [mm, ag], new FakeStore(), new FakeEnv(), Path.Combine(t.Path, "none.json"));
        Assert.Contains(list, s => s.DisplayName == "MiniMax Agent → sql-anywhere" && s.Instance.StartsWith("MiniMax Agent"));
        Assert.Contains(list, s => s.DisplayName == "Antigravity → sql" && s.Instance.StartsWith("Antigravity"));
        Assert.Equal("geslo-mm", list[0].ReadEnv()["REMOTE_DB_DEV_PASS"]);
    }

    [Fact]
    public void AddInstance_copies_to_private_target_and_strips_minimax_fields()
    {
        using var t = new TempDir();
        var mm = new MiniMaxTarget(t.Write(".minimax/mcp.json", MiniMaxJson));
        var claude = new ClaudeCodeUserTarget(t.Write(".claude.json", """{ "numStartups": 3, "mcpServers": {} }"""));
        var src = SqlSources.Discover(null, [mm], new FakeStore(), new FakeEnv(), Path.Combine(t.Path, "none.json")).Single();

        var plan = SqlSources.PlanAddInstance(src, claude, "sql-anywhere", new FakeStore(), new FakeEnv());
        Assert.DoesNotContain("geslo-mm", plan.Preview.MaskedDiff);
        plan.Commit(new BackupStore(Path.Combine(t.Path, "_b")));

        var e = claude.RawEntry("sql-anywhere")!;
        Assert.Null(e["enabled"]);
        Assert.Null(e["builtin"]);
        Assert.Equal("node", e["command"]!.ToString());
        Assert.Equal("geslo-mm", e["env"]!["REMOTE_DB_DEV_PASS"]!.ToString());
        Assert.Contains("numStartups", File.ReadAllText(claude.FilePath));
    }

    [Fact]
    public void AddInstance_to_repo_file_moves_password_and_minimax_new_entry_gets_flags()
    {
        using var t = new TempDir();
        var claude = new ClaudeCodeUserTarget(t.Write(".claude.json", MiniMaxJson));
        var vs = new VsCodeTarget(t.Path);
        var store = new FakeStore(); var env = new FakeEnv();
        var src = SqlSources.Discover(null, [claude], store, env, Path.Combine(t.Path, "none.json")).Single();

        SqlSources.PlanAddInstance(src, vs, "sql-anywhere", store, env).Commit(new BackupStore(Path.Combine(t.Path, "_b")));
        Assert.DoesNotContain("geslo-mm", File.ReadAllText(vs.FilePath));
        Assert.StartsWith("${env:", vs.RawEntry("sql-anywhere")!["env"]!["REMOTE_DB_DEV_PASS"]!.ToString());
        Assert.Contains("geslo-mm", store.Data.Values);

        var mm = new MiniMaxTarget(Path.Combine(t.Path, "mm", "mcp.json"));
        var claudeOnly = new ClaudeCodeUserTarget(t.Write("c2.json", """{ "mcpServers": { "sql-anywhere": { "command": "node", "args": ["x/mcp-sqlanywhere/i.js"], "env": {} } } }"""));
        var src2 = SqlSources.Discover(null, [claudeOnly], store, env, Path.Combine(t.Path, "none.json")).Single();
        SqlSources.PlanAddInstance(src2, mm, "sql-anywhere", store, env).Commit(new BackupStore(Path.Combine(t.Path, "_b")));
        var e = mm.RawEntry("sql-anywhere")!;
        Assert.Equal("stdio", e["type"]!.ToString());
        Assert.True(e["enabled"]!.GetValue<bool>());
    }
}
