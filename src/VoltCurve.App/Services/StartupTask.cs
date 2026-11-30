using System.Diagnostics;

namespace VoltCurve.App.Services;

/// <summary>
/// The Windows Task Scheduler entry that applies the saved profile at logon. It runs elevated (highest
/// privileges), so the curve can be written without an UAC prompt and without Afterburner.
/// </summary>
public static class StartupTask
{
    public const string TaskName = "VoltCurve Apply Profile";

    /// <summary>True if the scheduled task exists.</summary>
    public static bool IsInstalled()
    {
        var (exitCode, _, _) = Run(["/Query", "/TN", TaskName]);
        return exitCode == 0;
    }

    /// <summary>Creates or replaces the logon task for the running executable.</summary>
    /// <exception cref="InvalidOperationException">Task Scheduler rejected the task.</exception>
    public static void Install()
    {
        var exe = Environment.ProcessPath
                  ?? throw new InvalidOperationException("The executable path is unavailable.");
        var command = $"\"{exe}\" --apply-profile";
        var (exitCode, output, error) = Run(
        [
            "/Create", "/TN", TaskName, "/TR", command,
            "/SC", "ONLOGON", "/RL", "HIGHEST", "/DELAY", "0000:30", "/F",
        ]);
        if (exitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim());
    }

    /// <summary>Deletes the logon task; a missing task is not an error.</summary>
    public static void Uninstall()
    {
        var (exitCode, output, error) = Run(["/Delete", "/TN", TaskName, "/F"]);
        if (exitCode != 0 && IsInstalled())
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim());
    }

    private static (int ExitCode, string Output, string Error) Run(IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
                            ?? throw new InvalidOperationException("Task Scheduler could not be started.");
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        var error = errorTask.GetAwaiter().GetResult();
        process.WaitForExit();
        return (process.ExitCode, output, error);
    }
}
