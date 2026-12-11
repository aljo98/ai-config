using System.Text.RegularExpressions;

namespace AiConfig.Core.Sql;

/// <summary>
/// .env branje in zapis na ravni besedila: komentarji in vrstni red ostanejo, null odstrani vrstico.
/// Razčlenjevanje in zapis .env datotek (komentarji in vrstni red ostanejo).
/// </summary>
public static partial class DotEnv
{
    [GeneratedRegex(@"^\s*(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$")]
    private static partial Regex LineRe();

    [GeneratedRegex(@"[\s#""'`$\\]")]
    private static partial Regex NeedsQuotesRe();

    public static Dictionary<string, string> Parse(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith('#')) continue;
            var m = LineRe().Match(raw);
            if (!m.Success) continue;
            d[m.Groups[1].Value] = Unquote(m.Groups[2].Value.Trim());
        }
        return d;
    }

    private static string Unquote(string v)
    {
        if (v.Length >= 2 && (v[0] == '\'' || v[0] == '"') && v[^1] == v[0]) return v[1..^1];
        var hash = v.IndexOf(" #", StringComparison.Ordinal);
        return hash >= 0 ? v[..hash].TrimEnd() : v;
    }

    public static string Format(string key, string value) =>
        $"{key}={(NeedsQuotesRe().IsMatch(value) ? $"'{value}'" : value)}";

    public static string Apply(string text, IReadOnlyDictionary<string, string?> updates)
    {
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Length == 0 ? new List<string>() : text.Replace("\r\n", "\n").Split('\n').ToList();
        var trailing = lines.Count > 0 && lines[^1] == "";
        if (trailing) lines.RemoveAt(lines.Count - 1);

        foreach (var (key, value) in updates)
        {
            var idx = lines.FindIndex(l => LineRe().Match(l) is { Success: true } m && m.Groups[1].Value == key && !l.TrimStart().StartsWith('#'));
            if (value is null)
            {
                if (idx >= 0) lines.RemoveAt(idx);
                continue;
            }
            if (idx >= 0) lines[idx] = Format(key, value);
            else lines.Add(Format(key, value));
        }
        return string.Join(nl, lines) + (lines.Count > 0 ? nl : "");
    }
}
