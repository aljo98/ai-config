using System.Text.Json.Nodes;
using AiConfig.Core.Mcp;
using AiConfig.Core.Secrets;
using AiConfig.Core.Targets;
using AiConfig.Core.Text;
using Xunit;

namespace AiConfig.Tests;

public class WriterTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static BackupStore Backups(TempDir t, int keep = 30) => new(Path.Combine(t.Path, "_backups"), keep);

    [Fact]
    public void Upsert_touches_only_mcpServers_and_keeps_key_order()
    {
        using var t = new TempDir();
        var file = t.Write(".claude.json", """
        {
          "numStartups": 3,
          "mcpServers": {
            "a": { "command": "x" },
            "b": { "command": "y" }
          },
          "projects": { "D:/p": { "allowedTools": ["Bash"] } },
          "userID": "abc"
        }
        """);
        var target = new ClaudeCodeUserTarget(file);
        var plan = ConfigWriter.Plan(target, [new McpEdit.Upsert("a", Obj("""{ "command": "z" }""")), new McpEdit.Upsert("c", Obj("""{ "url": "http://h" }"""))]);
        ConfigWriter.Commit(plan, Backups(t));

        var root = Obj(File.ReadAllText(file));
        Assert.Equal(["numStartups", "mcpServers", "projects", "userID"], root.Select(kv => kv.Key));
        Assert.Equal(["a", "b", "c"], root["mcpServers"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("z", root["mcpServers"]!["a"]!["command"]!.ToString());
        Assert.Equal("Bash", root["projects"]!["D:/p"]!["allowedTools"]![0]!.ToString());
        Assert.Equal("abc", root["userID"]!.ToString());
    }

    [Fact]
    public void Remove_and_diff_summary()
    {
        using var t = new TempDir();
        t.Write(".mcp.json", """{ "mcpServers": { "a": { "command": "x" }, "b": { "command": "y" } } }""");
        var target = new ClaudeCodeProjectFileTarget(t.Path);
        var plan = ConfigWriter.Plan(target, [new McpEdit.Remove("a")]);
        Assert.Equal(DiffKind.Removed, plan.Diff.Entries.Single(e => e.Name == "a").Kind);
        Assert.Contains("- ", plan.MaskedDiff);
        ConfigWriter.Commit(plan, Backups(t));
        Assert.Equal(["b"], target.Load().Servers.Select(s => s.Name));
    }

    [Fact]
    public void New_file_is_created_without_backup()
    {
        using var t = new TempDir();
        var target = new VsCodeTarget(t.Path);
        var plan = ConfigWriter.Plan(target, [new McpEdit.Upsert("n", Obj("""{ "type": "stdio", "command": "node" }"""))]);
        Assert.Contains(plan.Warnings, w => w.Contains("ustvarjena"));
        var res = ConfigWriter.Commit(plan, Backups(t));
        Assert.Null(res.BackupPath);
        Assert.Equal("n", Assert.Single(target.Load().Servers).Name);
        Assert.Empty(Directory.GetFiles(Path.Combine(t.Path, ".vscode"), "*.tmp"));
    }

    [Fact]
    public void ProjectState_writes_into_existing_key_or_creates_forward_slash_key()
    {
        using var t = new TempDir();
        var file = t.Write(".claude.json", """{ "projects": { "D:\\Proj": { "allowedTools": [] } } }""");
        ConfigWriter.Commit(ConfigWriter.Plan(new ClaudeCodeProjectStateTarget(@"D:\Proj", file),
            [new McpEdit.Upsert("x", Obj("""{ "command": "c" }"""))]), Backups(t));
        var root = Obj(File.ReadAllText(file));
        Assert.Equal("c", root["projects"]!["D:\\Proj"]!["mcpServers"]!["x"]!["command"]!.ToString());
        Assert.NotNull(root["projects"]!["D:\\Proj"]!["allowedTools"]);

        ConfigWriter.Commit(ConfigWriter.Plan(new ClaudeCodeProjectStateTarget(@"E:\Novo\", file),
            [new McpEdit.Upsert("y", Obj("""{ "command": "d" }"""))]), Backups(t));
        root = Obj(File.ReadAllText(file));
        Assert.Equal("d", root["projects"]!["E:/Novo"]!["mcpServers"]!["y"]!["command"]!.ToString());
    }

    [Fact]
    public void Warnings_for_jsonc_and_plaintext_secrets_in_repo_file()
    {
        using var t = new TempDir();
        t.Write(".vscode/mcp.json", """
        { // komentar
          "servers": { "s": { "command": "node", "env": { "API_TOKEN": "odprto" }, }, },
        }
        """);
        var plan = ConfigWriter.Plan(new VsCodeTarget(t.Path), [new McpEdit.Upsert("t", Obj("""{ "command": "x" }"""))]);
        Assert.Contains(plan.Warnings, w => w.Contains("komentarje"));
        Assert.Contains(plan.Warnings, w => w.Contains("env.API_TOKEN"));
        Assert.DoesNotContain("odprto", plan.MaskedDiff);
    }

    [Fact]
    public void Commit_merges_when_file_changed_after_plan()
    {
        using var t = new TempDir();
        var file = t.Write(".claude.json", """{ "numStartups": 1, "mcpServers": {} }""");
        var target = new ClaudeCodeUserTarget(file);
        var plan = ConfigWriter.Plan(target, [new McpEdit.Upsert("a", Obj("""{ "command": "x" }"""))]);

        // Medtem Claude Code zapiše svoje polje.
        File.WriteAllText(file, """{ "numStartups": 2, "mcpServers": {}, "nov": true }""");
        var res = ConfigWriter.Commit(plan, Backups(t));

        Assert.True(res.Merged);
        var root = Obj(File.ReadAllText(file));
        Assert.Equal(2, root["numStartups"]!.GetValue<int>());
        Assert.True(root["nov"]!.GetValue<bool>());
        Assert.NotNull(root["mcpServers"]!["a"]);
        Assert.Contains("\"numStartups\": 2", File.ReadAllText(res.BackupPath!));
    }

    [Fact]
    public void Line_endings_and_trailing_newline_are_preserved()
    {
        using var t = new TempDir();
        var file = t.Write(".mcp.json", "{\r\n  \"mcpServers\": {}\r\n}\r\n");
        ConfigWriter.Commit(ConfigWriter.Plan(new ClaudeCodeProjectFileTarget(t.Path),
            [new McpEdit.Upsert("a", Obj("""{ "command": "x" }"""))]), Backups(t));
        var text = File.ReadAllText(file);
        Assert.Contains("\r\n", text);
        Assert.DoesNotContain("\r\r", text);
        Assert.EndsWith("}\r\n", text);
        Assert.Contains("\n  \"mcpServers\"", text);
    }

    [Fact]
    public void Backups_restore_is_reversible_and_pruned()
    {
        using var t = new TempDir();
        var file = t.Write("cfg.json", "v1");
        var store = Backups(t, keep: 2);
        store.Create("x", file);
        File.WriteAllText(file, "v2"); store.Create("x", file);
        File.WriteAllText(file, "v3"); store.Create("x", file);
        File.WriteAllText(file, "v4");

        var list = store.List();
        Assert.Equal(2, list.Count); // najstarejša (v1) odstranjena
        Assert.Equal("v3", File.ReadAllText(list[0].BackupPath));

        store.Restore(list[1]); // v2
        Assert.Equal("v2", File.ReadAllText(file));
        Assert.Equal("v4", File.ReadAllText(store.List()[0].BackupPath)); // stanje pred obnovo shranjeno
    }

    [Fact]
    public void Unmask_restores_untouched_masked_values_only()
    {
        var raw = Obj("""
        { "command": "node", "args": ["--token=abc", "x"],
          "env": { "DB_PASS": "geslo", "API_KEY": "k1", "HOST": "h" },
          "url": "https://u:p@host/x" }
        """);
        var masked = Obj(SecretMask.MaskedJson(McpServerDef.FromJson("s", raw)));
        masked["env"]!["API_KEY"] = "novi";
        masked["env"]!["HOST"] = "h2";
        var res = SecretMask.Unmask(masked, raw);

        Assert.Equal("geslo", res["env"]!["DB_PASS"]!.ToString());
        Assert.Equal("novi", res["env"]!["API_KEY"]!.ToString());
        Assert.Equal("h2", res["env"]!["HOST"]!.ToString());
        Assert.Equal("--token=abc", res["args"]![0]!.ToString());
        Assert.Equal("https://u:p@host/x", res["url"]!.ToString());
    }

    [Fact]
    public void Placeholders_convert_between_vscode_and_claude_code()
    {
        using var t = new TempDir();
        var vs = new VsCodeTarget(t.Path);
        var cc = new ClaudeCodeProjectFileTarget(t.Path);
        var desktop = new ClaudeDesktopTarget(Path.Combine(t.Path, "d.json"));

        var (toCc, w1) = PlaceholderConverter.Convert(Obj("""{ "command": "node", "args": ["${workspaceFolder}/a.js"], "env": { "K": "${env:API_KEY}" } }"""), cc);
        Assert.Equal("${API_KEY}", toCc["env"]!["K"]!.ToString());
        Assert.Contains(w1, w => w.Contains("workspaceFolder"));

        var (toVs, _) = PlaceholderConverter.Convert(Obj("""{ "env": { "K": "${API_KEY:-x}", "H": "Bearer ${TOK}" } }"""), vs);
        Assert.Equal("${env:API_KEY}", toVs["env"]!["K"]!.ToString());
        Assert.Equal("Bearer ${env:TOK}", toVs["env"]!["H"]!.ToString());

        var (_, w3) = PlaceholderConverter.Convert(Obj("""{ "env": { "K": "${env:API_KEY}" } }"""), desktop);
        Assert.Contains(w3, w => w.Contains("ne razreši"));
    }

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

    [Fact]
    public void SecretMover_prepare_is_side_effect_free_then_persists()
    {
        using var t = new TempDir();
        var target = new VsCodeTarget(t.Path);
        var raw = Obj("""{ "command": "node", "env": { "API_KEY": "tajno", "HOST": "h", "DB_PASS": "${env:X}" }, "headers": { "Authorization": "Bearer q" } }""");
        var def = McpServerDef.FromJson("example-api", raw);
        var moves = SecretMover.Find(def);
        Assert.Equal(["EXAMPLE_API_API_KEY", "EXAMPLE_API_AUTHORIZATION"], moves.Select(m => m.VarName));

        var store = new FakeStore(); var env = new FakeEnv();
        var (entry, values) = SecretMover.Prepare(target, raw, moves, env);
        Assert.Empty(store.Data);
        Assert.Empty(env.Vars);
        Assert.Equal("${env:EXAMPLE_API_API_KEY}", entry["env"]!["API_KEY"]!.ToString());
        Assert.Equal("${env:EXAMPLE_API_AUTHORIZATION}", entry["headers"]!["Authorization"]!.ToString());
        Assert.Equal("tajno", raw["env"]!["API_KEY"]!.ToString());

        SecretMover.Persist(values, store, env);
        Assert.Equal("tajno", store.Data["EXAMPLE_API_API_KEY"]);
        Assert.Equal("Bearer q", env.Vars["EXAMPLE_API_AUTHORIZATION"]);
    }

    [Fact]
    public void SecretMover_refuses_conflicting_user_variable()
    {
        using var t = new TempDir();
        var raw = Obj("""{ "command": "node", "env": { "API_KEY": "tajno" } }""");
        var env = new FakeEnv();
        env.Vars["S_API_KEY"] = "drugo";
        var moves = SecretMover.Find(McpServerDef.FromJson("s", raw));
        Assert.Throws<InvalidOperationException>(() => SecretMover.Prepare(new VsCodeTarget(t.Path), raw, moves, env));
    }

    [Fact]
    public void LineDiff_marks_changes_with_context()
    {
        var d = LineDiff.Unified("a\nb\nc\nd", "a\nB\nc\nd\ne", context: 1);
        Assert.Contains("- b", d);
        Assert.Contains("+ B", d);
        Assert.Contains("+ e", d);
        Assert.Equal("(brez sprememb)", LineDiff.Unified("x", "x"));
    }

    [Fact]
    public void WindowsCredentialStore_roundtrip()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new WindowsCredentialStore();
        var name = "test-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Null(store.Read(name));
            store.Write(name, "šifra-123");
            Assert.Equal("šifra-123", store.Read(name));
        }
        finally
        {
            store.Delete(name);
        }
        Assert.Null(store.Read(name));
    }
}
