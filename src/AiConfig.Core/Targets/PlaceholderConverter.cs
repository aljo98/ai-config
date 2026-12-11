using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiConfig.Core.Targets;

/// <summary>
/// Pretvorba sklicev na spremenljivke okolja med cilji: VS Code "${env:X}" ↔ Claude Code "${X}".
/// ${workspaceFolder}, ${userHome}, ${input:*} ostanejo, a dobijo opozorilo, če jih cilj ne pozna.
/// </summary>
public static partial class PlaceholderConverter
{
    [GeneratedRegex(@"\$\{(?:env:)?([A-Za-z_][A-Za-z0-9_]*)(:-[^}]*)?\}")]
    private static partial Regex EnvRef();

    private static readonly HashSet<string> VsCodeOnly = new(StringComparer.OrdinalIgnoreCase)
        { "workspaceFolder", "userHome", "workspaceFolderBasename", "pathSeparator" };

    public static (JsonObject Entry, IReadOnlyList<string> Warnings) Convert(JsonObject entry, JsonSectionTarget target)
    {
        var warnings = new HashSet<string>();
        var copy = (JsonObject)entry.DeepClone();
        Walk(copy, s => EnvRef().Replace(s, m =>
        {
            var name = m.Groups[1].Value;
            if (VsCodeOnly.Contains(name))
            {
                if (target is not VsCodeTarget) warnings.Add($"{m.Value} pozna samo VS Code – v {target.DisplayName} ostane dobesedno.");
                return m.Value;
            }
            var converted = target.EnvPlaceholder(name);
            if (converted is null)
            {
                warnings.Add($"{target.DisplayName} ne razreši sklicev, kot je {m.Value} – vrednost bo dobesedna.");
                return m.Value;
            }
            if (m.Groups[2].Success && target is VsCodeTarget)
                warnings.Add($"Privzeta vrednost v {m.Value} v VS Code ni podprta.");
            return target is VsCodeTarget ? converted : converted.TrimEnd('}') + m.Groups[2].Value + "}";
        }));
        Walk(copy, s =>
        {
            if (s.Contains("${input:", StringComparison.OrdinalIgnoreCase) && target is not VsCodeTarget)
                warnings.Add($"${{input:…}} pozna samo VS Code – v {target.DisplayName} ne bo deloval.");
            return s;
        });
        return (copy, warnings.ToList());
    }

    private static void Walk(JsonNode? node, Func<string, string> f)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (o[key] is JsonValue v && v.TryGetValue<string>(out var s)) o[key] = f(s);
                    else Walk(o[key], f);
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) a[i] = f(s);
                    else Walk(a[i], f);
                }
                break;
        }
    }
}
