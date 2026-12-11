using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AiConfig.Core.Mcp;

/// <summary>Enotna vstopna točka za test ne glede na transport.</summary>
public static class McpTester
{
    public static Task<McpTestResult> TestAsync(McpServerDef def, string? workspaceDir = null, TimeSpan? timeout = null,
        CancellationToken ct = default) =>
        def.Transport == McpTransport.Stdio
            ? StdioMcpTester.TestAsync(def, workspaceDir, timeout, ct)
            : HttpMcpTester.TestAsync(def, workspaceDir, timeout, handler: null, ct);
}

/// <summary>
/// Test HTTP MCP strežnika: Streamable HTTP (POST, odgovor JSON ali SSE, Mcp-Session-Id) in starejši
/// HTTP+SSE transport (GET event stream → "endpoint" → POST sporočila, odgovori po streamu).
/// Pri "http" se ob 404/405 na initialize poskusi še starejši SSE (združljivost po specifikaciji).
/// </summary>
public static class HttpMcpTester
{
    private sealed class AuthRequiredException(string message) : Exception(message);
    private sealed class FallbackToSseException : Exception;

    public static async Task<McpTestResult> TestAsync(McpServerDef def, string? workspaceDir = null, TimeSpan? timeout = null,
        HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (def.Transport == McpTransport.Stdio) return StdioMcpTester.Fail("Strežnik je stdio", sw);

        var unresolved = new List<string>();
        var url = StdioMcpTester.ResolvePlaceholders(def.Url ?? "", workspaceDir, unresolved);
        var headers = def.Headers.ToDictionary(kv => kv.Key, kv => StdioMcpTester.ResolvePlaceholders(kv.Value, workspaceDir, unresolved));
        if (unresolved.Count > 0)
            return StdioMcpTester.Fail("Nerazrešeni placeholderji: " + string.Join(", ", unresolved.Distinct()), sw);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return StdioMcpTester.Fail($"Neveljaven URL: '{def.Url}'", sw);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan; // nadzor prek cts

        try
        {
            try
            {
                return def.Transport == McpTransport.Sse
                    ? await RunSse(http, uri, headers, sw, cts.Token)
                    : await RunStreamable(http, uri, headers, sw, cts.Token);
            }
            catch (FallbackToSseException)
            {
                var r = await RunSse(http, uri, headers, sw, cts.Token);
                return r with { ServerVersion = r.ServerVersion + " (starejši HTTP+SSE)" };
            }
        }
        catch (AuthRequiredException ex)
        {
            return new McpTestResult { Error = ex.Message, RequiresAuth = true, Duration = sw.Elapsed, ResolvedCommand = uri.GetLeftPart(UriPartial.Path) };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException
                                       or System.Text.Json.JsonException)
        {
            var msg = ex is OperationCanceledException ? "Časovna omejitev ali preklic" : ex.Message;
            return new McpTestResult { Error = msg, Duration = sw.Elapsed, ResolvedCommand = uri.GetLeftPart(UriPartial.Path) };
        }
    }

    // ---------------- Streamable HTTP ----------------

    private static async Task<McpTestResult> RunStreamable(HttpClient http, Uri uri, Dictionary<string, string> headers,
        Stopwatch sw, CancellationToken ct)
    {
        string? session = null;
        string? protocol = null;
        var nextId = 0;

        async Task<JsonObject?> Send(string method, JsonObject? @params, bool notification)
        {
            var id = notification ? (int?)null : ++nextId;
            var msg = Message(method, @params, id);
            using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(msg.ToJsonString(), Encoding.UTF8, "application/json") };
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.Accept.ParseAdd("text/event-stream");
            AddHeaders(req, headers);
            if (session is not null) req.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
            if (protocol is not null) req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocol);

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            CheckAuth(resp);
            if (method == "initialize" && resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new FallbackToSseException();
            if (!resp.IsSuccessStatusCode)
                throw new IOException($"{method}: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} {await Body(resp, ct)}".Trim());
            if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sid)) session = sid.FirstOrDefault() ?? session;
            if (notification) return null;

            var media = resp.Content.Headers.ContentType?.MediaType ?? "";
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            if (media.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await foreach (var (_, data) in ReadSse(stream, ct))
                    if (Match(data, id!.Value) is { } hit) return Result(method, hit);
                throw new IOException($"{method}: SSE stream se je končal brez odgovora");
            }
            var node = await JsonNode.ParseAsync(stream, cancellationToken: ct);
            var obj = node as JsonObject ?? (node as JsonArray)?.OfType<JsonObject>().FirstOrDefault(o => IdIs(o, id!.Value));
            return Result(method, obj ?? throw new IOException($"{method}: odgovor brez JSON-RPC sporočila"));
        }

        var init = (await Send("initialize", InitParams(), false))!;
        protocol = init["protocolVersion"]?.ToString();
        await Send("notifications/initialized", null, true);
        var tools = await ListTools(p => Send("tools/list", p, false)!);

        if (session is not null)
        {
            // Lepo zapri sejo (neobvezno po specifikaciji; napake ignoriramo).
            using var del = new HttpRequestMessage(HttpMethod.Delete, uri);
            del.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
            AddHeaders(del, headers);
            try { using var _ = await http.SendAsync(del, ct); } catch (HttpRequestException) { }
        }
        return Ok(init, tools, sw, uri);
    }

    // ---------------- Starejši HTTP + SSE ----------------

    private static async Task<McpTestResult> RunSse(HttpClient http, Uri uri, Dictionary<string, string> headers,
        Stopwatch sw, CancellationToken ct)
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, uri);
        get.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        AddHeaders(get, headers);
        using var resp = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
        CheckAuth(resp);
        if (!resp.IsSuccessStatusCode) throw new IOException($"SSE: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");

        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var events = Channel.CreateUnbounded<(string Event, string Data)>();
        var stream = await resp.Content.ReadAsStreamAsync(ct);
        var pump = Task.Run(async () =>
        {
            try { await foreach (var e in ReadSse(stream, streamCts.Token)) await events.Writer.WriteAsync(e, streamCts.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException) { }
            finally { events.Writer.TryComplete(); }
        }, CancellationToken.None);

        try
        {
            Uri? endpoint = null;
            await foreach (var (ev, data) in events.Reader.ReadAllAsync(ct))
                if (ev == "endpoint") { endpoint = new Uri(uri, data.Trim()); break; }
            if (endpoint is null) throw new IOException("SSE: strežnik ni poslal dogodka 'endpoint'");

            var nextId = 0;
            async Task<JsonObject?> Send(string method, JsonObject? @params, bool notification)
            {
                var id = notification ? (int?)null : ++nextId;
                using var post = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(Message(method, @params, id).ToJsonString(), Encoding.UTF8, "application/json"),
                };
                AddHeaders(post, headers);
                using var pr = await http.SendAsync(post, ct);
                CheckAuth(pr);
                if (!pr.IsSuccessStatusCode) throw new IOException($"{method}: HTTP {(int)pr.StatusCode} {pr.ReasonPhrase}");
                if (notification) return null;
                await foreach (var (_, data) in events.Reader.ReadAllAsync(ct))
                    if (Match(data, id!.Value) is { } hit) return Result(method, hit);
                throw new IOException($"{method}: SSE stream se je končal brez odgovora");
            }

            var init = (await Send("initialize", InitParams(), false))!;
            await Send("notifications/initialized", null, true);
            var tools = await ListTools(p => Send("tools/list", p, false)!);
            return Ok(init, tools, sw, uri);
        }
        finally
        {
            streamCts.Cancel();
            stream.Dispose();
            try { await pump; } catch (OperationCanceledException) { }
        }
    }

    // ---------------- Skupno ----------------

    private static JsonObject InitParams() => new()
    {
        ["protocolVersion"] = StdioMcpTester.ProtocolVersion,
        ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "ai-config", ["version"] = "0.2.0" },
    };

    private static JsonObject Message(string method, JsonObject? @params, int? id)
    {
        var m = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (id is not null) m["id"] = id.Value;
        if (@params is not null) m["params"] = @params;
        return m;
    }

    private static async Task<List<string>> ListTools(Func<JsonObject?, Task<JsonObject?>> list)
    {
        var tools = new List<string>();
        string? cursor = null;
        for (var page = 0; page < 50; page++)
        {
            var res = await list(cursor is null ? null : new JsonObject { ["cursor"] = cursor }) ?? new JsonObject();
            if (res["tools"] is JsonArray arr) tools.AddRange(arr.Select(t => t?["name"]?.ToString() ?? "?"));
            cursor = res["nextCursor"]?.ToString();
            if (string.IsNullOrEmpty(cursor)) break;
        }
        return tools;
    }

    private static McpTestResult Ok(JsonObject init, List<string> tools, Stopwatch sw, Uri uri) => new()
    {
        Success = true,
        ServerName = init["serverInfo"]?["name"]?.ToString(),
        ServerVersion = init["serverInfo"]?["version"]?.ToString(),
        ProtocolVersion = init["protocolVersion"]?.ToString(),
        Tools = tools,
        Duration = sw.Elapsed,
        ResolvedCommand = uri.GetLeftPart(UriPartial.Path),
    };

    private static JsonObject Result(string method, JsonObject msg)
    {
        if (msg["error"] is JsonObject err) throw new IOException($"{method}: {err["message"]} (koda {err["code"]})");
        return msg["result"] as JsonObject ?? new JsonObject();
    }

    private static bool IdIs(JsonObject o, int id) => o["id"] is JsonValue v && v.TryGetValue<int>(out var x) && x == id;

    private static JsonObject? Match(string data, int id)
    {
        try { return JsonNode.Parse(data) is JsonObject o && IdIs(o, id) ? o : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static void AddHeaders(HttpRequestMessage req, Dictionary<string, string> headers)
    {
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
    }

    private static void CheckAuth(HttpResponseMessage resp)
    {
        if (resp.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) return;
        var www = resp.Headers.WwwAuthenticate.Count > 0 ? " · WWW-Authenticate: " + string.Join(", ", resp.Headers.WwwAuthenticate) : "";
        throw new AuthRequiredException($"Strežnik zahteva prijavo (HTTP {(int)resp.StatusCode}){www}. " +
                                        "Prijavo (OAuth) opravi odjemalec – npr. /mcp v Claude Code – ali dodaj glavo Authorization.");
    }

    private static async Task<string> Body(HttpResponseMessage resp, CancellationToken ct)
    {
        var s = await resp.Content.ReadAsStringAsync(ct);
        return s.Length > 300 ? s[..300] + "…" : s;
    }

    /// <summary>Razčlenjevalnik text/event-stream: (event, data) za vsak dogodek.</summary>
    internal static async IAsyncEnumerable<(string Event, string Data)> ReadSse(Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var ev = "message";
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0) yield return (ev, data.ToString().TrimEnd('\n'));
                ev = "message";
                data.Clear();
                continue;
            }
            if (line.StartsWith(':')) continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            if (field == "event") ev = value;
            else if (field == "data") data.Append(value).Append('\n');
        }
        if (data.Length > 0) yield return (ev, data.ToString().TrimEnd('\n'));
    }
}
