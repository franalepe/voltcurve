using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using VoltCurve.App.Services;
using VoltCurve.Optimization;

namespace VoltCurve.App.Views;

/// <summary>Settings page: language, demo mode, startup profile and a few paths.</summary>
public sealed partial class SettingsPage : Page
{
    private bool updating;
    private bool updatingLanguage;
    private bool updatingOverlay;
    private bool overlaySubscribed;

    public SettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        var session = GpuSession.Current;
        updating = true;
        DemoSwitch.IsOn = session.DemoMode;
        updating = false;
        BusyBar.IsOpen = false;
        LanguageBar.IsOpen = false;
        StartupBar.IsOpen = false;

        var settings = OverlayController.Current?.Settings ?? AppSettings.Load();
        updatingLanguage = true;
        LanguageBox.SelectedIndex = settings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        updatingLanguage = false;

        if (!overlaySubscribed && OverlayController.Current is { } controller)
        {
            controller.StateChanged += OnOverlayStateChanged;
            overlaySubscribed = true;
        }

        SyncOverlayControls();

        VersionText.Text = Loc.Format("Settings_Version", typeof(SettingsPage).Assembly.GetName().Version);
        SessionsText.Text = Loc.Format("Settings_SessionsFolder", JsonSessionStore.DefaultDirectory);
        ProfilesText.Text = Loc.Format("Settings_ProfilesFolder", session.ProfileStore.ProfilesDirectory);
        IssuesText.Text = Loc.Format("Settings_Issues", IssueStore.Load().Count, IssueStore.FilePath);
        IssuesBar.IsOpen = false;
        _ = UpdateStartupStateAsync();
    }

    /// <summary>Saves the chosen UI language; it takes effect after a restart.</summary>
    private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingLanguage) return;
        var tag = (LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "es";
        if (OverlayController.Current is { } controller)
            controller.RefreshLanguage(tag);
        else
            AppSettings.Save(AppSettings.Load() with { Language = tag });
        LanguageBar.Title = Loc.Get("SettingsLanguageSaved");
        LanguageBar.Message = Loc.Get("SettingsLanguageRestartHint");
        LanguageBar.Severity = InfoBarSeverity.Success;
        LanguageBar.IsOpen = true;
    }

    private void OnOverlayStateChanged() => SyncOverlayControls();

    private void SyncOverlayControls()
    {
        var controller = OverlayController.Current;
        var settings = controller?.Settings ?? AppSettings.Load();
        updatingOverlay = true;
        OverlaySwitch.IsOn = controller?.IsVisible ?? settings.OverlayEnabled;
        OverlayCornerBox.SelectedIndex = settings.OverlayCorner switch
        {
            OverlayCorner.TopLeft => 1,
            OverlayCorner.BottomRight => 2,
            OverlayCorner.BottomLeft => 3,
            _ => 0,
        };
        OverlayScaleBox.SelectedIndex = settings.OverlayScale switch
        {
            OverlayScale.Small => 0,
            OverlayScale.Large => 2,
            _ => 1,
        };
        MinimizeToTraySwitch.IsOn = settings.MinimizeToTray;
        MinimizeToTrayButton.IsEnabled = controller is { IsVisible: true };
        updatingOverlay = false;
    }

    private void OverlaySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (updatingOverlay) return;
        OverlayController.Current?.SetVisible(OverlaySwitch.IsOn);
        MinimizeToTrayButton.IsEnabled = OverlayController.Current is { IsVisible: true };
    }

    private void OverlayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => SaveOverlayOptions();

    private void OverlayTray_Toggled(object sender, RoutedEventArgs e) => SaveOverlayOptions();

    private void SaveOverlayOptions()
    {
        if (updatingOverlay) return;
        var cornerTag = (OverlayCornerBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var scaleTag = (OverlayScaleBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var corner = Enum.TryParse<OverlayCorner>(cornerTag, out var c) ? c : OverlayCorner.TopRight;
        var scale = Enum.TryParse<OverlayScale>(scaleTag, out var s) ? s : OverlayScale.Normal;
        OverlayController.Current?.UpdatePreferences(corner, scale, MinimizeToTraySwitch.IsOn);
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e) =>
        OverlayController.Current?.RequestMinimizeToTray();

    /// <summary>Restarts the app so the new language applies.</summary>
    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (GpuSession.Current.IsBusy)
        {
            BusyBar.IsOpen = true;
            return;
        }

        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        var pass = GpuSession.Current.Options.PassThrough;
        var addedSimulate = false;
        for (var i = 0; i < pass.Count; i++)
        {
            if (pass[i].Equals("--lang", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (pass[i].Equals("--simulate", StringComparison.OrdinalIgnoreCase))
            {
                if (!GpuSession.Current.DemoMode) continue;
                addedSimulate = true;
            }

            start.ArgumentList.Add(pass[i]);
        }

        if (GpuSession.Current.DemoMode && !addedSimulate) start.ArgumentList.Add("--simulate");
        Process.Start(start);
        Application.Current.Exit();
    }

    /// <summary>Shows the saved startup profile and whether the logon task is installed.</summary>
    private async Task UpdateStartupStateAsync()
    {
        var profile = StartupProfileStore.Load();
        bool installed;
        try
        {
            installed = await Task.Run(StartupTask.IsInstalled);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            installed = false;
        }

        RemoveStartupButton.IsEnabled = profile is not null || installed;
        if (profile is null)
        {
            StartupText.Text = Loc.Get("SettingsStartupNone");
            return;
        }

        StartupText.Text = installed
            ? Loc.Format("SettingsStartupActive", profile.ProfileName, Fmt.UvAsMv(profile.CapVoltageUv), Fmt.Watts(profile.ExpectedPowerW))
            : Loc.Get("SettingsStartupTaskMissing");
    }

    /// <summary>Deletes the saved startup profile and its logon task; the curve currently on the GPU stays.</summary>
    private async void RemoveStartup_Click(object sender, RoutedEventArgs e)
    {
        var answer = await Dialogs.ShowAsync(
            Loc.Get("SettingsStartupRemoveTitle"), Loc.Get("SettingsStartupRemoveMessage"),
            Loc.Get("SettingsStartupRemoveConfirm"), null, Loc.Get("Dialog_Cancel"));
        if (answer != ContentDialogResult.Primary) return;

        try
        {
            await Task.Run(() =>
            {
                StartupTask.Uninstall();
                StartupProfileStore.Clear();
            });
            ProfileLibraryStore.NotifyChanged();
            StartupBar.Title = Loc.Get("SettingsStartupRemoved");
            StartupBar.Message = string.Empty;
            StartupBar.Severity = InfoBarSeverity.Success;
            StartupBar.IsOpen = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            StartupBar.Title = Loc.Get("SettingsStartupRemoveFailed");
            StartupBar.Message = ex.Message;
            StartupBar.Severity = InfoBarSeverity.Error;
            StartupBar.IsOpen = true;
        }

        await UpdateStartupStateAsync();
    }

    /// <summary>Deletes the observations that make the next run exclude flagged voltages.</summary>
    private async void ClearIssues_Click(object sender, RoutedEventArgs e)
    {
        var answer = await Dialogs.ShowAsync(
            Loc.Get("SettingsClearIssuesTitle"), Loc.Get("SettingsClearIssuesMessage"),
            Loc.Get("SettingsClearIssuesConfirm"), null, Loc.Get("Dialog_Cancel"));
        if (answer != ContentDialogResult.Primary) return;
        IssueStore.Clear();
        IssuesText.Text = Loc.Format("Settings_Issues", 0, IssueStore.FilePath);
        IssuesBar.Title = Loc.Get("SettingsIssuesCleared");
        IssuesBar.Message = string.Empty;
        IssuesBar.IsOpen = true;
    }

    /// <summary>Switches between the real and the simulated GPU; refused while an operation runs.</summary>
    private void DemoSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (updating) return;
        var session = GpuSession.Current;
        if (session.IsBusy)
        {
            updating = true;
            DemoSwitch.IsOn = session.DemoMode;
            updating = false;
            BusyBar.IsOpen = true;
            return;
        }

        session.Open(DemoSwitch.IsOn);
        ProfilesText.Text = Loc.Format("Settings_ProfilesFolder", session.ProfileStore.ProfilesDirectory);
    }
}
