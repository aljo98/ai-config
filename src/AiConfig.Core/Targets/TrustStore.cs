using System.Security.Cryptography;

namespace AiConfig.Core.Targets;

/// <summary>
/// Potrditve za deljene projektne datoteke (.mcp.json, .vscode/mcp.json): zaupanje velja za
/// točno vsebino (SHA-256). Ko se datoteka spremeni, je potrebna ponovna potrditev.
/// </summary>
public sealed class TrustStore(IDictionary<string, string> approvals)
{
    public static string? Hash(string path)
    {
        try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Key(string path) => Path.GetFullPath(path).ToLowerInvariant();

    public bool IsTrusted(IConfigTarget target)
    {
        if (!target.IsRepoShared) return true;
        var h = Hash(target.FilePath);
        return h is not null && approvals.TryGetValue(Key(target.FilePath), out var ok) && ok == h;
    }

    public void Trust(IConfigTarget target)
    {
        if (Hash(target.FilePath) is { } h) approvals[Key(target.FilePath)] = h;
    }
}
