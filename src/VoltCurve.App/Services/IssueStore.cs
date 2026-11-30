using System.Text;
using System.Text.Json;
using VoltCurve.Core;
using VoltCurve.Optimization;

namespace VoltCurve.App.Services;

/// <summary>A problem the user saw during a test, attributed to the voltage that was being tested.</summary>
public sealed record IssueReport(
    string GpuName, uint DeviceId, uint SubsystemId, uint BusNumber,
    int VoltageMv, IReadOnlyList<string> Symptoms, string? Note, DateTimeOffset At);

/// <summary>Stores the user's observations per GPU under %LOCALAPPDATA%\VoltCurve\issues.json.</summary>
public static class IssueStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppDataFolder.Path, "issues.json");

    public static IReadOnlyList<IssueReport> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            return JsonSerializer.Deserialize<List<IssueReport>>(File.ReadAllText(FilePath), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<IssueReport> For(GpuIdentity gpu) =>
        [.. Load()
            .Where(r => r.DeviceId == gpu.DeviceId && r.SubsystemId == gpu.SubsystemId && r.BusNumber == gpu.BusNumber)
            .OrderBy(r => r.VoltageMv)];

    /// <summary>The highest voltage at which the user saw a problem, or null if there is no observation for this GPU.</summary>
    public static int? HighestFlaggedMv(GpuIdentity gpu)
    {
        var reports = For(gpu);
        return reports.Count == 0 ? null : reports.Max(r => r.VoltageMv);
    }

    public static void Add(IssueReport report)
    {
        var all = Load().ToList();
        all.Add(report);
        Save(all);
    }

    public static void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    private static void Save(IReadOnlyList<IssueReport> reports)
    {
        Directory.CreateDirectory(AppDataFolder.Path);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(reports, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }
}
