using System.IO;
using System.Text.Json;

namespace AiConfig.App;

/// <summary>Lastne nastavitve aplikacije (samo udobje: zadnja mapa ipd.), ne konfiguracija ciljev.</summary>
public sealed class AppSettings
{
    public string? LastProjectDir { get; set; }
    /// <summary>Potrjene projektne MCP datoteke: pot → SHA-256 vsebine.</summary>
    public Dictionary<string, string> TrustedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiConfig");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* ni kritično */ }
    }
}
