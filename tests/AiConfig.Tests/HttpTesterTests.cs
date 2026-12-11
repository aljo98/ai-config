using System.Text.Json.Nodes;
using System.Threading.Channels;
using AiConfig.Core.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AiConfig.Tests;

/// <summary>Lažni HTTP MCP strežnik: /mcp (Streamable HTTP), /sse + /messages (starejši), /auth (401), /legacy (405 na POST).</summary>
public sealed class FakeHttpMcp : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Channel<string> _sseOut = Channel.CreateUnbounded<string>();
    public string Base { get; private set; } = "";
    public List<string> SeenAuth { get; } = [];
    public bool SessionDeleted { get; private set; }

    private FakeHttpMcp(WebApplication app) => _app = app;

    public static async Task<FakeHttpMcp> StartAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var app = b.Build();
        var f = new FakeHttpMcp(app);
        f.Map();
        await app.StartAsync();
        f.Base = app.Urls.First().TrimEnd('/');
        return f;
    }

    private static JsonObject? Handle(JsonObject msg)
    {
        if (msg["id"] is null) return null;
        var id = msg["id"]!.GetValue<int>();
        JsonObject result = msg["method"]?.ToString() switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = msg["params"]!["protocolVersion"]!.ToString(),
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "fake-http", ["version"] = "9.9" },
            },
            "tools/list" => msg["params"]?["cursor"]?.ToString() == "2"
                ? new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "c" }) }
                : new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "a" }, new JsonObject { ["name"] = "b" }), ["nextCursor"] = "2" },
            _ => new JsonObject(),
        };
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    private void Map()
    {
        _app.MapPost("/mcp", async (HttpContext ctx) =>
        {
            SeenAuth.Add(ctx.Request.Headers.Authorization.ToString());
            var msg = (JsonObject)(await JsonNode.ParseAsync(ctx.Request.Body))!;
            var method = msg["method"]!.ToString();
            if (method != "initialize" && ctx.Request.Headers["Mcp-Session-Id"] != "s1")
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            var res = Handle(msg);
            if (res is null) { ctx.Response.StatusCode = 202; return; }
            if (method == "initialize")
            {
                ctx.Response.Headers["Mcp-Session-Id"] = "s1";
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(res.ToJsonString());
                return;
            }
            // tools/list kot SSE, s komentarjem in tujim sporočilom pred odgovorom
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(": ping\n\nevent: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\n\n");
            await ctx.Response.WriteAsync($"event: message\ndata: {res.ToJsonString()}\n\n");
        });
        _app.MapDelete("/mcp", (HttpContext ctx) => { SessionDeleted = ctx.Request.Headers["Mcp-Session-Id"] == "s1"; return Results.Ok(); });

        _app.MapPost("/auth", (HttpContext ctx) =>
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer resource_metadata=\"http://x/.well-known\"";
            return Results.StatusCode(401);
        });

        async Task Sse(HttpContext ctx)
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("event: endpoint\ndata: /messages?sid=7\n\n");
            await ctx.Response.Body.FlushAsync();
            try
            {
                await foreach (var m in _sseOut.Reader.ReadAllAsync(ctx.RequestAborted))
                {
                    await ctx.Response.WriteAsync($"event: message\ndata: {m}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            }
            catch (OperationCanceledException) { }
        }
        _app.MapGet("/sse", Sse);
        _app.MapGet("/legacy", Sse);
        _app.MapPost("/legacy", () => Results.StatusCode(405));
        _app.MapPost("/messages", async (HttpContext ctx) =>
        {
            if (ctx.Request.Query["sid"] != "7") return Results.BadRequest();
            var res = Handle((JsonObject)(await JsonNode.ParseAsync(ctx.Request.Body))!);
            if (res is not null) await _sseOut.Writer.WriteAsync(res.ToJsonString());
            return Results.Accepted();
        });
    }

    public async ValueTask DisposeAsync()
    {
        _sseOut.Writer.TryComplete();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public class HttpTesterTests
{
    [Fact]
    public async Task Streamable_http_with_session_sse_response_and_paging()
    {
        await using var f = await FakeHttpMcp.StartAsync();
        Environment.SetEnvironmentVariable("AICFG_HTTP_TOKEN", "t0k");
        var def = new McpServerDef
        {
            Name = "h", Transport = McpTransport.Http, Url = f.Base + "/mcp",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer ${env:AICFG_HTTP_TOKEN}" },
        };
        var r = await McpTester.TestAsync(def, timeout: TimeSpan.FromSeconds(15));

        Assert.True(r.Success, r.Error);
        Assert.Equal("fake-http", r.ServerName);
        Assert.Equal(["a", "b", "c"], r.Tools);
        Assert.All(f.SeenAuth, a => Assert.Equal("Bearer t0k", a));
        Assert.True(f.SessionDeleted);
    }

    [Fact]
    public async Task Unauthorized_is_reported_as_auth_required()
    {
        await using var f = await FakeHttpMcp.StartAsync();
        var r = await McpTester.TestAsync(new McpServerDef { Name = "a", Transport = McpTransport.Http, Url = f.Base + "/auth" });
        Assert.False(r.Success);
        Assert.True(r.RequiresAuth);
        Assert.Contains("401", r.Error);
        Assert.Contains("resource_metadata", r.Error);
    }

    [Fact]
    public async Task Legacy_sse_transport()
    {
        await using var f = await FakeHttpMcp.StartAsync();
        var r = await McpTester.TestAsync(new McpServerDef { Name = "s", Transport = McpTransport.Sse, Url = f.Base + "/sse" },
            timeout: TimeSpan.FromSeconds(15));
        Assert.True(r.Success, r.Error);
        Assert.Equal(["a", "b", "c"], r.Tools);
    }

    [Fact]
    public async Task Http_falls_back_to_legacy_sse_on_405()
    {
        await using var f = await FakeHttpMcp.StartAsync();
        var r = await McpTester.TestAsync(new McpServerDef { Name = "l", Transport = McpTransport.Http, Url = f.Base + "/legacy" },
            timeout: TimeSpan.FromSeconds(15));
        Assert.True(r.Success, r.Error);
        Assert.Contains("starejši", r.ServerVersion);
    }

    [Fact]
    public async Task Connection_refused_and_bad_url_fail_cleanly()
    {
        var r1 = await McpTester.TestAsync(new McpServerDef { Name = "x", Transport = McpTransport.Http, Url = "http://127.0.0.1:1/mcp" },
            timeout: TimeSpan.FromSeconds(10));
        Assert.False(r1.Success);
        Assert.NotNull(r1.Error);

        var r2 = await McpTester.TestAsync(new McpServerDef { Name = "y", Transport = McpTransport.Http, Url = "ftp://x" });
        Assert.Contains("Neveljaven URL", r2.Error);
    }

    [Fact]
    public async Task Sse_parser_handles_multiline_data_and_comments()
    {
        var text = ": c\nevent: a\ndata: 1\ndata: 2\n\ndata: x\n\n";
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        var events = new List<(string, string)>();
        await foreach (var e in HttpMcpTester.ReadSse(ms, default)) events.Add(e);
        Assert.Equal([("a", "1\n2"), ("message", "x")], events);
    }
}
