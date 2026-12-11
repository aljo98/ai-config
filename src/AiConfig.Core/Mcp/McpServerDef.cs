using System.Text.Json.Nodes;

namespace AiConfig.Core.Mcp;

public enum McpTransport { Stdio, Http, Sse }

/// <summary>Normalizirana definicija MCP strežnika ne glede na cilj (Desktop, Code, VS Code).</summary>
public sealed record McpServerDef
{
    public required string Name { get; init; }
    public McpTransport Transport { get; init; } = McpTransport.Stdio;
    public string? Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public string? Url { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    /// <summary>Izvirni JSON vnos (za zvest prikaz in kasnejši roundtrip zapis).</summary>
    public JsonObject? Raw { get; init; }

    public static McpServerDef FromJson(string name, JsonObject obj)
    {
        var type = (obj["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
        var url = Str(obj["url"]) ?? Str(obj["serverUrl"]); // Antigravity: serverUrl
        var transport = type switch
        {
            "http" or "streamable-http" or "streamablehttp" => McpTransport.Http,
            "sse" => McpTransport.Sse,
            "stdio" => McpTransport.Stdio,
            _ => url is not null && obj["command"] is null ? McpTransport.Http : McpTransport.Stdio,
        };

        return new McpServerDef
        {
            Name = name,
            Transport = transport,
            Command = Str(obj["command"]),
            Args = obj["args"] is JsonArray a ? a.Select(x => x?.ToString() ?? "").ToList() : [],
            Env = Dict(obj["env"]),
            Url = url,
            Headers = Dict(obj["headers"]),
            Raw = (JsonObject)obj.DeepClone(),
        };
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToString();

    private static Dictionary<string, string> Dict(JsonNode? n)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (n is JsonObject o)
            foreach (var (k, v) in o) d[k] = Str(v) ?? "";
        return d;
    }

    /// <summary>Kratek opis za seznam (brez skrivnosti).</summary>
    public string Summary => Transport == McpTransport.Stdio
        ? $"{Command} {string.Join(' ', Args)}".Trim()
        : Url ?? "";
}
