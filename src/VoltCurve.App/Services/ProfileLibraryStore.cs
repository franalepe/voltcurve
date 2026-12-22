using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoltCurve.Core;
using VoltCurve.Optimization;

namespace VoltCurve.App.Services;

/// <summary>A named curve profile saved by the user for a specific NVIDIA GPU.</summary>
public sealed record SavedProfile(
    string Id,
    string Name,
    string GpuName,
    uint DeviceId,
    uint SubsystemId,
    uint BusNumber,
    int CapVoltageUv,
    int CapClockKhz,
    double ExpectedPowerW,
    double ExpectedRelativePerformance,
    double ExpectedTemperatureC,
    bool Validated,
    IReadOnlyList<int> VoltagesUv,
    IReadOnlyList<int> StockKhz,
    IReadOnlyList<int> OffsetsKhz,
    DateTimeOffset SavedAt)
{
    [JsonIgnore]
    public int PointCount => OffsetsKhz.Count;

    public bool BelongsTo(GpuIdentity gpu) =>
        DeviceId == gpu.DeviceId && SubsystemId == gpu.SubsystemId && BusNumber == gpu.BusNumber;

    public StartupProfile ToStartupProfile() => new(
        GpuName, DeviceId, SubsystemId, BusNumber,
        Name, CapVoltageUv, CapClockKhz, ExpectedPowerW, ExpectedRelativePerformance, Validated,
        VoltagesUv, StockKhz, OffsetsKhz, DateTimeOffset.Now);

    public static SavedProfile FromStartupProfile(StartupProfile p) => new(
        Guid.NewGuid().ToString("N"),
        p.ProfileName,
        p.GpuName,
        p.DeviceId,
        p.SubsystemId,
        p.BusNumber,
        p.CapVoltageUv,
        p.CapClockKhz,
        p.ExpectedPowerW,
        p.ExpectedRelativePerformance,
        0,
        p.Validated,
        p.VoltagesUv,
        p.StockKhz,
        p.OffsetsKhz,
        p.SavedAt);
}

/// <summary>Summary of the curve currently loaded on the GPU.</summary>
public sealed record ActiveProfileInfo(
    string Name,
    string Detail,
    bool IsStock,
    string? MatchedProfileId,
    bool IsStartupMatch,
    string? StartupProfileName);

/// <summary>Stores the user's named GPU profiles under %LOCALAPPDATA%\VoltCurve\profiles.json.</summary>
public static class ProfileLibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppDataFolder.Path, "profiles.json");

    /// <summary>Raised whenever profiles are saved, deleted or startup status changes.</summary>
    public static event Action? Changed;

    public static void NotifyChanged() => Changed?.Invoke();

    public static IReadOnlyList<SavedProfile> LoadAll()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var list = JsonSerializer.Deserialize<List<SavedProfile>>(File.ReadAllText(FilePath), JsonOptions) ?? [];
            return
            [
                .. list.Where(p => p is { OffsetsKhz.Count: > 0 }
                                   && p.VoltagesUv.Count == p.OffsetsKhz.Count
                                   && p.StockKhz.Count == p.OffsetsKhz.Count),
            ];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<SavedProfile> For(GpuIdentity gpu)
    {
        EnsureStartupImported(gpu);
        return [.. LoadAll().Where(p => p.BelongsTo(gpu)).OrderByDescending(p => p.SavedAt)];
    }

    /// <summary>Adds a new profile or updates an existing one with the same Id (or same name on the same GPU).</summary>
    public static SavedProfile Save(SavedProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.OffsetsKhz.Count == 0
            || profile.OffsetsKhz.Count != profile.VoltagesUv.Count
            || profile.OffsetsKhz.Count != profile.StockKhz.Count)
            throw new ArgumentException("The profile lists must have the same non-zero length.", nameof(profile));

        var all = LoadAll().ToList();
        var existingIndex = all.FindIndex(p =>
            p.Id == profile.Id
            || (p.DeviceId == profile.DeviceId && p.SubsystemId == profile.SubsystemId && p.BusNumber == profile.BusNumber
                && p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)));
        if (existingIndex >= 0)
        {
            profile = profile with { Id = all[existingIndex].Id };
            all[existingIndex] = profile;
        }
        else
        {
            all.Add(profile);
        }

        WriteAll(all);
        Changed?.Invoke();
        return profile;
    }

    /// <summary>Ensures a startup profile already saved on disk also appears in the user's profile library.</summary>
    public static void EnsureStartupImported(GpuIdentity gpu)
    {
        var startup = StartupProfileStore.Load();
        if (startup is null
            || startup.DeviceId != gpu.DeviceId
            || startup.SubsystemId != gpu.SubsystemId
            || startup.BusNumber != gpu.BusNumber)
            return;

        var all = LoadAll().ToList();
        var startupOffsets = new CurveOffsets(startup.OffsetsKhz);
        if (all.Any(p => p.BelongsTo(gpu) && startupOffsets.Matches(p.OffsetsKhz))) return;

        all.Add(SavedProfile.FromStartupProfile(startup));
        try
        {
            WriteAll(all);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Delete(string id)
    {
        var all = LoadAll().ToList();
        if (all.RemoveAll(p => p.Id == id) == 0) return;
        WriteAll(all);
        Changed?.Invoke();
    }

    private static void WriteAll(IReadOnlyList<SavedProfile> profiles)
    {
        Directory.CreateDirectory(AppDataFolder.Path);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profiles, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }
}

/// <summary>Identifies which saved profile, startup profile, or stock curve is currently active on the GPU.</summary>
public static class ActiveProfileMatcher
{
    public static ActiveProfileInfo Describe(
        GpuIdentity gpu, StockCurve stock, CurveOffsets? currentOffsets, OptimizationResult? lastResult)
    {
        var startup = StartupProfileStore.Load();
        var startupMatchesGpu = startup is not null
            && startup.DeviceId == gpu.DeviceId
            && startup.SubsystemId == gpu.SubsystemId
            && startup.BusNumber == gpu.BusNumber;
        var startupName = startupMatchesGpu ? startup!.ProfileName : null;

        if (currentOffsets is null || currentOffsets.OffsetsKhz.Count != stock.Points.Count)
            return new ActiveProfileInfo(Loc.Get("Profile_Unknown"), string.Empty, false, null, false, startupName);

        if (currentOffsets.IsStock())
        {
            var (capUv, capKhz) = Peak(stock, currentOffsets);
            return new ActiveProfileInfo(
                Loc.Get("Profile_Stock"),
                Loc.Format("Profile_DetailBasic", Fmt.UvAsMv(capUv), Fmt.KhzAsMhz(capKhz)),
                true, null, false, startupName);
        }

        var isStartupActive = startupMatchesGpu && currentOffsets.Matches(startup!.OffsetsKhz);
        var saved = ProfileLibraryStore.For(gpu);
        var matched = saved.FirstOrDefault(p => currentOffsets.Matches(p.OffsetsKhz));
        if (matched is not null)
        {
            var detail = matched.ExpectedPowerW > 0
                ? Loc.Format("Profile_DetailFull", Fmt.UvAsMv(matched.CapVoltageUv), Fmt.KhzAsMhz(matched.CapClockKhz),
                    Fmt.Watts(matched.ExpectedPowerW), Fmt.Percent(matched.ExpectedRelativePerformance))
                : Loc.Format("Profile_DetailBasic", Fmt.UvAsMv(matched.CapVoltageUv), Fmt.KhzAsMhz(matched.CapClockKhz));
            return new ActiveProfileInfo(matched.Name, detail, false, matched.Id, isStartupActive, startupName);
        }

        if (isStartupActive)
        {
            var s = startup!;
            var detail = s.ExpectedPowerW > 0
                ? Loc.Format("Profile_DetailFull", Fmt.UvAsMv(s.CapVoltageUv), Fmt.KhzAsMhz(s.CapClockKhz),
                    Fmt.Watts(s.ExpectedPowerW), Fmt.Percent(s.ExpectedRelativePerformance))
                : Loc.Format("Profile_DetailBasic", Fmt.UvAsMv(s.CapVoltageUv), Fmt.KhzAsMhz(s.CapClockKhz));
            return new ActiveProfileInfo(s.ProfileName, detail, false, null, true, startupName);
        }

        if (lastResult is { Proposals.Count: > 0 })
        {
            var matchedProposal = lastResult.Proposals.FirstOrDefault(p => currentOffsets.Matches(p.Offsets.OffsetsKhz));
            if (matchedProposal is not null)
            {
                var (pUv, pKhz) = Peak(stock, matchedProposal.Offsets);
                var title = matchedProposal.Kind == ProposalKind.Anchor
                    ? Loc.Format("Proposal_Anchor", Fmt.UvAsMv(matchedProposal.CapAnchor.VoltageUv))
                    : Loc.Get("Proposal_" + matchedProposal.Kind);
                var detail = matchedProposal.ExpectedPowerW > 0
                    ? Loc.Format("Profile_DetailFull", Fmt.UvAsMv(pUv), Fmt.KhzAsMhz(pKhz),
                        Fmt.Watts(matchedProposal.ExpectedPowerW), Fmt.Percent(matchedProposal.ExpectedRelativePerformance))
                    : Loc.Format("Profile_DetailBasic", Fmt.UvAsMv(pUv), Fmt.KhzAsMhz(pKhz));
                return new ActiveProfileInfo(title, detail, false, null, false, startupName);
            }
        }

        var (customUv, customKhz) = Peak(stock, currentOffsets);
        return new ActiveProfileInfo(
            Loc.Get("Profile_Custom"),
            Loc.Format("Profile_DetailBasic", Fmt.UvAsMv(customUv), Fmt.KhzAsMhz(customKhz)),
            false, null, false, startupName);
    }

    private static (int VoltageUv, int Khz) Peak(StockCurve stock, CurveOffsets offsets)
    {
        var max = int.MinValue;
        var capUv = 0;
        for (var i = 0; i < stock.Points.Count; i++)
        {
            var khz = stock.Points[i].StockKhz + offsets.OffsetsKhz[i];
            if (khz > max)
            {
                max = khz;
                capUv = stock.Points[i].VoltageUv;
            }
        }

        return (capUv, max);
    }
}
