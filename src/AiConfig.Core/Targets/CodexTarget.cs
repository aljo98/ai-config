using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AiConfig.Core.Mcp;
using AiConfig.Core.Text;

namespace AiConfig.Core.Targets;

/// <summary>
/// MCP cilj v TOML datoteki ([mcp_servers.&lt;ime&gt;] + [mcp_servers.&lt;ime&gt;.env]).
/// Branje celotnih vnosov; zapis samo env tabele na ravni besedila (vse ostalo v datoteki ostane).
/// </summary>
public abstract class TomlMcpTarget : IConfigTarget
{
    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public ConfigScope Scope => ConfigScope.Global;
    public abstract string FilePath { get; }
    public abstract string AfterWriteHint { get; }
    /// <summary>Kratko ime orodja za razdelek „Vir" v zavihku SQL.</summary>
    public abstract string Owner { get; }

    public ConfigSnapshot Load()
    {
        var path = FilePath;
        if (!File.Exists(path)) return new ConfigSnapshot(Id, path, false, []);
        try
        {
            var servers = MiniToml.McpServers(File.ReadAllText(path))
                .Select(kv => McpServerDef.FromJson(kv.Key, kv.Value))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return new ConfigSnapshot(Id, path, true, servers);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            return new ConfigSnapshot(Id, path, true, [], ex.Message);
        }
    }

    /// <summary>Spremembe env ključev enega strežnika (null = odstrani).</summary>
    public FilePlan PlanEnv(string server, IReadOnlyDictionary<string, string?> updates)
    {
        var path = FilePath;
        var text = File.ReadAllText(path);
        var baseHash = ConfigWriter.HashOf(path);
        var newText = MiniToml.ApplyEnv(text, server, updates);

        string Masked(string t) => string.Join("\n", MiniToml.EnvLines(t, server).Select(l => MiniToml.MaskLine(l)));
        var preview = new ChangePreview(DisplayName, path, $"{updates.Count} ključev v env '{server}'",
            LineDiff.Unified(Masked(text), Masked(newText)), [AfterWriteHint], text != newText);
        return new FilePlan(preview, backups =>
        {
            var merged = ConfigWriter.HashOf(path) != baseHash;
            var final = merged ? MiniToml.ApplyEnv(File.ReadAllText(path), server, updates) : newText;
            var backup = backups.Create(Id, path);
            ConfigWriter.AtomicWrite(path, final);
            return new WriteResult(path, backup, merged);
        });
    }

    protected static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}

/// <summary>ChatGPT / Codex: ~/.codex/config.toml.</summary>
public sealed class CodexTarget(string? overridePath = null) : TomlMcpTarget
{
    public override string Id => "codex";
    public override string DisplayName => "ChatGPT / Codex (config.toml)";
    public override string Owner => "ChatGPT / Codex";
    public override string FilePath => overridePath ?? Path.Combine(Home, ".codex", "config.toml");
    public override string AfterWriteHint => "ChatGPT / Codex prebere config.toml ob zagonu – zapri in znova zaženi aplikacijo (ali novo Codex sejo).";
}

/// <summary>Grok Build CLI (xAI): ~/.grok/config.toml (ali $GROK_HOME/config.toml).</summary>
public sealed class GrokTarget(string? overridePath = null) : TomlMcpTarget
{
    public override string Id => "grok";
    public override string DisplayName => "Grok CLI (config.toml)";
    public override string Owner => "Grok CLI";
    public override string FilePath => overridePath ?? Path.Combine(HomeDir(), "config.toml");
    public override string AfterWriteHint => "Grok CLI prebere config.toml ob zagonu – zaženi novo sejo (grok).";

    /// <summary>Domača mapa Groka: GROK_HOME, sicer ~/.grok.</summary>
    public static string HomeDir()
    {
        var env = Environment.GetEnvironmentVariable("GROK_HOME");
        return string.IsNullOrWhiteSpace(env) ? Path.Combine(Home, ".grok") : env;
    }

    public static bool Installed() => Directory.Exists(HomeDir());
}

/// <summary>Dovolj TOML za mcp_servers v Codex config.toml (tabele, nizi, seznami, inline tabele).</summary>
public static class MiniToml
{
    public static Dictionary<string, JsonObject> McpServers(string text)
    {
        var servers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        List<string>? table = null;
        foreach (var (stmt, _, _) in Statements(text))
        {
            if (stmt.StartsWith('['))
            {
                table = stmt.StartsWith("[[") ? null : ParseKeyPath(stmt.Trim().TrimStart('[').TrimEnd(']'));
                continue;
            }
            if (table is null || table.Count < 2 || table[0] != "mcp_servers") continue;
            var eq = FindEquals(stmt);
            if (eq < 0) continue;
            var keyPath = ParseKeyPath(stmt[..eq]);
            var value = ParseValue(stmt[(eq + 1)..].Trim());
            if (!servers.TryGetValue(table[1], out var obj)) servers[table[1]] = obj = new JsonObject();
            var target = obj;
            foreach (var sub in table.Skip(2).Concat(keyPath.SkipLast(1)))
            {
                if (target[sub] is not JsonObject next) { next = new JsonObject(); target[sub] = next; }
                target = next;
            }
            target[keyPath[^1]] = value;
        }
        return servers;
    }

    /// <summary>Vrstice env tabele strežnika (za predogled).</summary>
    public static IEnumerable<string> EnvLines(string text, string server)
    {
        var lines = Split(text, out _);
        var (start, end) = TableRange(lines, ["mcp_servers", server, "env"]);
        return start < 0 ? [] : lines[(start + 1)..end].Where(l => l.Trim().Length > 0);
    }

    public static string MaskLine(string line)
    {
        var eq = FindEquals(line);
        if (eq < 0) return line;
        var key = ParseKeyPath(line[..eq])[^1];
        var val = ParseValue(line[(eq + 1)..].Trim())?.ToString() ?? "";
        return $"{key} = {Quote(SecretMask.Value(key, val))}";
    }

    public static string ApplyEnv(string text, string server, IReadOnlyDictionary<string, string?> updates)
    {
        var lines = Split(text, out var nl);
        var (start, end) = TableRange(lines, ["mcp_servers", server, "env"]);
        if (start < 0)
        {
            var (s0, e0) = TableRange(lines, ["mcp_servers", server]);
            if (s0 < 0) throw new InvalidOperationException($"[mcp_servers.{server}] ne obstaja v config.toml");
            if (lines[(s0 + 1)..e0].Any(l => FindEquals(l) is var i && i > 0 && ParseKeyPath(l[..i]) is ["env"]))
                throw new InvalidOperationException($"env strežnika '{server}' je zapisan kot inline tabela (env = {{…}}) – uredi ga ročno ali ga pretvori v [mcp_servers.{server}.env].");
            var insertAt = e0;
            while (insertAt > s0 + 1 && lines[insertAt - 1].Trim().Length == 0) insertAt--;
            lines.Insert(insertAt, "");
            lines.Insert(insertAt + 1, $"[mcp_servers.{KeyPart(server)}.env]");
            start = insertAt + 1;
            end = start + 1;
        }

        foreach (var (key, value) in updates)
        {
            var idx = -1;
            for (var i = start + 1; i < end; i++)
            {
                var eq = FindEquals(lines[i]);
                if (eq > 0 && !lines[i].TrimStart().StartsWith('#') && ParseKeyPath(lines[i][..eq])[^1] == key) { idx = i; break; }
            }
            if (value is null)
            {
                if (idx >= 0) { lines.RemoveAt(idx); end--; }
                continue;
            }
            var line = $"{KeyPart(key)} = {Quote(value)}";
            if (idx >= 0) lines[idx] = line;
            else
            {
                var at = end;
                while (at > start + 1 && lines[at - 1].Trim().Length == 0) at--;
                lines.Insert(at, line);
                end++;
            }
        }
        return string.Join(nl, lines);
    }

    // ---------------- notranje ----------------

    private static List<string> Split(string text, out string nl)
    {
        nl = text.Contains("\r\n") ? "\r\n" : "\n";
        return text.Replace("\r\n", "\n").Split('\n').ToList();
    }

    /// <summary>Indeks glave tabele in prve vrstice naslednje glave.</summary>
    private static (int Start, int End) TableRange(List<string> lines, string[] path)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (!t.StartsWith('[') || t.StartsWith("[[")) continue;
            var close = t.LastIndexOf(']');
            if (close < 0 || !ParseKeyPath(t[1..close]).SequenceEqual(path)) continue;
            var end = i + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
            return (i, end);
        }
        return (-1, -1);
    }

    /// <summary>Logični stavki (večvrstični seznami/inline tabele združeni), brez komentarjev.</summary>
    private static IEnumerable<(string Stmt, int Line, int Count)> Statements(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var s = StripComment(lines[i]).Trim();
            if (s.Length == 0) continue;
            var start = i;
            while (Depth(s) > 0 && i + 1 < lines.Length) s += " " + StripComment(lines[++i]).Trim();
            yield return (s, start, i - start + 1);
        }
    }

    private static string StripComment(string line)
    {
        char? q = null;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (q is null && c == '#') return line[..i];
            if (q is null && (c == '"' || c == '\'')) q = c;
            else if (q == c && (c == '\'' || line[i - 1] != '\\')) q = null;
        }
        return line;
    }

    private static int Depth(string s)
    {
        int d = 0; char? q = null;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (q is null && (c == '"' || c == '\'')) q = c;
            else if (q == c && (c == '\'' || s[i - 1] != '\\')) q = null;
            else if (q is null && (c == '[' || c == '{')) d++;
            else if (q is null && (c == ']' || c == '}')) d--;
        }
        return d;
    }

    private static int FindEquals(string s)
    {
        char? q = null;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (q is null && (c == '"' || c == '\'')) q = c;
            else if (q == c) q = null;
            else if (q is null && c == '=') return i;
            else if (q is null && (c == '[' || c == '#')) return -1;
        }
        return -1;
    }

    public static List<string> ParseKeyPath(string s)
    {
        var parts = new List<string>();
        var i = 0;
        s = s.Trim();
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            if (s[i] is '"' or '\'')
            {
                var (str, next) = ReadString(s, i);
                parts.Add(str);
                i = next;
            }
            else
            {
                var j = i;
                while (j < s.Length && s[j] != '.' && !char.IsWhiteSpace(s[j])) j++;
                parts.Add(s[i..j]);
                i = j;
            }
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i < s.Length && s[i] == '.') i++;
        }
        return parts;
    }

    private static (string Value, int Next) ReadString(string s, int i)
    {
        var quote = s[i];
        var sb = new StringBuilder();
        var j = i + 1;
        while (j < s.Length && s[j] != quote)
        {
            if (quote == '"' && s[j] == '\\' && j + 1 < s.Length)
            {
                var e = s[++j];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'u' when j + 4 < s.Length:
                        sb.Append((char)int.Parse(s.AsSpan(j + 1, 4), NumberStyles.HexNumber)); j += 4; break;
                    default: sb.Append(e); break;
                }
            }
            else sb.Append(s[j]);
            j++;
        }
        if (j >= s.Length) throw new FormatException($"Nezaključen niz v TOML: {s}");
        return (sb.ToString(), j + 1);
    }

    private static JsonNode? ParseValue(string v)
    {
        v = v.Trim();
        if (v.StartsWith('"') || v.StartsWith('\'')) return JsonValue.Create(ReadString(v, 0).Value);
        if (v.StartsWith('['))
        {
            var arr = new JsonArray();
            foreach (var item in SplitTop(v[1..^1])) arr.Add(ParseValue(item));
            return arr;
        }
        if (v.StartsWith('{'))
        {
            var obj = new JsonObject();
            foreach (var item in SplitTop(v[1..^1]))
            {
                var eq = FindEquals(item);
                if (eq > 0) obj[ParseKeyPath(item[..eq])[^1]] = ParseValue(item[(eq + 1)..]);
            }
            return obj;
        }
        return JsonValue.Create(v); // števila, true/false, datumi – kot besedilo
    }

    private static IEnumerable<string> SplitTop(string s)
    {
        int d = 0, start = 0; char? q = null;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (q is null && (c == '"' || c == '\'')) q = c;
            else if (q == c && (c == '\'' || s[i - 1] != '\\')) q = null;
            else if (q is null && (c == '[' || c == '{')) d++;
            else if (q is null && (c == ']' || c == '}')) d--;
            else if (q is null && d == 0 && c == ',')
            {
                if (s[start..i].Trim().Length > 0) yield return s[start..i].Trim();
                start = i + 1;
            }
        }
        if (s[start..].Trim().Length > 0) yield return s[start..].Trim();
    }

    private static string KeyPart(string key) =>
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? key : Quote(key);

    public static string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
}
