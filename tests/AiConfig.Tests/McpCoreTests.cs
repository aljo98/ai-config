using System.Text.Json.Nodes;
using AiConfig.Core.Mcp;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public class McpCoreTests
{
    private static McpServerDef Def(string json, string name = "s") => McpServerDef.FromJson(name, (JsonObject)JsonNode.Parse(json)!);

    [Fact]
    public void Diff_lists_changed_fields_including_env_keys()
    {
        var a = Def("""{ "command": "node", "args": ["a"], "env": { "X": "1", "Y": "2" } }""");
        var b = Def("""{ "command": "node", "args": ["b"], "env": { "X": "1", "Z": "3" } }""");
        Assert.Equal(["args", "env.Y", "env.Z"], McpDiff.ChangedFields(a, b));
        Assert.Empty(McpDiff.ChangedFields(a, a));
    }

    [Fact]
    public void Transport_is_inferred_from_url_when_type_missing()
    {
        Assert.Equal(McpTransport.Http, Def("""{ "url": "http://x" }""").Transport);
        Assert.Equal(McpTransport.Stdio, Def("""{ "command": "x" }""").Transport);
        Assert.Equal(McpTransport.Http, Def("""{ "type": "streamable-http", "url": "http://x" }""").Transport);
    }

    [Fact]
    public void Mask_hides_secrets_but_keeps_placeholders()
    {
        var d = Def("""
        { "command": "node",
          "args": ["--api-key=abc123", "--password", "geslo", "--host", "srv", "--token=${env:TOK}"],
          "env": { "DB_PASS": "geslo", "DB_HOST": "localhost", "API_KEY": "${env:EXAMPLE_KEY}" },
          "headers": { "Authorization": "Bearer xyz" },
          "url": "https://user:pw@host/mcp" }
        """);
        var json = SecretMask.MaskedJson(d);
        Assert.DoesNotContain("abc123", json);
        Assert.DoesNotContain("\"geslo\"", json);
        Assert.DoesNotContain("xyz", json);
        Assert.DoesNotContain("user:pw", json);
        Assert.Contains("localhost", json);
        Assert.Contains("srv", json);
        Assert.Contains("${env:EXAMPLE_KEY}", json);
        Assert.Contains("--token=${env:TOK}", json);
        // Izvirnik ostane nespremenjen
        Assert.Equal("geslo", d.Env["DB_PASS"]);
    }

    [Fact]
    public void Inventory_groups_by_name_and_flags_differences()
    {
        using var t = new TempDir();
        t.Write(".mcp.json", """{ "mcpServers": { "a": { "command": "node", "args": ["1"] }, "b": { "command": "x" } } }""");
        t.Write(".vscode/mcp.json", """{ "servers": { "a": { "command": "node", "args": ["2"] }, "b": { "command": "x" } } }""");
        IConfigTarget[] targets = [new ClaudeCodeProjectFileTarget(t.Path), new VsCodeTarget(t.Path)];
        var inv = McpInventory.Build(targets.Select(x => (x, x.Load())));

        Assert.Equal(2, inv.Count);
        Assert.True(inv.Single(i => i.Name == "a").Differs);
        Assert.False(inv.Single(i => i.Name == "b").Differs);
        Assert.Equal(2, inv.Single(i => i.Name == "b").Occurrences.Count);
    }

    [Fact]
    public void Placeholders_resolve_env_default_and_workspace()
    {
        Environment.SetEnvironmentVariable("AICFG_TEST_VAR", "vrednost");
        var un = new List<string>();
        Assert.Equal("vrednost", StdioMcpTester.ResolvePlaceholders("${env:AICFG_TEST_VAR}", null, un));
        Assert.Equal("vrednost", StdioMcpTester.ResolvePlaceholders("${AICFG_TEST_VAR}", null, un));
        Assert.Equal("privzeto", StdioMcpTester.ResolvePlaceholders("${AICFG_MISSING_X:-privzeto}", null, un));
        Assert.Equal(@"D:\ws/x", StdioMcpTester.ResolvePlaceholders("${workspaceFolder}/x", @"D:\ws", un));
        Assert.Empty(un);

        StdioMcpTester.ResolvePlaceholders("${input:geslo} ${AICFG_MISSING_Y}", null, un);
        Assert.Equal(["${input:geslo}", "${AICFG_MISSING_Y}"], un);
    }

    [Fact]
    public void ResolveExecutable_finds_cmd_via_pathext()
    {
        Assert.NotNull(StdioMcpTester.ResolveExecutable("cmd"));
        Assert.Null(StdioMcpTester.ResolveExecutable("ta-ukaz-ne-obstaja-123"));
    }
}

public class StdioTesterTests
{
    private static readonly string Script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-mcp.js");
    private static bool HasNode => StdioMcpTester.ResolveExecutable("node") is not null;

    private static McpServerDef Fake(string mode = "") => new()
    {
        Name = "fake",
        Command = "node",
        Args = [Script],
        Env = new Dictionary<string, string> { ["FAKE_MODE"] = mode },
    };

    [Fact]
    public async Task Lists_all_tool_pages_and_ignores_non_json_stdout()
    {
        if (!HasNode) return; // brez Node okolja test preskočimo
        var r = await StdioMcpTester.TestAsync(Fake(), timeout: TimeSpan.FromSeconds(20));
        Assert.True(r.Success, r.Error + "\n" + r.Stderr);
        Assert.Equal("fake-mcp", r.ServerName);
        Assert.Equal("1.2.3", r.ServerVersion);
        Assert.Equal(StdioMcpTester.ProtocolVersion, r.ProtocolVersion);
        Assert.Equal(["prvo", "drugo", "tretje"], r.Tools);
        Assert.Contains("fake-mcp zagnan", r.Stderr);
    }

    [Fact]
    public async Task Reports_process_exit()
    {
        if (!HasNode) return;
        var r = await StdioMcpTester.TestAsync(Fake("crash"), timeout: TimeSpan.FromSeconds(20));
        Assert.False(r.Success);
        Assert.Contains("končal", r.Error);
        Assert.Contains("fake crash", r.Stderr);
    }

    [Fact]
    public async Task Reports_jsonrpc_error()
    {
        if (!HasNode) return;
        var r = await StdioMcpTester.TestAsync(Fake("error"), timeout: TimeSpan.FromSeconds(20));
        Assert.False(r.Success);
        Assert.Contains("zavrnjeno", r.Error);
    }

    [Fact]
    public async Task Unresolved_input_placeholder_fails_before_start()
    {
        var r = await StdioMcpTester.TestAsync(new McpServerDef { Name = "x", Command = "node", Args = ["${input:pw}"] });
        Assert.False(r.Success);
        Assert.Contains("${input:pw}", r.Error);
        Assert.Null(r.ResolvedCommand);
    }

    [Fact]
    public async Task Stdio_tester_rejects_http()
    {
        var r = await StdioMcpTester.TestAsync(new McpServerDef { Name = "h", Transport = McpTransport.Http, Url = "http://x" });
        Assert.False(r.Success);
    }
}
