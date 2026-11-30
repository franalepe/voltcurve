using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoltCurve.Optimization;

namespace VoltCurve.App.Services;

/// <summary>
/// A curve saved by VoltCurve and applied at Windows logon without Afterburner. The voltages and stock clocks
/// are stored so the profile is only applied to the same silicon.
/// </summary>
public sealed record StartupProfile(
    string GpuName, uint DeviceId, uint SubsystemId, uint BusNumber,
    string ProfileName, int CapVoltageUv, int CapClockKhz,
    double ExpectedPowerW, double ExpectedRelativePerformance, bool Validated,
    IReadOnlyList<int> VoltagesUv, IReadOnlyList<int> StockKhz, IReadOnlyList<int> OffsetsKhz,
    DateTimeOffset SavedAt)
{
    [JsonIgnore]
    public int PointCount => OffsetsKhz.Count;
}

/// <summary>Stores the profile applied at logon under %LOCALAPPDATA%\VoltCurve\startup-profile.json.</summary>
public static class StartupProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppDataFolder.Path, "startup-profile.json");

    public static StartupProfile? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var profile = JsonSerializer.Deserialize<StartupProfile>(File.ReadAllText(FilePath), JsonOptions);
            return profile is { OffsetsKhz.Count: > 0 }
                   && profile.VoltagesUv.Count == profile.OffsetsKhz.Count
                   && profile.StockKhz.Count == profile.OffsetsKhz.Count
                ? profile
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Save(StartupProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.OffsetsKhz.Count != profile.VoltagesUv.Count || profile.OffsetsKhz.Count != profile.StockKhz.Count)
            throw new ArgumentException("The profile lists must have the same length.", nameof(profile));

        Directory.CreateDirectory(AppDataFolder.Path);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profile, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }

    public static void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}
