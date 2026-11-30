using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Globalization;
using VoltCurve.App.Services;
using VoltCurve.Optimization;

namespace VoltCurve.App;

/// <summary>Application entry point: applies command-line options, opens the GPU session and shows the main window.</summary>
public partial class App : Application
{
    private MainWindow? window;

    public App()
    {
        Options = AppOptions.Parse(Environment.GetCommandLineArgs().Skip(1).ToList());
        ApplyLanguage(Options.Language ?? AppSettings.Load().Language);
        InitializeComponent();
        UnhandledException += (_, e) => LogCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);
    }

    public AppOptions Options { get; }

    /// <summary>Writes an unhandled exception to %LOCALAPPDATA%\VoltCurve\crash.log.</summary>
    private static void LogCrash(Exception? ex)
    {
        try
        {
            var dir = AppDataFolder.Path;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"{DateTime.Now:s} {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Sets the UI and number-format culture; uses the saved preference and defaults to Spanish.</summary>
    private static void ApplyLanguage(string? language)
    {
        var target = string.IsNullOrWhiteSpace(language) ? "es" : language;
        try
        {
            ApplicationLanguages.PrimaryLanguageOverride = target;
            var culture = CultureInfo.GetCultureInfo(target);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch (CultureNotFoundException)
        {
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        GpuSession.Create(Options, DispatcherQueue.GetForCurrentThread());
        window = new MainWindow();
        window.Activate();
    }
}
