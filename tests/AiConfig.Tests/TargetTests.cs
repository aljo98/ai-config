using AiConfig.Core.Mcp;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("aicfg-").FullName;
    public string Write(string rel, string content)
    {
        var full = System.IO.Path.Combine(Path, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}

public class TargetTests
{
    [Fact]
    public void ClaudeCodeUser_reads_top_level_mcpServers_only()
    {
        using var t = new TempDir();
        var file = t.Write(".claude.json", """
        {
          "numStartups": 3,
          "mcpServers": {
            "zeta": { "command": "node", "args": ["z.js"], "env": { "API_KEY": "skrivno" } },
            "alfa": { "type": "http", "url": "http://localhost:5000/mcp" }
          },
          "projects": { "D:/x": { "mcpServers": { "lokalni": { "command": "x" } } } }
        }
        """);
        var s = new ClaudeCodeUserTarget(file).Load();

        Assert.True(s.Exists);
        Assert.Null(s.Error);
        Assert.Equal(["alfa", "zeta"], s.Servers.Select(x => x.Name));
        Assert.Equal(McpTransport.Http, s.Servers[0].Transport);
        Assert.Equal("skrivno", s.Servers[1].Env["API_KEY"]);
    }

    [Theory]
    [InlineData(@"D:\Proj\App")]
    [InlineData("d:/proj/app/")]
    public void ProjectState_matches_project_key_regardless_of_slashes_and_case(string dir)
    {
        using var t = new TempDir();
        var file = t.Write(".claude.json", """
        { "projects": {
            "D:\\Proj\\App": { "allowedTools": [] },
            "D:/Proj/App": { "mcpServers": { "imap": { "command": "node", "args": ["imap.js"] } } },
            "D:/Other": { "mcpServers": { "drugo": { "command": "y" } } }
        } }
        """);
        var s = new ClaudeCodeProjectStateTarget(dir, file).Load();
        Assert.Equal("imap", Assert.Single(s.Servers).Name);
    }

    [Fact]
    public void VsCode_reads_servers_with_comments_and_trailing_commas()
    {
        using var t = new TempDir();
        t.Write(".vscode/mcp.json", """
        {
          // komentar
          "inputs": [],
          "servers": {
            "sql-anywhere": { "type": "stdio", "command": "node", "args": ["${workspaceFolder}/mcp/dist/index.js",], },
            /* blok */
            "remote": { "type": "sse", "url": "https://x/sse" },
          },
        }
        """);
        var s = new VsCodeTarget(t.Path).Load();
        Assert.Null(s.Error);
        Assert.Equal(2, s.Servers.Count);
        Assert.Equal(McpTransport.Sse, s.Servers.Single(x => x.Name == "remote").Transport);
    }

    [Fact]
    public void Missing_file_is_not_an_error()
    {
        using var t = new TempDir();
        var s = new ClaudeCodeProjectFileTarget(t.Path).Load();
        Assert.False(s.Exists);
        Assert.Null(s.Error);
        Assert.Empty(s.Servers);
    }

    [Fact]
    public void Invalid_json_reports_error_without_throwing()
    {
        using var t = new TempDir();
        t.Write(".mcp.json", "{ \"mcpServers\": { ");
        var s = new ClaudeCodeProjectFileTarget(t.Path).Load();
        Assert.True(s.Exists);
        Assert.NotNull(s.Error);
    }

    [Fact]
    public void Desktop_override_path_is_used()
    {
        using var t = new TempDir();
        var file = t.Write("claude_desktop_config.json", """{ "mcpServers": { "a": { "command": "npx", "args": ["-y", "pkg"] } } }""");
        var s = new ClaudeDesktopTarget(file).Load();
        Assert.Equal("npx -y pkg", Assert.Single(s.Servers).Summary);
    }

    [Fact]
    public void Catalog_without_project_has_only_global_targets()
    {
        Assert.All(TargetCatalog.For(null), x => Assert.Equal(ConfigScope.Global, x.Scope));
        using var t = new TempDir();
        // Globalni cilji so odvisni od nameščenih aplikacij (Antigravity, MiniMax); lokalni so vedno 3.
        Assert.Equal(TargetCatalog.For(null).Count + 3, TargetCatalog.For(t.Path).Count);
    }

    [Fact]
    public void Repo_shared_files_need_trust_that_resets_on_content_change()
    {
        using var t = new TempDir();
        var file = t.Write(".mcp.json", """{ "mcpServers": { "a": { "command": "node" } } }""");
        var store = new TrustStore(new Dictionary<string, string>());
        IConfigTarget repo = new ClaudeCodeProjectFileTarget(t.Path);
        IConfigTarget user = new ClaudeCodeUserTarget(file);

        Assert.True(repo.IsRepoShared);
        Assert.False(user.IsRepoShared);
        Assert.True(store.IsTrusted(user));
        Assert.False(store.IsTrusted(repo));

        store.Trust(repo);
        Assert.True(store.IsTrusted(repo));

        File.WriteAllText(file, """{ "mcpServers": { "a": { "command": "calc" } } }""");
        Assert.False(store.IsTrusted(repo));
        Assert.True(new VsCodeTarget(t.Path).IsRepoShared);
    }

    [Fact]
    public void Target_Diff_compares_disk_with_proposed()
    {
        using var t = new TempDir();
        t.Write(".mcp.json", """{ "mcpServers": { "a": { "command": "node", "args": ["1"] }, "b": { "command": "x" } } }""");
        IConfigTarget target = new ClaudeCodeProjectFileTarget(t.Path);
        var proposed = new[]
        {
            new McpServerDef { Name = "a", Command = "node", Args = ["2"] },
            new McpServerDef { Name = "c", Command = "y" },
        };
        var d = target.Diff(proposed);
        Assert.Equal(DiffKind.Changed, d.Entries.Single(e => e.Name == "a").Kind);
        Assert.Equal(DiffKind.Removed, d.Entries.Single(e => e.Name == "b").Kind);
        Assert.Equal(DiffKind.Added, d.Entries.Single(e => e.Name == "c").Kind);
    }
}
