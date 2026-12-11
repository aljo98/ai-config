using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiConfig.Core.Mcp;
using AiConfig.Core.Targets;

namespace AiConfig.Core.Secrets;

/// <summary>Uporabniške spremenljivke okolja (HKCU\Environment) – zamenljivo v testih.</summary>
public interface IUserEnvironment
{
    string? Get(string name);
    void Set(string name, string value);
}

public sealed class WindowsUserEnvironment : IUserEnvironment
{
    public string? Get(string name) => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
    public void Set(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
        Environment.SetEnvironmentVariable(name, value); // tudi v tem procesu (testi takoj)
    }
}

/// <param name="Section">"env" ali "headers"</param>
public sealed record SecretMove(string Section, string Key, string VarName);

/// <summary>
/// Premik skrivnosti iz deljene datoteke (.mcp.json, .vscode/mcp.json): vrednost gre v Credential Manager
/// (vir resnice) in v uporabniško spremenljivko okolja; v datoteki ostane samo sklic ${...}.
/// Uporabniška spremenljivka je potrebna, ker jo Claude Code / VS Code razrešita ob zagonu strežnika.
/// </summary>
public static partial class SecretMover
{
    [GeneratedRegex("[^A-Z0-9_]+")]
    private static partial Regex NonVar();

    public static string VarNameFor(string server, string key)
    {
        var s = NonVar().Replace($"{server}_{key}".ToUpperInvariant(), "_").Trim('_');
        return char.IsDigit(s[0]) ? "_" + s : s;
    }

    public static IReadOnlyList<SecretMove> Find(McpServerDef def)
    {
        var res = new List<SecretMove>();
        foreach (var (section, dict) in new[] { ("env", def.Env), ("headers", def.Headers) })
            foreach (var (k, v) in dict)
                if (SecretMask.IsSensitiveName(k) && !string.IsNullOrEmpty(v) && !SecretMask.ContainsPlaceholder(v))
                    res.Add(new SecretMove(section, k, VarNameFor(def.Name, k)));
        return res;
    }

    /// <summary>
    /// Pripravi nov vnos s sklici in seznam vrednosti za shranjevanje – brez stranskih učinkov,
    /// da gre lahko najprej skozi predogled. Ob konfliktu z obstoječo spremenljivko vrže izjemo.
    /// </summary>
    public static (JsonObject Entry, IReadOnlyList<(SecretMove Move, string Value)> Values) Prepare(
        JsonSectionTarget target, JsonObject rawEntry, IReadOnlyList<SecretMove> moves, IUserEnvironment env)
    {
        var entry = (JsonObject)rawEntry.DeepClone();
        var values = new List<(SecretMove, string)>();
        foreach (var m in moves)
        {
            var value = entry[m.Section]?[m.Key]?.ToString()
                        ?? throw new InvalidOperationException($"{m.Section}.{m.Key} ne obstaja");
            var existing = env.Get(m.VarName);
            if (existing is not null && existing != value)
                throw new InvalidOperationException($"Uporabniška spremenljivka {m.VarName} že obstaja z drugo vrednostjo – uredi jo ročno.");
            entry[m.Section]![m.Key] = target.EnvPlaceholder(m.VarName)
                ?? throw new InvalidOperationException($"{target.DisplayName} ne podpira sklicev na spremenljivke okolja");
            values.Add((m, value));
        }
        return (entry, values);
    }

    /// <summary>Shrani vrednosti v Credential Manager in uporabniške spremenljivke (po potrditvi predogleda).</summary>
    public static void Persist(IReadOnlyList<(SecretMove Move, string Value)> values, ISecretStore store, IUserEnvironment env)
    {
        foreach (var (m, value) in values)
        {
            store.Write(m.VarName, value);
            env.Set(m.VarName, value);
        }
    }
}
