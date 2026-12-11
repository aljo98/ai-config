using System.Text.RegularExpressions;

namespace AiConfig.Core.Sql;

/// <summary>Ena baza MCP sql-anywhere (REMOTE_DB_&lt;ALIAS&gt;_*). Geslo se nikoli ne bere v UI – samo HasPassword.</summary>
public sealed record SqlDatabase
{
    public string Alias { get; init; } = "";
    public string Label { get; init; } = "";
    public string Role { get; init; } = "both";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 2642;
    public string Name { get; init; } = "";
    public string Engine { get; init; } = "";
    public string Driver { get; init; } = "";
    public string User { get; init; } = "";
    public bool HasPassword { get; init; }
    public bool ReadOnly { get; init; } = true;
    public int MaxConnections { get; init; } = 5;
    /// <summary>Novo geslo iz UI; prazno/null = ohrani obstoječe.</summary>
    public string? NewPassword { get; init; }
}

public sealed class SqlConfigException(string message) : Exception(message);

/// <summary>Pravila za ključe REMOTE_DATABASES in REMOTE_DB_* (branje in načrt posodobitve).</summary>
public static partial class SqlDbConfig
{
    public static readonly string[] Fields = ["HOST", "PORT", "NAME", "ENGINE", "DRIVER", "USER", "PASS", "READ_ONLY", "ROLE", "LABEL", "MAX_CONNECTIONS"];
    public const int MaxDatabases = 20;
    private static readonly Dictionary<string, string> Defaults = new()
        { ["PORT"] = "2642", ["READ_ONLY"] = "true", ["ROLE"] = "both", ["MAX_CONNECTIONS"] = "5" };

    private static readonly Dictionary<string, string> LegacyRemote = new()
    {
        ["HOST"] = "REMOTE_DB_HOST", ["PORT"] = "REMOTE_DB_PORT", ["NAME"] = "REMOTE_DB_NAME", ["USER"] = "REMOTE_DB_USER",
        ["PASS"] = "REMOTE_DB_PASS", ["ENGINE"] = "REMOTE_DB_ENGINE", ["DRIVER"] = "REMOTE_DB_DRIVER",
    };

    [GeneratedRegex("[^A-Z0-9]+")] private static partial Regex NonAlnum();
    [GeneratedRegex("^[a-z][a-z0-9_]{0,30}$")] private static partial Regex AliasRe();
    [GeneratedRegex("^(metadata|data|both)$")] private static partial Regex RoleRe();
    [GeneratedRegex("^[A-Za-z0-9.-]{1,253}$")] private static partial Regex HostRe();
    [GeneratedRegex(@"^[\w.-]{1,64}$")] private static partial Regex NameRe();
    [GeneratedRegex(@"^[\w .-]{1,64}$")] private static partial Regex DriverRe();
    [GeneratedRegex(@"^[^\s;={}'""]{1,64}$")] private static partial Regex UserRe();
    [GeneratedRegex(@"^[^\r\n'""]{0,80}$")] private static partial Regex LabelRe();
    [GeneratedRegex(@"[\r\n;{}']")] private static partial Regex BadPassRe();

    public static string EnvAlias(string alias) => NonAlnum().Replace(alias.Trim().ToUpperInvariant(), "_");
    public static string KeyOf(string alias, string field) => $"REMOTE_DB_{EnvAlias(alias)}_{field}";

    public static string? Get(IReadOnlyDictionary<string, string> env, string alias, string field)
    {
        if (env.TryGetValue(KeyOf(alias, field), out var v)) return v;
        return alias == "remote" && LegacyRemote.TryGetValue(field, out var legacy) && env.TryGetValue(legacy, out var lv) ? lv : null;
    }

    public static IReadOnlyList<string> Aliases(IReadOnlyDictionary<string, string> env) =>
        (env.GetValueOrDefault("REMOTE_DATABASES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IReadOnlyList<SqlDatabase> Read(IReadOnlyDictionary<string, string> env) =>
        Aliases(env).Select(alias => new SqlDatabase
        {
            Alias = alias,
            Label = Get(env, alias, "LABEL") ?? "",
            Role = (Get(env, alias, "ROLE") ?? "both").ToLowerInvariant(),
            Host = Get(env, alias, "HOST") ?? "",
            Port = int.TryParse(Get(env, alias, "PORT"), out var p) && p > 0 ? p : 2642,
            Name = Get(env, alias, "NAME") ?? "",
            Engine = Get(env, alias, "ENGINE") ?? "",
            Driver = Get(env, alias, "DRIVER") ?? "",
            User = Get(env, alias, "USER") ?? "",
            HasPassword = !string.IsNullOrEmpty(Get(env, alias, "PASS")),
            ReadOnly = !string.Equals(Get(env, alias, "READ_ONLY") ?? "true", "false", StringComparison.OrdinalIgnoreCase),
            MaxConnections = int.TryParse(Get(env, alias, "MAX_CONNECTIONS"), out var mc) && mc > 0 ? mc : 5,
        }).ToList();

    private static string Check(string? value, Regex re, string label, string alias, bool optional = false)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0 && optional) return "";
        if (!re.IsMatch(v)) throw new SqlConfigException($"Baza \"{alias}\": neveljavna vrednost polja {label}");
        return v;
    }

    /// <summary>Iz seznama baz izračuna spremembe ključev: KLJUČ → vrednost | null (= odstrani).</summary>
    public static Dictionary<string, string?> PlanUpdate(IReadOnlyDictionary<string, string> env, IReadOnlyList<SqlDatabase> list)
    {
        if (list.Count == 0) throw new SqlConfigException("Seznam baz je prazen");
        if (list.Count > MaxDatabases) throw new SqlConfigException($"Največ {MaxDatabases} baz");
        var current = Aliases(env).ToHashSet();
        var seen = new HashSet<string>();
        var updates = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var d in list)
        {
            var alias = Check(d.Alias, AliasRe(), "alias (male črke, številke, _)", string.IsNullOrEmpty(d.Alias) ? "?" : d.Alias);
            if (!seen.Add(EnvAlias(alias))) throw new SqlConfigException($"Alias \"{alias}\" je podvojen");
            var pass = d.NewPassword ?? "";
            // Nedokončan obstoječ vnos (brez strežnika in gesla – MCP ga preskoči): pusti nespremenjen.
            if (current.Contains(alias) && string.IsNullOrWhiteSpace(d.Host) && pass.Length == 0
                && Get(env, alias, "HOST") is null && Get(env, alias, "PASS") is null) continue;

            var role = Check(string.IsNullOrEmpty(d.Role) ? "both" : d.Role, RoleRe(), "vloga", alias);
            if (d.Port is < 1 or > 65535) throw new SqlConfigException($"Baza \"{alias}\": port mora biti 1-65535");
            if (d.MaxConnections is < 1 or > 20) throw new SqlConfigException($"Baza \"{alias}\": največ povezav mora biti 1-20");
            if (pass.Length > 0 && (pass.Length > 200 || BadPassRe().IsMatch(pass)))
                throw new SqlConfigException($"Baza \"{alias}\": geslo ne sme vsebovati ; {{ }} ' ali preloma vrstice");
            if (pass.Length == 0 && string.IsNullOrEmpty(Get(env, alias, "PASS")))
                throw new SqlConfigException($"Baza \"{alias}\": manjka geslo");

            var values = new Dictionary<string, string>
            {
                ["HOST"] = Check(d.Host, HostRe(), "strežnik", alias),
                ["PORT"] = d.Port.ToString(),
                ["NAME"] = Check(d.Name, NameRe(), "baza", alias),
                ["ENGINE"] = Check(d.Engine, NameRe(), "engine", alias, true),
                ["DRIVER"] = Check(d.Driver, DriverRe(), "gonilnik", alias, true),
                ["USER"] = Check(d.User, UserRe(), "uporabnik", alias),
                ["READ_ONLY"] = d.ReadOnly ? "true" : "false",
                ["ROLE"] = role,
                ["LABEL"] = Check(d.Label, LabelRe(), "oznaka", alias, true),
                ["MAX_CONNECTIONS"] = d.MaxConnections.ToString(),
            };
            foreach (var (field, v) in values)
            {
                var cur = Get(env, alias, field);
                // Brez nepotrebnih zapisov: enaka vrednost (tudi prek starih REMOTE_DB_* ključev) ali
                // manjkajoč ključ s privzeto vrednostjo – MCP prebere enako.
                if (v.Length == 0 ? cur is null || cur.Length == 0 && !env.ContainsKey(KeyOf(alias, field)) : cur == v) continue;
                if (cur is null && Defaults.TryGetValue(field, out var def) && def == v) continue;
                updates[KeyOf(alias, field)] = v.Length == 0 ? null : v;
            }
            if (pass.Length > 0) updates[KeyOf(alias, "PASS")] = pass;
        }

        foreach (var alias in current)
        {
            if (seen.Contains(EnvAlias(alias))) continue;
            foreach (var f in Fields)
                if (env.ContainsKey(KeyOf(alias, f))) updates[KeyOf(alias, f)] = null;
        }
        updates["REMOTE_DATABASES"] = string.Join(",", list.Select(d => d.Alias.Trim()));
        return updates;
    }

    /// <summary>Samo spremembe glede na trenutno stanje (za predogled in zapis).</summary>
    public static Dictionary<string, string?> Effective(IReadOnlyDictionary<string, string> env, IReadOnlyDictionary<string, string?> updates) =>
        updates.Where(kv => kv.Value is null ? env.ContainsKey(kv.Key) : !env.TryGetValue(kv.Key, out var cur) || cur != kv.Value)
               .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
}
