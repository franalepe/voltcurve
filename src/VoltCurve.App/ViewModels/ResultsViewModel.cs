using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using VoltCurve.Afterburner;
using VoltCurve.App.Controls;
using VoltCurve.App.Services;
using VoltCurve.App.Views;
using VoltCurve.Core;
using VoltCurve.Optimization;

namespace VoltCurve.App.ViewModels;

/// <summary>One row of the anchor table (all values preformatted for the current culture).</summary>
public sealed record AnchorRow(
    string Voltage, string Stock, string MaxStable, string Recommended, string Power, string Performance,
    string PerfPerWatt, string Note);

/// <summary>A selectable card for one proposal, or for several identical proposals merged into one.</summary>
public sealed record ProposalCard(
    ProposalGroup Group, string Title, bool IsRecommended, string CapText, string PowerText, string PowerDeltaText,
    string PerformanceText, string MarginText, bool IsValidated, string ValidationText,
    string TemperatureText, string HistoryText, bool HasHistoryIssues)
{
    /// <summary>The proposal that stands for the card (offsets, cap anchor, kind).</summary>
    public ProfileProposal Proposal => Group.Primary;

    public bool IsPending => !IsValidated;

    /// <summary>Accessible name of the grid item.</summary>
    public override string ToString() => $"{Title}, {CapText}, {PowerText}, {PerformanceText}, {ValidationText}";
}

/// <summary>Results page: anchor table, proposals, chart and the apply / validate / save / export / restore actions.</summary>
public sealed partial class ResultsViewModel : ObservableObject
{
    private readonly GpuSession session;
    private CurveOffsets? currentOffsets;
    private OptimizationResult? result;
    private int loadedIssueCount = -1;
    private int? loadedHighestFlaggedMv;

    public ResultsViewModel(GpuSession session)
    {
        this.session = session;
        SummaryText = string.Empty;
        StatusTitle = string.Empty;
        StatusMessage = string.Empty;
        OperationText = string.Empty;
        ChartXMin = double.NaN;
        ChartXMax = double.NaN;
        StatusSeverity = InfoBarSeverity.Informational;
        session.ResultChanged += Reload;
        session.SessionChanged += () => currentOffsets = null;
        session.BusyChanged += RefreshState;
        session.OffsetsChanged += () => _ = RefreshCurrentAsync();
        Reload();
    }

    public ObservableCollection<AnchorRow> Anchors { get; } = [];

    public ObservableCollection<ProposalCard> Cards { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool HasResult { get; set; }

    public bool IsEmpty => !HasResult;

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    public partial ProposalCard? SelectedCard { get; set; }

    [ObservableProperty]
    public partial bool IsStatusOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity StatusSeverity { get; set; }

    [ObservableProperty]
    public partial string StatusTitle { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    public partial bool IsValidating { get; set; }

    [ObservableProperty]
    public partial string OperationText { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<ChartSeries>? Series { get; set; }

    [ObservableProperty]
    public partial double ChartXMin { get; set; }

    [ObservableProperty]
    public partial double ChartXMax { get; set; }

    [ObservableProperty]
    public partial bool NotElevated { get; set; }

    [ObservableProperty]
    public partial bool HasIssues { get; set; }

    [ObservableProperty]
    public partial string IssueText { get; set; } = string.Empty;

    /// <summary>MHz the selected curve is shifted by in 15 MHz steps: positive raises (up to max stable), negative lowers.</summary>
    [ObservableProperty]
    public partial double ShiftMhz { get; set; }

    /// <summary>Highest allowed shift of the selected proposal: up to the clocks set during the tests.</summary>
    [ObservableProperty]
    public partial double MaxShiftMhz { get; set; }

    /// <summary>"+60 MHz" for the shift slider.</summary>
    [ObservableProperty]
    public partial string ShiftText { get; set; } = string.Empty;

    /// <summary>Top clock of the selected curve: lower cuts the curve off, higher moves the cap to a higher anchor.</summary>
    [ObservableProperty]
    public partial double ClockLimitMhz { get; set; }

    /// <summary>Highest selectable top clock (see <see cref="ProposalBuilder.MaxLimitMhz"/>); the slider's maximum.</summary>
    [ObservableProperty]
    public partial double PeakClockMhz { get; set; }

    /// <summary>Lowest selectable clock limit: the first anchor's recommended clock.</summary>
    [ObservableProperty]
    public partial double MinClockMhz { get; set; }

    [ObservableProperty]
    public partial string ClockLimitText { get; set; } = string.Empty;

    /// <summary>Cap, power and performance of the curve as currently shifted and limited.</summary>
    [ObservableProperty]
    public partial string SelectionText { get; set; } = string.Empty;

    /// <summary>Offsets of Afterburner's startup profile, the user's proven daily curve; limits the untested range below the first anchor.</summary>
    private CurveOffsets? provenBase;

    /// <summary>The selected proposal, shifted and set to <see cref="ClockLimitMhz"/>; what Apply, Save, Export and Validate use.</summary>
    private ProfileProposal? Selected
    {
        get
        {
            if (SelectedCard is not { } card || result is null) return null;
            var limit = (int)Math.Round(Math.Clamp(ClockLimitMhz, MinClockMhz, PeakClockMhz));
            var p = card.Proposal;
            if (p.Kind == ProposalKind.Uniform)
                return ProposalBuilder.Uniform(result.Stock, result.Anchors, StockBoostMhz, ShiftStep, limit);
            if (!IsRaw(p))
                return ProposalBuilder.Limited(result.Stock, result.Anchors, p, ShiftStep, limit, provenBase ?? result.OriginalOffsets);
            var stock = result.Stock.Points;
            return p with
            {
                Offsets = new CurveOffsets([.. p.Offsets.OffsetsKhz.Select((o, j) =>
                    Math.Min(Math.Clamp(o + ShiftStep * 1000, -CurveBuilder.MaxOffsetKhz, CurveBuilder.MaxOffsetKhz), limit * 1000 - stock[j].StockKhz))]),
            };
        }
    }

    /// <summary>Stock boost clock under load from the run's stock reference; the default cap of the uniform offset.</summary>
    private double StockBoostMhz => result?.StockReference?.Averages.AvgClockMhz ?? 0;

    /// <summary><see cref="ShiftMhz"/> in 15 MHz steps within its allowed range.</summary>
    private int ShiftStep => double.IsNaN(ShiftMhz) ? 0 : Math.Clamp((int)(Math.Round(ShiftMhz / 15) * 15), -150, (int)MaxShiftMhz);

    partial void OnShiftMhzChanged(double value)
    {
        UpdateClockRange();
        BuildChart();
    }

    partial void OnClockLimitMhzChanged(double value)
    {
        ClockLimitText = Fmt.Mhz(value);
        BuildChart();
    }

    /// <summary>Sets the clock limit range for the shifted curve and resets the limit to that curve's own top clock.</summary>
    private void UpdateClockRange()
    {
        ShiftText = ShiftStep == 0 ? "0 MHz" : string.Format(System.Globalization.CultureInfo.CurrentCulture, "{0:+0;-0} MHz", ShiftStep);
        if (SelectedCard is not { } card || result is null)
        {
            PeakClockMhz = MinClockMhz = ClockLimitMhz = 0;
            return;
        }

        var p = card.Proposal;
        var below = provenBase ?? result.OriginalOffsets;
        var own = p.Kind == ProposalKind.Uniform
            ? ProposalBuilder.PeakMhz(result.Stock, ProposalBuilder.Uniform(result.Stock, result.Anchors, StockBoostMhz, ShiftStep))
            : IsRaw(p)
            ? Peak(result.Stock, p.Offsets).Khz / 1000 + ShiftStep
            : ProposalBuilder.PeakMhz(result.Stock, ProposalBuilder.Shifted(result.Stock, result.Anchors, p, ShiftStep, below));
        PeakClockMhz = p.Kind == ProposalKind.Uniform
            ? Math.Max(own, ProposalBuilder.UniformMaxCapMhz(result.Stock, result.Anchors, StockBoostMhz, ShiftStep))
            : IsRaw(p) ? own : ProposalBuilder.MaxLimitMhz(result.Stock, result.Anchors, p, ShiftStep, below);
        MinClockMhz = Math.Min(own, result.Anchors.Min(a => a.RecommendedKhz) / 15_000 * 15);
        ClockLimitMhz = own;
        OnClockLimitMhzChanged(own);
    }

    partial void OnSelectedCardChanged(ProposalCard? value)
    {
        MaxShiftMhz = value is null || result is null ? 0
            : IsRaw(value.Proposal) ? CurveBuilder.MaxRaiseMhz(result.Stock, result.Anchors, value.Proposal.Offsets)
            : CurveBuilder.MaxRaiseMhz(result.Anchors, value.Proposal.CapAnchor) + value.Proposal.ExtraMarginMhz;
        ShiftMhz = 0;
        UpdateClockRange();
        BuildAnchorRows();
        BuildChart();
        RefreshState();
    }

    /// <summary>Rebuilds table, cards and chart from the session's last result, keeping the selected proposal kind.</summary>
    private void Reload()
    {
        var keep = SelectedCard?.Proposal.Kind;
        var keepAnchor = SelectedCard?.Proposal.CapAnchor.AnchorIndex;
        result = session.LastResult;
        HasResult = result is { Anchors.Count: > 0 };
        Cards.Clear();
        if (result is null || !HasResult)
        {
            Anchors.Clear();
            SelectedCard = null;
            SummaryText = string.Empty;
            loadedIssueCount = -1;
            loadedHighestFlaggedMv = null;
            UpdateIssues();
            BuildChart();
            RefreshState();
            return;
        }

        provenBase = ReadStartupProfile(result.Stock);
        var stockPowerW = result.StockReference?.Averages.AvgPowerW ?? 0;
        var issues = session.Gpu is { } identity ? IssueStore.For(identity.Identity) : [];
        loadedIssueCount = issues.Count;
        loadedHighestFlaggedMv = issues.Count == 0 ? null : issues.Max(r => r.VoltageMv);

        // One card per distinct curve the silicon actually supports: the named proposals first, then every
        // remaining measured anchor, so the list grows or shrinks with the chip instead of using fixed cards.
        var proposals = result.Proposals.ToList();
        var covered = proposals.Select(p => p.CapAnchor.AnchorIndex).ToHashSet();
        var below = provenBase ?? result.OriginalOffsets;
        foreach (var anchor in result.Anchors.OrderBy(a => a.VoltageUv))
        {
            if (covered.Contains(anchor.AnchorIndex)) continue;
            proposals.Add(ProposalBuilder.Create(result.Stock, result.Anchors, ProposalKind.Anchor, anchor, 0, false, below));
        }

        foreach (var group in ProposalGroup.Merge(proposals)) Cards.Add(MakeCard(result.Stock, group, stockPowerW, issues));
        if (result.StockReference is { } reference)
            Cards.Add(MakeCard(result.Stock, new ProposalGroup([ProposalBuilder.Uniform(result.Stock, result.Anchors,
                reference.Averages.AvgClockMhz)]), stockPowerW, issues));
        SelectedCard = (keep is { } kind
                           ? kind == ProposalKind.Anchor
                               ? Cards.FirstOrDefault(c => c.Proposal.Kind == ProposalKind.Anchor && c.Proposal.CapAnchor.AnchorIndex == keepAnchor)
                               : Cards.FirstOrDefault(c => c.Group.Contains(kind))
                           : null)
                       ?? Cards.FirstOrDefault(c => c.IsRecommended) ?? Cards.FirstOrDefault();
        BuildAnchorRows();
        BuildSummary(result);
        UpdateIssues();
        BuildChart();
        RefreshState();
    }

    /// <summary>Warns when the result includes voltages at or below one where the user saw a problem.</summary>
    private void UpdateIssues()
    {
        HasIssues = false;
        IssueText = string.Empty;
        if (result is null || session.Gpu is not { } gpu) return;
        if (IssueStore.HighestFlaggedMv(gpu.Identity) is not { } flagged) return;
        if (!result.Anchors.Any(a => a.VoltageUv <= flagged * 1000)) return;
        HasIssues = true;
        IssueText = Loc.Format("ResultsIssuesMessage", flagged);
    }

    private CurveOffsets? ReadStartupProfile(StockCurve stock)
    {
        try
        {
            return session.Gpu is { } gpu && session.ProfileStore.FindProfileFile(gpu.Identity) is { } path
                ? session.ProfileStore.Read(path).GetCurve("Startup")?.ToOffsets(stock)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Highest frequency of a curve and the lowest voltage that reaches it.</summary>
    private static (int VoltageUv, int Khz) Peak(StockCurve stock, CurveOffsets offsets)
    {
        var points = stock.Points.Select((p, i) => (p.VoltageUv, Khz: p.StockKhz + offsets.OffsetsKhz[i])).ToList();
        var max = points.Max(p => p.Khz);
        return points.First(p => p.Khz == max);
    }

    private static ProposalCard MakeCard(
        StockCurve stock, ProposalGroup group, double stockPowerW, IReadOnlyList<IssueReport> issues)
    {
        var p = group.Primary;
        var (capUv, capKhz) = Peak(stock, p.Offsets);
        var margin = p.ExtraMarginMhz > 0 ? Loc.Format("Results_MarginText", p.ExtraMarginMhz) : string.Empty;
        var title = string.Join(" · ", group.Members.Select(m => m.Kind == ProposalKind.Anchor
            ? Loc.Format("Proposal_Anchor", Fmt.UvAsMv(m.CapAnchor.VoltageUv))
            : Loc.Get("Proposal_" + m.Kind)));
        var flagged = issues.Where(r => capUv <= r.VoltageMv * 1000).ToList();
        return new ProposalCard(
            group, title, group.IsRecommended,
            Loc.Format("Results_CapText", Fmt.UvAsMv(capUv), Fmt.KhzAsMhz(capKhz)),
            Fmt.WattsOrPlaceholder(p.ExpectedPowerW, TileViewModel.Placeholder),
            stockPowerW > 0 && p.ExpectedPowerW > 0 ? Loc.Format("Results_PowerVsStock", Fmt.SignedWatts(p.ExpectedPowerW - stockPowerW)) : string.Empty,
            Fmt.Percent(p.ExpectedRelativePerformance), margin,
            group.Validated, Loc.Get(group.Validated ? "Results_Validated" : "Results_NotValidated"),
            p.CapAnchor.AvgTemperatureC > 0 ? Fmt.Celsius(p.CapAnchor.AvgTemperatureC) : TileViewModel.Placeholder,
            flagged.Count == 0
                ? Loc.Get("Results_NoIssues")
                : Loc.Format("Results_IssueCount", flagged.Count, flagged.Max(r => r.VoltageMv)),
            flagged.Count > 0);
    }

    private void BuildSummary(OptimizationResult r)
    {
        var text = Loc.Format("Results_Summary", Loc.Get("Status_" + r.Status), Fmt.Duration(r.Elapsed), r.Tests.Count);
        if (r.StockReference is { } s)
            text += " " + Loc.Format("Results_Reference", Fmt.WattsOrPlaceholder(s.Averages.AvgPowerW, TileViewModel.Placeholder), Fmt.Mhz(s.Averages.AvgClockMhz));
        SummaryText = text;
    }

    private void BuildAnchorRows()
    {
        Anchors.Clear();
        if (result is null) return;
        var reference = result.StockReference;
        var stockPerWatt = reference is { Averages.AvgPowerW: > 0 } ? reference.Throughput / reference.Averages.AvgPowerW : 0;
        var cap = SelectedCard?.Proposal.CapAnchor.AnchorIndex;
        foreach (var a in result.Anchors.OrderBy(a => a.VoltageUv))
        {
            var notes = new List<string>();
            if (a.AnchorIndex == cap) notes.Add(Loc.Get("Results_NoteCap"));
            if (a.Limited) notes.Add(Loc.Get("Results_NoteLimited"));
            Anchors.Add(new AnchorRow(
                Fmt.UvAsMv(a.VoltageUv), Fmt.KhzAsMhz(a.StockKhz), Fmt.KhzAsMhz(a.MaxStableKhz), Fmt.KhzAsMhz(a.RecommendedKhz),
                Fmt.WattsOrPlaceholder(a.AvgPowerW, TileViewModel.Placeholder), Fmt.Percent(a.ThroughputRelative),
                stockPerWatt > 0 ? Fmt.Percent(a.PerfPerWatt / stockPerWatt) : TileViewModel.Placeholder,
                string.Join(", ", notes)));
        }
    }

    private void BuildChart()
    {
        if (result is null || SelectedCard is null)
        {
            Series = null;
            SelectionText = string.Empty;
            return;
        }

        var stock = result.Stock;
        (ChartXMin, ChartXMax) = ChartSeries.VoltageRange(stock);
        var p = Selected!;
        var e = ProposalBuilder.Estimate(stock, result.Anchors, p.Offsets);
        var stockPowerW = result.StockReference?.Averages.AvgPowerW ?? 0;
        SelectionText = Loc.Format("Results_Selection", Fmt.UvAsMv(e.CapVoltageUv), Fmt.KhzAsMhz(e.TopKhz),
            Fmt.WattsOrPlaceholder(e.PowerW, TileViewModel.Placeholder),
            stockPowerW > 0 && e.PowerW > 0 ? Loc.Format("Results_PowerVsStock", Fmt.SignedWatts(e.PowerW - stockPowerW)) : TileViewModel.Placeholder,
            Fmt.Percent(e.RelativePerformance));
        List<ChartSeries> series =
        [
            new() { Name = Loc.Get("Chart_Stock"), Color = ChartColor.Stock, Points = ChartSeries.CurvePoints(stock, null) },
        ];
        if (currentOffsets is not null && currentOffsets.OffsetsKhz.Count == stock.Points.Count)
            series.Add(new ChartSeries
            {
                Name = Loc.Get("Chart_Current"), Color = ChartColor.Current, Dashed = true, Thickness = 1.5,
                Points = ChartSeries.CurvePoints(stock, currentOffsets),
            });
        series.Add(new ChartSeries
        {
            Name = SelectedCard.Title, Color = ChartColor.Accent, Thickness = 2.5,
            Points = ChartSeries.CurvePoints(stock, p.Offsets),
        });
        series.Add(new ChartSeries
        {
            Name = Loc.Get("Chart_Measured"), Color = ChartColor.Success, ShowLine = false, MarkerSize = 7,
            Points = [.. result.Anchors.OrderBy(a => a.VoltageUv).Select(a => new ChartPoint(a.VoltageUv / 1000.0, ProposalBuilder.ProvenKhz(a) / 1000.0))],
        });
        series.Add(new ChartSeries
        {
            Name = Loc.Get("Chart_Cap"), Color = ChartColor.Caution, ShowLine = false, MarkerSize = 12,
            Points = [new ChartPoint(Peak(stock, p.Offsets).VoltageUv / 1000.0, Peak(stock, p.Offsets).Khz / 1000.0)],
        });
        Series = series;
    }

    /// <summary>Reads the offsets on the GPU for the chart's "current" line.</summary>
    public async Task RefreshCurrentAsync()
    {
        var gpu = session.Gpu;
        if (gpu is null) return;
        try
        {
            currentOffsets = await Task.Run(gpu.ReadOffsets);
        }
        catch (GpuControlException)
        {
            currentOffsets = null;
        }

        var issues = session.Gpu is { } id ? IssueStore.For(id.Identity) : [];
        var highest = issues.Count == 0 ? (int?)null : issues.Max(r => r.VoltageMv);
        if (result is not null && (issues.Count != loadedIssueCount || highest != loadedHighestFlaggedMv))
            Reload();
        else
        {
            UpdateIssues();
            BuildChart();
        }
    }

    private void RefreshState()
    {
        NotElevated = session.Gpu is { CanWrite: false };
        ApplyCommand.NotifyCanExecuteChanged();
        ValidateCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        SaveToLibraryCommand.NotifyCanExecuteChanged();
        SaveStartupCommand.NotifyCanExecuteChanged();
        ExportJsonCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
    }

    private bool CanWriteGpu() => SelectedCard is not null && !session.IsBusy && session.Gpu is { CanWrite: true };

    private bool CanRestore() => HasResult && !session.IsBusy && session.Gpu is { CanWrite: true };

    private bool CanUseSelection() => SelectedCard is not null && !session.IsBusy;

    private bool CanSaveStartup() => SelectedCard is not null && !session.IsBusy && !session.DemoMode && session.Gpu is { CanWrite: true };

    private bool CanValidate() => CanWriteGpu() && !IsRaw(SelectedCard!.Proposal);

    /// <summary>True for curves not built from a cap anchor (current GPU curve, uniform offset): shifted and cut as they are.</summary>
    private static bool IsRaw(ProfileProposal p) => p.Kind is ProposalKind.Custom or ProposalKind.Uniform;

    private bool CanExport() => SelectedCard is not null;

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusSeverity = severity;
        StatusTitle = title;
        StatusMessage = message;
        IsStatusOpen = true;
    }

    /// <summary>Writes the selected proposal's offsets to the GPU.</summary>
    [RelayCommand(CanExecute = nameof(CanWriteGpu))]
    private async Task ApplyAsync()
    {
        var card = SelectedCard!;
        await WriteOffsetsAsync(Selected!.Offsets, Loc.Format("Results_AppliedMessage", card.Title));
    }

    /// <summary>Writes the offsets that were active before the optimization started.</summary>
    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync() =>
        await WriteOffsetsAsync(result!.OriginalOffsets, Loc.Get("Results_RestoredMessage"));

    private async Task WriteOffsetsAsync(CurveOffsets offsets, string successMessage)
    {
        var gpu = session.Gpu!;
        try
        {
            await session.RunExclusiveAsync(_ => Task.Run(() =>
            {
                gpu.ApplyOffsets(offsets);
                return true;
            }));
            ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_DoneTitle"), successMessage);
        }
        catch (GpuControlException ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_ApplyFailedTitle"), ex.Message);
        }

        session.NotifyOffsetsChanged();
    }

    /// <summary>Validates the selected proposal under variable load; may raise its safety margin.</summary>
    [RelayCommand(CanExecute = nameof(CanValidate))]
    private async Task ValidateAsync()
    {
        var card = SelectedCard!;
        var current = result!;
        IsStatusOpen = false;
        IsValidating = true;
        OperationText = Loc.Get("Phase_Calibrating");
        var progress = new ValidationProgress(this);
        try
        {
            var validated = await session.RunExclusiveAsync(ct => Task.Run(() =>
                // shortcut: validation still runs the stress test in the app process; move it to the worker if it causes UI hangs.
                session.GetOptimizer().ValidateAsync(current, card.Proposal.CapAnchor, card.Proposal.Kind, progress, ct, Selected!.ExtraMarginMhz),
                CancellationToken.None));
            var updatedProposals = card.Proposal.Kind == ProposalKind.Anchor
                ? [
                    .. current.Proposals.Where(p => !(p.Kind == ProposalKind.Anchor && p.CapAnchor.AnchorIndex == card.Proposal.CapAnchor.AnchorIndex)),
                    validated,
                  ]
                : current.Proposals.Select(p => card.Group.Contains(p.Kind) ? validated with { Kind = p.Kind } : p).ToList();
            var updated = current with { Proposals = updatedProposals };
            session.SetResult(updated);
            ShowStatus(
                validated.Validated ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                Loc.Get(validated.Validated ? "Results_ValidationPassedTitle" : "Results_ValidationFailedTitle"),
                Loc.Format(validated.Validated ? "Results_ValidationPassed" : "Results_ValidationFailed", validated.ExtraMarginMhz));
        }
        catch (OperationCanceledException)
        {
            ShowStatus(InfoBarSeverity.Informational, Loc.Get("Results_ValidationCancelledTitle"), Loc.Get("Results_ValidationCancelled"));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_ValidationErrorTitle"), ex.Message);
        }
        finally
        {
            IsValidating = false;
            session.NotifyOffsetsChanged();
        }
    }

    /// <summary>Cancels a running validation; the previous offsets are restored by the optimizer.</summary>
    [RelayCommand]
    private void CancelValidation()
    {
        session.CancelOperation();
        OperationText = Loc.Get("Phase_Cancelling");
    }

    /// <summary>Writes the selected proposal into a profile slot of the Afterburner profile file.</summary>
    [RelayCommand(CanExecute = nameof(CanUseSelection))]
    private async Task SaveAsync()
    {
        var gpu = session.Gpu!;
        var store = session.ProfileStore;
        var proposal = Selected!;
        var stock = result!.Stock;

        var path = await Task.Run(() => store.FindProfileFile(gpu.Identity));
        AfterburnerProfile? profile = null;
        if (path is not null)
        {
            try
            {
                profile = await Task.Run(() => store.Read(path));
            }
            catch (IOException)
            {
            }
        }

        var dialog = new SaveProfileDialog(path, profile);
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary || path is null) return;

        var slot = dialog.SelectedSlot;
        try
        {
            var backup = await Task.Run(() =>
            {
                if (AfterburnerProcess.IsRunning()) throw new InvalidOperationException(Loc.Get("SaveProfile_RunningError"));
                var current = store.Read(path);
                var existing = current.GetCurve("Startup") ?? current.GetCurve(AfterburnerProfile.SlotSection(slot));
                var length = Math.Max(existing?.LengthBytes ?? AfterburnerVfCurve.DefaultLengthBytes, 12 + 12 * stock.Points.Count);
                var curve = AfterburnerVfCurve.Create(stock, proposal.Offsets, length);
                return store.WriteProfile(path, slot, curve, proposal.Offsets.OffsetsKhz[proposal.CapAnchor.PointIndex]);
            });
            ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_SavedTitle"), Loc.Format("Results_SavedMessage", slot, backup));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_SaveFailedTitle"), ex.Message);
        }
    }

    /// <summary>Saves the selected curve into VoltCurve's own profile library so it can be applied in one click from Profiles.</summary>
    [RelayCommand(CanExecute = nameof(CanUseSelection))]
    private async Task SaveToLibraryAsync()
    {
        var card = SelectedCard!;
        var proposal = Selected!;
        var stock = result!.Stock;
        var gpu = session.Gpu!;
        var est = ProposalBuilder.Estimate(stock, result.Anchors, proposal.Offsets);
        var detailTag = est.PowerW > 0 ? Fmt.Watts(est.PowerW) : Fmt.KhzAsMhz(est.TopKhz);
        var suggested = ShiftStep == 0 && Math.Abs(ClockLimitMhz - Peak(stock, card.Proposal.Offsets).Khz / 1000.0) < 1
            ? card.Title
            : $"{card.Title} ({Fmt.UvAsMv(est.CapVoltageUv)}, {detailTag})";
        var summary = est.PowerW > 0
            ? Loc.Format("Profile_DetailFull",
                Fmt.UvAsMv(est.CapVoltageUv), Fmt.KhzAsMhz(est.TopKhz),
                Fmt.Watts(est.PowerW), Fmt.Percent(est.RelativePerformance))
            : Loc.Format("Profile_DetailBasic", Fmt.UvAsMv(est.CapVoltageUv), Fmt.KhzAsMhz(est.TopKhz));

        var dialog = new NameProfileDialog(suggested, summary);
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary) return;

        var saved = new SavedProfile(
            Guid.NewGuid().ToString("N"),
            dialog.ProfileName,
            gpu.Identity.Name, gpu.Identity.DeviceId, gpu.Identity.SubsystemId, gpu.Identity.BusNumber,
            est.CapVoltageUv, est.TopKhz, est.PowerW, est.RelativePerformance,
            proposal.CapAnchor.AvgTemperatureC, proposal.Validated,
            [.. stock.Points.Select(p => p.VoltageUv)],
            [.. stock.Points.Select(p => p.StockKhz)],
            [.. proposal.Offsets.OffsetsKhz],
            DateTimeOffset.Now);

        try
        {
            await Task.Run(() => ProfileLibraryStore.Save(saved));
            ShowStatus(InfoBarSeverity.Success, Loc.Get("SaveLibrary_SavedTitle"),
                Loc.Format("SaveLibrary_SavedMessage", saved.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_SaveFailedTitle"), ex.Message);
        }
    }

    /// <summary>
    /// Saves the selected curve as VoltCurve's own startup profile, installs the elevated logon task and applies
    /// the curve now. Nothing here reads or writes Afterburner files.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSaveStartup))]
    private async Task SaveStartupAsync()
    {
        var card = SelectedCard!;
        var proposal = Selected!;
        var stock = result!.Stock;
        var gpu = session.Gpu!;
        var est = ProposalBuilder.Estimate(stock, result.Anchors, proposal.Offsets);
        var profile = new StartupProfile(
            gpu.Identity.Name, gpu.Identity.DeviceId, gpu.Identity.SubsystemId, gpu.Identity.BusNumber,
            card.Title, est.CapVoltageUv, est.TopKhz, est.PowerW, est.RelativePerformance, proposal.Validated,
            [.. stock.Points.Select(p => p.VoltageUv)],
            [.. stock.Points.Select(p => p.StockKhz)],
            [.. proposal.Offsets.OffsetsKhz],
            DateTimeOffset.Now);

        try
        {
            var applied = await session.RunExclusiveAsync(_ => Task.Run(() =>
            {
                StartupTask.Install();
                StartupProfileStore.Save(profile);
                ProfileLibraryStore.Save(SavedProfile.FromStartupProfile(profile) with
                {
                    ExpectedTemperatureC = proposal.CapAnchor.AvgTemperatureC,
                });
                try
                {
                    gpu.ApplyOffsets(proposal.Offsets);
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

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportJsonAsync() => ExportAsync("json", "JSON");

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportCsvAsync() => ExportAsync("csv", "CSV");

    private async Task ExportAsync(string extension, string description)
    {
        var card = SelectedCard!;
        var stock = result!.Stock;
        var content = extension == "json"
            ? CurveExport.ToJson(stock, Selected!.Offsets)
            : CurveExport.ToCsv(stock, Selected!.Offsets);
        var name = $"rtx-curve-{card.Proposal.Kind.ToString().ToLowerInvariant()}.{extension}";

        string? path;
        try
        {
            path = await FilePickers.PickSaveAsync(name, "." + extension, description);
            if (path is null) return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"File picker unavailable: {ex.Message}");
            path = Path.Combine(FilePickers.FallbackDirectory, name);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(false));
            ShowStatus(InfoBarSeverity.Success, Loc.Get("Results_ExportedTitle"), Loc.Format("Results_ExportedMessage", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.Get("Results_ExportFailedTitle"), ex.Message);
        }
    }

    /// <summary>Progress sink of a validation: shows phase changes and the elapsed test time.</summary>
    private sealed class ValidationProgress(ResultsViewModel vm) : IProgress<OptimizerEvent>
    {
        private readonly Stopwatch throttle = Stopwatch.StartNew();
        private TimeSpan duration = TimeSpan.Zero;

        public void Report(OptimizerEvent value)
        {
            switch (value)
            {
                case PhaseChanged p:
                    vm.session.Dispatcher.TryEnqueue(() => vm.OperationText = Loc.Get("Phase_" + p.Phase));
                    break;
                case TestStarted t:
                    duration = t.Duration;
                    break;
                case StressProgressed s when throttle.ElapsedMilliseconds >= 250 && duration > TimeSpan.Zero:
                    throttle.Restart();
                    var text = Loc.Format("Results_ValidatingProgress", Fmt.Duration(s.Progress.Elapsed), Fmt.Duration(duration));
                    vm.session.Dispatcher.TryEnqueue(() => vm.OperationText = text);
                    break;
            }
        }
    }
}
