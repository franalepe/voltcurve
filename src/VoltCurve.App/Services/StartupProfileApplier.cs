using VoltCurve.Core;
using VoltCurve.Hardware;
using VoltCurve.Optimization;

namespace VoltCurve.App.Services;

/// <summary>
/// Applies the saved startup profile without starting the UI. Runs from the logon task
/// (<c>VoltCurve.App.exe --apply-profile</c>) and writes a small log for troubleshooting.
/// </summary>
public static class StartupProfileApplier
{
    private const int Attempts = 6;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private const int VoltageToleranceUv = 2_000;

    public static string LogPath => Path.Combine(AppDataFolder.Path, "startup.log");

    /// <summary>Returns 0 when the profile was applied, 2 when none is saved, 3-5 on a mismatch and 1 on failure.</summary>
    public static int Run()
    {
        var profile = StartupProfileStore.Load();
        if (profile is null)
        {
            Log("No hay un perfil guardado para el inicio.");
            return 2;
        }

        Exception? last = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using var gpu = NvidiaGpu.OpenFirst();
                var identity = gpu.Identity;
                if (identity.DeviceId != profile.DeviceId || identity.SubsystemId != profile.SubsystemId
                    || identity.BusNumber != profile.BusNumber)
                {
                    Log($"La GPU actual ({identity.Name}, bus {identity.BusNumber}) no coincide con el perfil ({profile.GpuName}, bus {profile.BusNumber}).");
                    return 3;
                }

                var stock = gpu.ReadStockCurve();
                if (stock.Points.Count != profile.PointCount)
                {
                    Log($"El perfil tiene {profile.PointCount} puntos y la GPU {stock.Points.Count}.");
                    return 4;
                }

                for (var i = 0; i < stock.Points.Count; i++)
                {
                    if (Math.Abs(stock.Points[i].VoltageUv - profile.VoltagesUv[i]) > VoltageToleranceUv)
                    {
                        Log($"El punto {i} está a {stock.Points[i].VoltageUv} µV y el perfil esperaba {profile.VoltagesUv[i]} µV.");
                        return 5;
                    }
                }

                gpu.ApplyOffsets(new CurveOffsets(profile.OffsetsKhz));
                Log($"Perfil '{profile.ProfileName}' aplicado: {profile.CapVoltageUv / 1000.0:0} mV, " +
                    $"{profile.CapClockKhz / 1000.0:0} MHz, {profile.ExpectedPowerW:0.0} W.");
                return 0;
            }
            catch (GpuAccessDeniedException ex)
            {
                Log($"Sin permisos de administrador para aplicar el perfil: {ex.Message}");
                return 1;
            }
            catch (Exception ex) when (ex is GpuControlException or IOException or UnauthorizedAccessException)
            {
                last = ex;
                Log($"Intento {attempt}/{Attempts} falló: {ex.Message}");
                if (attempt < Attempts) Thread.Sleep(RetryDelay);
            }
        }

        Log($"No se pudo aplicar el perfil: {last?.Message}");
        return 1;
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppDataFolder.Path);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:s} {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
