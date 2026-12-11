using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiConfig.Core.Mcp;

public sealed record McpTestResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string? ServerName { get; init; }
    public string? ServerVersion { get; init; }
    public string? ProtocolVersion { get; init; }
    public IReadOnlyList<string> Tools { get; init; } = [];
    public string Stderr { get; init; } = "";
    public TimeSpan Duration { get; init; }
    public string? ResolvedCommand { get; init; }
    /// <summary>Strežnik zahteva prijavo (HTTP 401/403, npr. OAuth).</summary>
    public bool RequiresAuth { get; init; }
}

/// <summary>
/// Test stdio MCP strežnika: zagon → initialize → notifications/initialized → tools/list (z listanjem
/// po straneh) → ustavitev celotnega drevesa procesov. Brez SDK – JSON-RPC po vrsticah (MCP stdio).
/// </summary>
public static partial class StdioMcpTester
{
    public const string ProtocolVersion = "2025-06-18";
    private const int MaxStderr = 16 * 1024;

    public static async Task<McpTestResult> TestAsync(
        McpServerDef def, string? workspaceDir = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (def.Transport != McpTransport.Stdio)
            return Fail("Strežnik ni stdio – uporabi McpTester.TestAsync", sw);
        if (string.IsNullOrWhiteSpace(def.Command))
            return Fail("Manjka 'command'", sw);

        var unresolved = new List<string>();
        string R(string s) => ResolvePlaceholders(s, workspaceDir, unresolved);

        var command = R(def.Command);
        var args = def.Args.Select(R).ToList();
        var env = def.Env.ToDictionary(kv => kv.Key, kv => R(kv.Value));
        if (unresolved.Count > 0)
            return Fail("Nerazrešeni placeholderji: " + string.Join(", ", unresolved.Distinct()), sw);

        var exe = ResolveExecutable(command);
        if (exe is null) return Fail($"Ukaza '{command}' ni v PATH", sw);

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = workspaceDir is not null && Directory.Exists(workspaceDir) ? workspaceDir : Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        var stderr = new StringBuilder();
        var pending = new ConcurrentDictionary<int, TaskCompletionSource<JsonObject>>();
        Process? proc = null;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Proces se ni zagnal");
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (stderr) if (stderr.Length < MaxStderr) stderr.AppendLine(e.Data);
            };
            proc.BeginErrorReadLine();

            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.Run(async () =>
            {
                while (await proc.StandardOutput.ReadLineAsync(cts.Token) is { } line)
                {
                    if (TryParse(line) is not { } msg) continue; // ne-JSON izpis na stdout ignoriramo
                    if (msg["id"] is JsonValue idv && idv.TryGetValue<int>(out var id) && pending.TryRemove(id, out var tcs))
                        tcs.TrySetResult(msg);
                }
                exited.TrySetResult(0);
            }, cts.Token);

            var nextId = 0;
            async Task<JsonObject> Request(string method, JsonObject? @params)
            {
                var id = ++nextId;
                var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending[id] = tcs;
                var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
                if (@params is not null) req["params"] = @params;
                await proc.StandardInput.WriteLineAsync(req.ToJsonString().AsMemory(), cts.Token);
                await proc.StandardInput.FlushAsync(cts.Token);

                var done = await Task.WhenAny(tcs.Task, exited.Task, Task.Delay(Timeout.Infinite, cts.Token));
                if (done != tcs.Task)
                    throw new IOException(done == exited.Task
                        ? $"Proces je končal pred odgovorom na '{method}' (exit {SafeExit(proc)})"
                        : $"Časovna omejitev pri '{method}'");
                var res = tcs.Task.Result;
                if (res["error"] is JsonObject err)
                    throw new IOException($"{method}: {err["message"]} (koda {err["code"]})");
                return res["result"] as JsonObject ?? new JsonObject();
            }

            var init = await Request("initialize", new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "ai-config", ["version"] = "0.1.0" },
            });
            await proc.StandardInput.WriteLineAsync(
                new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString().AsMemory(), cts.Token);
            await proc.StandardInput.FlushAsync(cts.Token);

            var tools = new List<string>();
            if (init["capabilities"]?["tools"] is not null)
            {
                string? cursor = null;
                for (var page = 0; page < 50; page++)
                {
                    var p = cursor is null ? null : new JsonObject { ["cursor"] = cursor };
                    var list = await Request("tools/list", p);
                    if (list["tools"] is JsonArray arr)
                        tools.AddRange(arr.Select(t => t?["name"]?.ToString() ?? "?"));
                    cursor = list["nextCursor"]?.ToString();
                    if (string.IsNullOrEmpty(cursor)) break;
                }
            }

            return new McpTestResult
            {
                Success = true,
                ServerName = init["serverInfo"]?["name"]?.ToString(),
                ServerVersion = init["serverInfo"]?["version"]?.ToString(),
                ProtocolVersion = init["protocolVersion"]?.ToString(),
                Tools = tools,
                Stderr = Snapshot(stderr),
                Duration = sw.Elapsed,
                ResolvedCommand = exe,
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException
                                       or System.ComponentModel.Win32Exception)
        {
            var msg = ex is OperationCanceledException ? "Časovna omejitev ali preklic" : ex.Message;
            return new McpTestResult { Error = msg, Stderr = Snapshot(stderr), Duration = sw.Elapsed, ResolvedCommand = exe };
        }
        finally
        {
            if (proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                proc.Dispose();
            }
        }
    }

    internal static McpTestResult Fail(string error, Stopwatch sw) => new() { Error = error, Duration = sw.Elapsed };

    private static string Snapshot(StringBuilder sb) { lock (sb) return sb.ToString(); }

    private static string SafeExit(Process p) { try { return p.HasExited ? p.ExitCode.ToString() : "?"; } catch { return "?"; } }

    private static JsonObject? TryParse(string line)
    {
        line = line.Trim();
        if (!line.StartsWith('{')) return null;
        try { return JsonNode.Parse(line) as JsonObject; } catch (System.Text.Json.JsonException) { return null; }
    }

    // ${env:VAR} (VS Code), ${VAR} / ${VAR:-privzeto} (Claude Code), ${workspaceFolder}, ${userHome}, ${input:x}
    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex PlaceholderRe();

    public static string ResolvePlaceholders(string value, string? workspaceDir, List<string> unresolved) =>
        PlaceholderRe().Replace(value, m =>
        {
            var expr = m.Groups[1].Value;
            if (expr.Equals("workspaceFolder", StringComparison.OrdinalIgnoreCase) && workspaceDir is not null) return workspaceDir;
            if (expr.Equals("userHome", StringComparison.OrdinalIgnoreCase))
                return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (expr.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
            {
                var v = Env(expr[4..]);
                if (v is null) unresolved.Add(m.Value);
                return v ?? "";
            }
            if (expr.StartsWith("input:", StringComparison.OrdinalIgnoreCase)) { unresolved.Add(m.Value); return ""; }

            var sep = expr.IndexOf(":-", StringComparison.Ordinal);
            var name = sep >= 0 ? expr[..sep] : expr;
            var val = Env(name);
            if (val is not null) return val;
            if (sep >= 0) return expr[(sep + 2)..];
            unresolved.Add(m.Value);
            return "";
        });

    /// <summary>Proces + uporabniške spremenljivke (HKCU), ki jih je aplikacija morda nastavila po zagonu.</summary>
    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null);

    /// <summary>Razreši ukaz kot Windows (PATH + PATHEXT), npr. "npx" → C:\...\npx.cmd.</summary>
    public static string? ResolveExecutable(string command)
    {
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        IEnumerable<string> Candidates(string basePath) =>
            Path.HasExtension(basePath) ? [basePath] : exts.Select(e => basePath + e).Prepend(basePath);

        if (Path.IsPathRooted(command) || command.Contains('/') || command.Contains('\\'))
            return Candidates(Path.GetFullPath(command)).FirstOrDefault(File.Exists);

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full;
            try { full = Path.Combine(dir.Trim('"'), command); } catch (ArgumentException) { continue; }
            // Na Windows brez končnice ne zaganjamo (npr. bash skripta "npx" poleg "npx.cmd").
            var hit = Candidates(full).Where(p => !OperatingSystem.IsWindows() || Path.HasExtension(p)).FirstOrDefault(File.Exists);
            if (hit is not null) return hit;
        }
        return null;
    }
}
