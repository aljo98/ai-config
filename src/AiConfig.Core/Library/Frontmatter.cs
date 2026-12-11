using System.Text;
using System.Text.RegularExpressions;

namespace AiConfig.Core.Library;

/// <summary>
/// Minimalen YAML frontmatter (--- … ---) za SKILL.md in agente: skalarji (tudi v narekovajih),
/// bločni skalarji (| in &gt;), seznami (- x) in inline seznami ([a, b] ali "a, b" za tools).
/// </summary>
public sealed partial record Frontmatter(IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, IReadOnlyList<string>> Lists,
    bool Present, string Body, string? Error)
{
    [GeneratedRegex(@"^([A-Za-z_][\w-]*)\s*:\s*(.*)$")] private static partial Regex KeyRe();

    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;

    public IReadOnlyList<string> GetList(string key)
    {
        if (Lists.TryGetValue(key, out var l)) return l;
        var v = Get(key);
        if (string.IsNullOrWhiteSpace(v)) return [];
        return v.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Unquote).ToList();
    }

    public static Frontmatter Parse(string text)
    {
        var norm = text.Replace("\r\n", "\n");
        if (norm.StartsWith('﻿')) norm = norm[1..];
        if (!norm.StartsWith("---\n"))
            return new(new Dictionary<string, string>(), new Dictionary<string, IReadOnlyList<string>>(), false, norm, null);
        var end = norm.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0)
            return new(new Dictionary<string, string>(), new Dictionary<string, IReadOnlyList<string>>(), true, norm, "Frontmatter ni zaprt z ---");

        var lines = norm[4..end].Split('\n');
        var after = norm[(end + 4)..];
        var body = after.StartsWith('\n') ? after[1..] : after;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var lists = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        string? error = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#')) continue;
            var m = KeyRe().Match(line);
            if (!m.Success || char.IsWhiteSpace(line[0])) { error ??= $"Nerazumljiva vrstica v frontmatterju: '{line.Trim()}'"; continue; }
            var key = m.Groups[1].Value;
            var rest = m.Groups[2].Value.Trim();

            if (rest is "|" or ">" or "|-" or ">-" or "|+" or ">+")
            {
                var sb = new List<string>();
                while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0]))) sb.Add(lines[++i].Trim());
                values[key] = rest.StartsWith('|') ? string.Join("\n", sb).Trim() : string.Join(" ", sb.Where(s => s.Length > 0));
                continue;
            }
            if (rest.Length == 0)
            {
                var items = new List<string>();
                while (i + 1 < lines.Length && lines[i + 1].TrimStart().StartsWith("- "))
                    items.Add(Unquote(lines[++i].TrimStart()[2..].Trim()));
                if (items.Count > 0) lists[key] = items;
                else values[key] = "";
                continue;
            }
            values[key] = Unquote(rest);
        }
        return new(values, lists, true, body, error);
    }

    private static string Unquote(string v)
    {
        if (v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')))
        {
            var inner = v[1..^1];
            return v[0] == '\'' ? inner.Replace("''", "'") : inner.Replace("\\\"", "\"");
        }
        return v;
    }

    /// <summary>YAML skalar, ki ga je treba dati v narekovaje (dvopičje, # na začetku ipd.).</summary>
    public static string Quote(string v) =>
        v.Length == 0 || v.IndexOfAny([':', '#', '\'', '"', '{', '}', '[', ']', ',', '&', '*', '!', '|', '>', '%', '@', '`']) >= 0 || v != v.Trim()
            ? "'" + v.Replace("'", "''") + "'"
            : v;

    public static string Build(IEnumerable<(string Key, string Value)> fields, string body)
    {
        var sb = new StringBuilder("---\n");
        foreach (var (k, v) in fields) sb.Append(k).Append(": ").Append(Quote(v)).Append('\n');
        sb.Append("---\n\n").Append(body.TrimStart('\n'));
        if (!body.EndsWith('\n')) sb.Append('\n');
        return sb.ToString();
    }
}
