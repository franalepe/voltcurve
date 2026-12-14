using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoltCurve.Optimization;

namespace VoltCurve.App.Services;

/// <summary>Screen corner where the floating performance overlay is anchored.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayCorner
{
    TopRight,
    TopLeft,
    BottomRight,
    BottomLeft,
}

/// <summary>Visual size preset for the floating performance overlay.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayScale
{
    Small,
    Normal,
    Large,
}

/// <summary>Preferences that outlive a run, stored under %LOCALAPPDATA%\VoltCurve\settings.json.</summary>
public sealed record AppSettings(
    string Language = "es",
    bool OverlayEnabled = false,
    OverlayCorner OverlayCorner = OverlayCorner.TopRight,
    OverlayScale OverlayScale = OverlayScale.Normal,
    bool MinimizeToTray = true)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppDataFolder.Path, "settings.json");

    /// <summary>Reads the saved preferences, or the defaults when the file is missing or unreadable.</summary>
    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            return Deserialize(File.ReadAllText(FilePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    /// <summary>Deserializes settings JSON, preserving defaults for fields missing in older files.</summary>
    public static AppSettings Deserialize(string json) =>
        JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataFolder.Path);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }
}
