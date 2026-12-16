namespace Drilling.UI.Views;

using Drilling.UI.Popup;
using System.Windows;
using System.Windows.Controls;

public partial class CManualInspectionSampleView
{
    private CancellationTokenSource? _offsetCalculation;
    private (CSampleReviewResultFrame Frame, IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset> Values)? _offsetPreview;
    // Live interpolation is rendered on the result map only, never used to write an OFFSET.
    private (CSampleReviewResultFrame Frame, IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset> Values)? _liveOffsetPreview;
    private CSampleOffsetApplyPreview? _offsetWritePreview;
    private bool _offsetWriteBusy;
    private (CSampleReviewResultFrame Frame, ENSampleOffsetMethod Method)? _offsetCalculationAttempt;
    private CSampleReviewResultFrame? _liveOffsetCalculationAttempt;

    private IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>? SavedSampleOffsetPreview() =>
        _inspectionMode == ResultEditMode && _offsetPreview is { } preview
            && ReferenceEquals(preview.Frame, CurrentLoadedSampleResult())
            ? preview.Values : null;

    private IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>? CurrentSampleOffsetPreview() =>
        _sampleResultPending ? null : SavedSampleOffsetPreview();

    private CSampleOffsetApplyPreview? CurrentSampleOffsetWritePreview() =>
        CurrentSampleOffsetPreview() is not null ? _offsetWritePreview : null;

    private IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>? CurrentLiveSampleOffsetPreview() =>
        _liveOffsetPreview is { } preview && ReferenceEquals(preview.Frame, CurrentLiveSampleResult()) ? preview.Values : null;

    private void UpdateSampleOffsetControls(CSampleReviewResultFrame? frame, bool showingPreview)
    {
        OffsetCalculationMethodText.Text = frame?.OffsetMethodLabel ?? "-";
        var available = frame is not null && !_offsetWriteBusy && !_sampleResultPending;
        var previewMode = CurrentSampleOffsetWritePreview()?.Mode;
        OffsetReplacePreviewButton.IsEnabled = OffsetAccumulatePreviewButton.IsEnabled = available && showingPreview && _offsetCalculation is null;
        OffsetReplacePreviewButton.Tag = previewMode == ENSampleOffsetApplyMode.Replace ? "ActivePreview" : null;
        OffsetAccumulatePreviewButton.Tag = previewMode == ENSampleOffsetApplyMode.Accumulate ? "ActivePreview" : null;
        OffsetApplyButton.IsEnabled = OffsetReplacePreviewButton.IsEnabled && previewMode is not null;
        OffsetRollbackButton.IsEnabled = OffsetInitButton.IsEnabled = !_offsetWriteBusy && !_sampleResultPending;
        InspectionBasisMode.IsEnabled = OnlyNgBasisMode.IsEnabled = ResultLevelBasisMode.IsEnabled = ResultLevelSelector.IsEnabled = true;
    }

    private async Task EnsureSampleOffsetPreviewAsync()
    {
        if (!IsLoaded || _inspectionMode != ResultEditMode || _offsetCalculation is not null
            || _offsetWriteBusy || InspectionPreviewProvider is not { } provider) return;
        var live = CurrentLiveSampleResult();
        if ((live ?? CurrentLoadedSampleResult()) is not { } frame) return;
        if (live is not null)
        {
            if (ReferenceEquals(_liveOffsetCalculationAttempt, live)) return;
            _liveOffsetCalculationAttempt = live;
        }
        else
        {
            if (_sampleResultPending || provider.IsSampleReviewActive
                || _offsetCalculationAttempt is { } attempted && ReferenceEquals(attempted.Frame, frame) && attempted.Method == frame.NativeOffsetMethod) return;
            _offsetCalculationAttempt = (frame, frame.NativeOffsetMethod);
        }
        using var cancellation = new CancellationTokenSource();
        _offsetCalculation = cancellation;
        if (ResultMap.ContextMenu is { IsOpen: true } menu) menu.IsOpen = false;
        UpdateSampleOffsetControls(frame, CurrentSampleOffsetPreview() is not null);
        try
        {
            var values = await provider.CalculateSampleOffsetPreviewAsync(frame, frame.NativeOffsetMethod, cancellation.Token);
            if (cancellation.IsCancellationRequested || !IsLoaded || _inspectionMode != ResultEditMode
                || !ReferenceEquals(provider, InspectionPreviewProvider)) return;
            if (live is not null)
            {
                if (!ReferenceEquals(frame, CurrentLiveSampleResult())) return;
                _liveOffsetPreview = (frame, values);
            }
            else
            {
                if (!ReferenceEquals(frame, CurrentLoadedSampleResult())) return;
                _offsetPreview = (frame, values);
                _offsetWritePreview = null;
            }
            SetResultMode(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (live is null && !cancellation.IsCancellationRequested && IsLoaded && !_sampleResultPending)
            {
                _offsetPreview = null;
                _offsetWritePreview = null;
                CRecipeConfirmDialog.ShowWarning("OFFSET 계산", error.Message, Window.GetWindow(this));
            }
        }
        finally
        {
            if (ReferenceEquals(_offsetCalculation, cancellation))
            {
                _offsetCalculation = null;
                if (IsLoaded) RefreshMaps();
            }
        }
    }

    private void ClearSampleOffsetPreview()
    {
        _offsetCalculation?.Cancel();
        _offsetCalculation = null;
        _offsetPreview = null;
        _offsetWritePreview = null;
        _offsetCalculationAttempt = null;
        _liveOffsetPreview = null;
        _liveOffsetCalculationAttempt = null;
    }

    private void ClearLiveSampleOffsetPreview()
    {
        if (_liveOffsetCalculationAttempt is not null)
        {
            _offsetCalculation?.Cancel();
            _offsetCalculation = null;
        }
        _liveOffsetPreview = null;
        _liveOffsetCalculationAttempt = null;
    }

    private async void OffsetReplacePreview_Click(object sender, RoutedEventArgs e) =>
        await ShowSampleOffsetWritePreview(ENSampleOffsetApplyMode.Replace);

    private async void OffsetAccumulatePreview_Click(object sender, RoutedEventArgs e) =>
        await ShowSampleOffsetWritePreview(ENSampleOffsetApplyMode.Accumulate);

    private async Task ShowSampleOffsetWritePreview(ENSampleOffsetApplyMode mode)
    {
        if (_offsetWriteBusy || _offsetCalculation is not null || _sampleResultPending
            || InspectionPreviewProvider is not { } provider || CurrentLoadedSampleResult() is not { } frame
            || CurrentSampleOffsetPreview() is not { } calculated) return;
        if (_offsetWritePreview?.Mode == mode)
        {
            _offsetWritePreview = null;
            RefreshMaps();
            return;
        }
        _offsetWriteBusy = true;
        UpdateSampleOffsetControls(frame, showingPreview: true);
        try
        {
            var preview = await provider.BuildSampleOffsetApplyPreviewAsync(frame, calculated, mode);
            if (!IsLoaded || !ReferenceEquals(frame, CurrentLoadedSampleResult()) || !ReferenceEquals(calculated, CurrentSampleOffsetPreview())) return;
            _offsetWritePreview = preview;
            SetOffsetCollapsed(false);
            SetOffsetMode(false);
        }
        catch (Exception error)
        {
            if (IsLoaded) CRecipeConfirmDialog.ShowWarning("OFFSET 미리보기", error.Message, Window.GetWindow(this));
        }
        finally
        {
            _offsetWriteBusy = false;
            if (IsLoaded) RefreshMaps();
        }
    }

    private async void OffsetApply_Click(object sender, RoutedEventArgs e)
    {
        if (_offsetWriteBusy || _offsetCalculation is not null || _sampleResultPending
            || InspectionPreviewProvider is not { IsSampleReviewActive: false } provider
            || CurrentLoadedSampleResult() is not { } frame || CurrentSampleOffsetWritePreview() is not { } preview) return;
        var applied = false;
        _offsetWriteBusy = true;
        InspectionModeSelector.IsEnabled = ResultEditFilesPanel.IsEnabled = false;
        UpdateSampleOffsetControls(frame, showingPreview: true);
        try
        {
            if (!await ReadyForInspectionConfirmationAsync() || !ReferenceEquals(provider, InspectionPreviewProvider)
                || !ReferenceEquals(frame, CurrentLoadedSampleResult()) || !ReferenceEquals(preview, CurrentSampleOffsetWritePreview())) return;
            var dialog = CRecipeConfirmDialog.CreateOffsetApplyConfirmation(
                frame.OffsetMethodLabel, preview.Mode == ENSampleOffsetApplyMode.Accumulate);
            dialog.Owner = Window.GetWindow(this);
            if (dialog.ShowDialog() != true || !IsLoaded || !ReferenceEquals(provider, InspectionPreviewProvider)
                || !ReferenceEquals(frame, CurrentLoadedSampleResult()) || !ReferenceEquals(preview, CurrentSampleOffsetWritePreview())) return;

            if (COffsetApplyProgressDialog.Apply(Window.GetWindow(this),
                () => provider.SaveSampleOffsetApplyPreviewAsync(frame, preview)) is not null)
            {
                _offsetWritePreview = null;
                applied = true;
            }
        }
        catch (Exception error)
        {
            _offsetWritePreview = null;
            if (IsLoaded) CRecipeConfirmDialog.ShowWarning("OFFSET 적용", error.Message, Window.GetWindow(this));
        }
        finally
        {
            _offsetWriteBusy = false;
            InspectionModeSelector.IsEnabled = ResultEditFilesPanel.IsEnabled = true;
            if (IsLoaded) Refresh();
        }
        if (applied && IsLoaded)
            CRecipeConfirmDialog.ShowCompletion("OFFSET 적용 완료", "OFFSET 적용이 완료되었습니다.", Window.GetWindow(this));
    }

    private async void OffsetRollback_Click(object sender, RoutedEventArgs e) => await RunSampleOffsetHistoryAction(false);
    private async void OffsetInit_Click(object sender, RoutedEventArgs e) => await RunSampleOffsetHistoryAction(true);

    private async Task RunSampleOffsetHistoryAction(bool initialize)
    {
        if (_offsetWriteBusy || _sampleStartClickInProgress || _sampleResultPending
            || InspectionPreviewProvider is not { IsSampleReviewActive: false } provider) return;
        _offsetWriteBusy = true;
        InspectionModeSelector.IsEnabled = ResultEditFilesPanel.IsEnabled = false;
        UpdateSampleOffsetControls(CurrentLoadedSampleResult(), CurrentSampleOffsetPreview() is not null);
        try
        {
            if (!await ReadyForInspectionConfirmationAsync() || !ReferenceEquals(provider, InspectionPreviewProvider)) return;
            if (await provider.RunSampleOffsetHistoryActionAsync(initialize))
            {
                ClearSampleOffsetPreview();
                SetOffsetCollapsed(false);
                SetOffsetMode(false);
            }
        }
        catch (Exception error)
        {
            if (IsLoaded) CRecipeConfirmDialog.ShowWarning(initialize ? "OFFSET INIT" : "OFFSET 롤백", error.Message, Window.GetWindow(this));
        }
        finally
        {
            _offsetWriteBusy = false;
            InspectionModeSelector.IsEnabled = ResultEditFilesPanel.IsEnabled = true;
            if (IsLoaded) Refresh();
        }
    }

    private static CManualInspectionUiPoint[] OverlaySampleOffsetWritePreview(IEnumerable<CManualInspectionUiPoint> points,
        CSampleOffsetApplyPreview preview) => points.Select(point =>
    {
        var value = preview.Offsets.GetValueOrDefault(SamplePointId(point));
        return point with
        {
            BaseXUm = value?.XUm ?? 0,
            BaseYUm = value?.YUm ?? 0,
            HasAppliedOffset = value is { IsInitialized: false },
            IsMeasurementOffsetInitialized = value?.IsInitialized == true
        };
    }).ToArray();

    private static CManualInspectionUiPoint[] OverlaySampleOffsetPreview(IEnumerable<CManualInspectionUiPoint> points,
        IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset> preview) => points.Select(point =>
    {
        var value = point.IsMasked ? null : preview.GetValueOrDefault(SamplePointId(point));
        if (value is null) return point;
        return point with
        {
            WorkingJudge = value is null ? "UNMEASURED" : "OK",
            WorkingXUm = value?.XUm,
            WorkingYUm = value?.YUm,
            IsMeasurementOffsetInitialized = false,
            IsMeasurementStateCleared = false,
            IsProxy = false
        };
    }).ToArray();
}
