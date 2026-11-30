using System.Text;
using System.Text.Json;
using VoltCurve.Optimization;

namespace VoltCurve.App.Services;

/// <summary>Preferences that outlive a run, stored under %LOCALAPPDATA%\VoltCurve\settings.json.</summary>
public sealed record AppSettings(string Language = "es")
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppDataFolder.Path, "settings.json");

    /// <summary>Reads the saved preferences, or the defaults when the file is missing or unreadable.</summary>
    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataFolder.Path);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }
}
