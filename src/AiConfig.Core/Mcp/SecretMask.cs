using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiConfig.Core.Mcp;

/// <summary>Zakrivanje skrivnosti pri prikazu. Placeholderji (${env:X}, ${input:X}) ostanejo vidni.</summary>
public static partial class SecretMask
{
    public const string Masked = "••••••";

    [GeneratedRegex(@"(PASS|PWD|TOKEN|SECRET|KEY|AUTH|CREDENTIAL|COOKIE|SESSION)", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveName();

    [GeneratedRegex(@"^\$\{(env|input|workspaceFolder|userHome)[^}]*\}$", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    // Vrednost v args, ki izgleda kot skrivnost: --token=xxx, --password xxx (naslednji arg), Bearer xxx.
    [GeneratedRegex(@"^(--?[\w-]*(pass|token|secret|key)[\w-]*=)(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ArgWithValue();

    public static bool IsSensitiveName(string name) => SensitiveName().IsMatch(name);
    public static bool IsPlaceholder(string value) => Placeholder().IsMatch(value.Trim());

    public static string Value(string name, string value) =>
        string.IsNullOrEmpty(value) || IsPlaceholder(value) || !IsSensitiveName(name) ? value : Masked;

    public static IReadOnlyList<string> Args(IReadOnlyList<string> args)
    {
        var res = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var m = ArgWithValue().Match(a);
            if (m.Success && !IsPlaceholder(m.Groups[3].Value)) { res.Add(m.Groups[1].Value + Masked); continue; }
            var prev = i > 0 ? args[i - 1] : "";
            res.Add(prev.StartsWith('-') && !prev.Contains('=') && IsSensitiveName(prev) && !IsPlaceholder(a) ? Masked : a);
        }
        return res;
    }

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"\$\{[^}]+\}")]
    private static partial Regex AnyPlaceholder();

    /// <summary>Vrednost vsebuje sklic (npr. "Bearer ${env:TOK}") – ni odprto besedilo.</summary>
    public static bool ContainsPlaceholder(string value) => AnyPlaceholder().IsMatch(value);

    /// <summary>Zakrita celotna sekcija strežnikov (ime → vnos) za predogled diffa.</summary>
    public static string MaskedSection(JsonObject? section)
    {
        var o = new JsonObject();
        if (section is not null)
            foreach (var (name, v) in section)
                o[name] = v is JsonObject entry
                    ? JsonNode.Parse(MaskedJson(McpServerDef.FromJson(name, entry)))
                    : v?.DeepClone();
        return o.ToJsonString(Pretty);
    }

    /// <summary>
    /// Uporabnik ureja zakrit JSON: kjer je ostal "••••••", vrni izvirno vrednost
    /// (env/headers po ključu, args po indeksu, URL userinfo).
    /// </summary>
    public static JsonObject Unmask(JsonObject edited, JsonObject? original)
    {
        var o = (JsonObject)edited.DeepClone();
        if (original is null) return o;
        foreach (var section in new[] { "env", "headers" })
            if (o[section] is JsonObject d && original[section] is JsonObject src)
                foreach (var key in d.Select(kv => kv.Key).ToList())
                    if (d[key]?.ToString() == Masked && src[key] is { } orig) d[key] = orig.DeepClone();
        if (o["args"] is JsonArray arr && original["args"] is JsonArray srcArr)
            for (var i = 0; i < arr.Count && i < srcArr.Count; i++)
            {
                var s = arr[i]?.ToString() ?? "";
                if (s.Contains(Masked) && Args([.. srcArr.Select(x => x?.ToString() ?? "")])[i] == s)
                    arr[i] = srcArr[i]?.DeepClone();
            }
        if (o["url"]?.ToString() is { } url && url.Contains(Masked) && original["url"] is { } ou)
            o["url"] = ou.DeepClone();
        return o;
    }

    /// <summary>Izvirni JSON vnos z zakritimi env/headers/args vrednostmi – za prikaz v UI.</summary>
    public static string MaskedJson(McpServerDef def)
    {
        var o = (JsonObject?)def.Raw?.DeepClone() ?? new JsonObject();
        foreach (var section in new[] { "env", "headers" })
            if (o[section] is JsonObject d)
                foreach (var key in d.Select(kv => kv.Key).ToList())
                    d[key] = Value(key, d[key]?.ToString() ?? "");
        if (o["args"] is JsonArray arr)
            o["args"] = new JsonArray(Args(arr.Select(x => x?.ToString() ?? "").ToList()).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        if (o["url"]?.ToString() is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.UserInfo))
            o["url"] = url.Replace(u.UserInfo + "@", Masked + "@");
        return o.ToJsonString(Pretty);
    }
}
