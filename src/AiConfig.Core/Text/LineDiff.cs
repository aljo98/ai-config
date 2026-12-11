using System.Text;

namespace AiConfig.Core.Text;

/// <summary>Preprost vrstični diff (LCS) za predogled sprememb sekcije – vhodi so majhni.</summary>
public static class LineDiff
{
    public static string Unified(string before, string after, int context = 3)
    {
        var a = Split(before);
        var b = Split(after);
        var ops = Ops(a, b);
        if (ops.All(o => o.Kind == ' ')) return "(brez sprememb)";

        var sb = new StringBuilder();
        var show = new bool[ops.Count];
        for (var i = 0; i < ops.Count; i++)
            if (ops[i].Kind != ' ')
                for (var j = Math.Max(0, i - context); j <= Math.Min(ops.Count - 1, i + context); j++) show[j] = true;

        var gap = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (!show[i]) { gap = true; continue; }
            if (gap && sb.Length > 0) sb.AppendLine("  …");
            gap = false;
            sb.Append(ops[i].Kind).Append(' ').AppendLine(ops[i].Line);
        }
        return sb.ToString().TrimEnd();
    }

    private static string[] Split(string s) =>
        string.IsNullOrEmpty(s) ? [] : s.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    private static List<(char Kind, string Line)> Ops(string[] a, string[] b)
    {
        var n = a.Length; var m = b.Length;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var res = new List<(char, string)>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y]) { res.Add((' ', a[x])); x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) res.Add(('-', a[x++]));
            else res.Add(('+', b[y++]));
        }
        while (x < n) res.Add(('-', a[x++]));
        while (y < m) res.Add(('+', b[y++]));
        return res;
    }
}
