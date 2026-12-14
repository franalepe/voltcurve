using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using VoltCurve.App.Services;
using VoltCurve.Core;

namespace VoltCurve.App.ViewModels;

/// <summary>Selectable card for one saved profile in the Profiles tab.</summary>
public sealed record SavedProfileCard(
    SavedProfile Profile,
    string Name,
    string CapText,
    string PowerText,
    string PerformanceText,
    string SavedAtText,
    bool IsActive,
    bool IsStartup)
{
    public override string ToString() => $"{Name}, {CapText}, {PowerText}";
}

/// <summary>Profiles page: shows which curve is active on the GPU and lets the user switch/manage saved profiles.</summary>
public sealed partial class ProfilesViewModel : ObservableObject
{
    private readonly GpuSession session;
    private CurveOffsets? currentOffsets;

    public ProfilesViewModel(GpuSession session)
    {
        this.session = session;
        ActiveProfileName = string.Empty;
        ActiveProfileDetail = string.Empty;
        StartupSummaryText = string.Empty;
        StatusTitle = string.Empty;
        StatusMessage = string.Empty;
        StatusSeverity = InfoBarSeverity.Informational;

        session.SessionChanged += () => _ = RefreshAsync();
        session.BusyChanged += RefreshCommands;
        session.OffsetsChanged += () => _ = RefreshAsync();
        ProfileLibraryStore.Changed += () => session.Dispatcher.TryEnqueue(() => _ = RefreshAsync());
        _ = RefreshAsync();
    }

    public ObservableCollection<SavedProfileCard> Profiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool HasProfiles { get; set; }

    public bool IsEmpty => !HasProfiles;

    [ObservableProperty]
    public partial SavedProfileCard? SelectedProfile { get; set; }

    [ObservableProperty]
    public partial string ActiveProfileName { get; set; }

    [ObservableProperty]
    public partial string ActiveProfileDetail { get; set; }

    [ObservableProperty]
    public partial bool ActiveIsStartup { get; set; }

    [ObservableProperty]
    public partial bool ActiveIsStock { get; set; }

    [ObservableProperty]
    public partial string StartupSummaryText { get; set; }

    [ObservableProperty]
    public partial bool NotElevated { get; set; }

    [ObservableProperty]
    public partial bool IsStatusOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity StatusSeverity { get; set; }

    [ObservableProperty]
    public partial string StatusTitle { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    partial void OnSelectedProfileChanged(SavedProfileCard? value) => RefreshCommands();

    public async Task RefreshAsync()
    {
        var gpu = session.Gpu;
        var stock = session.Stock;
        NotElevated = gpu is { CanWrite: false };

        if (gpu is null || stock is null)
        {
            currentOffsets = null;
            Profiles.Clear();
            HasProfiles = false;
            SelectedProfile = null;
            ActiveProfileName = Loc.Get("Overview_NoGpu");
            ActiveProfileDetail = string.Empty;
            ActiveIsStartup = false;
            ActiveIsStock = false;
            StartupSummaryText = string.Empty;
            RefreshCommands();
            return;
        }

        try
        {
            currentOffsets = await Task.Run(gpu.ReadOffsets);
        }
        catch (GpuControlException)
        {
            currentOffsets = null;
        }

        if (!ReferenceEquals(gpu, session.Gpu)) return;

        var keepId = SelectedProfile?.Profile.Id;
        var active = ActiveProfileMatcher.Describe(gpu.Identity, stock, currentOffsets, session.LastResult);
        ActiveProfileName = active.Name;
        ActiveProfileDetail = active.Detail;
        ActiveIsStartup = active.IsStartupMatch;
        ActiveIsStock = active.IsStock;
        StartupSummaryText = active.StartupProfileName is { } sName
            ? Loc.Format("Profiles_StartupAssigned", sName)
            : Loc.Get("Profiles_StartupNone");

        var startup = StartupProfileStore.Load();
        var startupOffsets = startup is not null
                             && startup.DeviceId == gpu.Identity.DeviceId
                             && startup.SubsystemId == gpu.Identity.SubsystemId
                             && startup.BusNumber == gpu.Identity.BusNumber
            ? new CurveOffsets(startup.OffsetsKhz)
            : null;

        var saved = ProfileLibraryStore.For(gpu.Identity);
        Profiles.Clear();
        foreach (var p in saved)
        {
            var isActive = currentOffsets is not null && currentOffsets.Matches(p.OffsetsKhz);
            var isStartup = startupOffsets is not null && startupOffsets.Matches(p.OffsetsKhz);
            Profiles.Add(new SavedProfileCard(
                p,
                p.Name,
                Loc.Format("Results_CapText", Fmt.UvAsMv(p.CapVoltageUv), Fmt.KhzAsMhz(p.CapClockKhz)),
                p.ExpectedPowerW > 0 ? Fmt.Watts(p.ExpectedPowerW) : TileViewModel.Placeholder,
                p.ExpectedRelativePerformance > 0 ? Fmt.Percent(p.ExpectedRelativePerformance) : TileViewModel.Placeholder,
                p.SavedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                isActive,
                isStartup));
        }

        HasProfiles = Profiles.Count > 0;
        SelectedProfile = (keepId is not null ? Profiles.FirstOrDefault(c => c.Profile.Id == keepId) : null)
                          ?? Profiles.FirstOrDefault(c => c.IsActive)
                          ?? Profiles.FirstOrDefault();
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        ApplyCommand.NotifyCanExecuteChanged();
        SetStartupCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        RestoreStockCommand.NotifyCanExecuteChanged();
    }

    private bool CanApply() => SelectedProfile is not null && !session.IsBusy && session.Gpu is { CanWrite: true };

    private bool CanSetStartup() =>
        SelectedProfile is not null && !session.IsBusy && !session.DemoMode && session.Gpu is { CanWrite: true };

    private bool CanDelete() => SelectedProfile is not null && !session.IsBusy;

    private bool CanRestoreStock() =>
        !session.IsBusy && session.Gpu is { CanWrite: true } && session.Stock is not null && !ActiveIsStock;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        var card = SelectedProfile!;
        var gpu = session.Gpu!;
        var stock = session.Stock!;
        if (card.Profile.PointCount != stock.Points.Count)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_ApplyFailedTitle"), Loc.Get("Profiles_PointMismatch"));
            return;
        }

        try
        {
            var offsets = new CurveOffsets(card.Profile.OffsetsKhz);
            await session.RunExclusiveAsync(_ => Task.Run(() =>
            {
                gpu.ApplyOffsets(offsets);
                return true;
            }));
            ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_DoneTitle"),
                Loc.Format("Profiles_AppliedMessage", card.Name));
        }
        catch (GpuControlException ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_ApplyFailedTitle"), ex.Message);
        }

        session.NotifyOffsetsChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSetStartup))]
    private async Task SetStartupAsync()
    {
        var card = SelectedProfile!;
        var gpu = session.Gpu!;
        var stock = session.Stock!;
        if (card.Profile.PointCount != stock.Points.Count)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_StartupFailedTitle"), Loc.Get("Profiles_PointMismatch"));
            return;
        }

        var startupProfile = card.Profile.ToStartupProfile();
        var offsets = new CurveOffsets(card.Profile.OffsetsKhz);
        try
        {
            var applied = await session.RunExclusiveAsync(_ => Task.Run(() =>
            {
                StartupTask.Install();
                StartupProfileStore.Save(startupProfile);
                try
                {
                    gpu.ApplyOffsets(offsets);
                    return (Error: (string?)null, Ok: true);
                }
                catch (GpuControlException ex)
                {
                    return (Error: ex.Message, Ok: false);
                }
            }));

            ProfileLibraryStore.NotifyChanged();
            if (applied.Ok)
            {
                session.NotifyOffsetsChanged();
                ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_StartupSavedTitle"),
                    Loc.Format("Results_StartupSavedMessage", StartupTask.TaskName));
            }
            else
            {
                ShowStatus(InfoBarSeverity.Warning, Loc.Get("Results_StartupSavedTitle"),
                    Loc.Format("Results_StartupSavedApplyFailed", applied.Error));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_StartupFailedTitle"), ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        var card = SelectedProfile!;
        var answer = await Dialogs.ShowAsync(
            Loc.Get("Profiles_DeleteTitle"),
            Loc.Format("Profiles_DeleteMessage", card.Name),
            Loc.Get("Profiles_DeleteConfirm"),
            null,
            Loc.Get("Dialog_Cancel"));
        if (answer != ContentDialogResult.Primary) return;

        try
        {
            ProfileLibraryStore.Delete(card.Profile.Id);
            ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_DoneTitle"),
                Loc.Format("Profiles_DeletedMessage", card.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Profiles_DeleteFailedTitle"), ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRestoreStock))]
    private async Task RestoreStockAsync()
    {
        var gpu = session.Gpu!;
        var stock = session.Stock!;
        try
        {
            var zero = CurveOffsets.Zero(stock.Points.Count);
            await session.RunExclusiveAsync(_ => Task.Run(() =>
            {
                gpu.ApplyOffsets(zero);
                return true;
            }));
            ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_DoneTitle"), Loc.Get("Profiles_StockAppliedMessage"));
        }
        catch (GpuControlException ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_ApplyFailedTitle"), ex.Message);
        }

        session.NotifyOffsetsChanged();
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusSeverity = severity;
        StatusTitle = title;
        StatusMessage = message;
        IsStatusOpen = true;
    }
}
