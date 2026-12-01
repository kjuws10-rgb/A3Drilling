namespace Drilling.UI.Views;

using Drilling.UI.Popup;
using System.Windows;
using System.Windows.Controls;

public partial class CManualInspectionSampleView
{
    private sealed record OffsetMethodChoice(ENSampleOffsetMethod Method, string Label)
    {
        public override string ToString() => Label;
    }
    private static readonly OffsetMethodChoice DirectOffsetMethod = new(ENSampleOffsetMethod.Direct, "1:1");
    private ENSampleOffsetMethod? _offsetDropdownMethod;
    private CancellationTokenSource? _offsetCalculation;
    private (CSampleReviewResultFrame Frame, IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset> Values)? _offsetPreview;
    private CSampleOffsetApplyPreview? _offsetWritePreview;
    private bool _offsetWriteBusy;

    private IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>? CurrentSampleOffsetPreview() =>
        _inspectionMode == ResultEditMode && _offsetPreview is { } preview && ReferenceEquals(preview.Frame, CurrentLoadedSampleResult())
            ? preview.Values : null;

    private CSampleOffsetApplyPreview? CurrentSampleOffsetWritePreview() =>
        CurrentSampleOffsetPreview() is not null ? _offsetWritePreview : null;

    private void UpdateSampleOffsetControls(CSampleReviewResultFrame? frame, bool showingPreview)
    {
        var method = frame?.NativeOffsetMethod;
        if (method != _offsetDropdownMethod)
        {
            _offsetDropdownMethod = method;
            OffsetCalculationMethodSelector.ItemsSource = method switch
            {
                ENSampleOffsetMethod.Rough => new[] { new OffsetMethodChoice(method.Value, "ROUGH"), DirectOffsetMethod },
                ENSampleOffsetMethod.Fine => new[] { new OffsetMethodChoice(method.Value, "FINE"), DirectOffsetMethod },
                ENSampleOffsetMethod.Direct => new[] { DirectOffsetMethod },
                _ => null
            };
            OffsetCalculationMethodSelector.SelectedIndex = frame is null ? -1 : 0;
        }
        var available = frame is not null && !_offsetWriteBusy;
        OffsetCalculationMethodSelector.IsEnabled = OffsetCalculateButton.IsEnabled = available && _offsetCalculation is null;
        OffsetCalculateCancelButton.IsEnabled = available;
        OffsetCalculateButton.Tag = showingPreview ? "ActivePreview" : null;
        var previewMode = CurrentSampleOffsetWritePreview()?.Mode;
        OffsetReplacePreviewButton.IsEnabled = OffsetAccumulatePreviewButton.IsEnabled = available && showingPreview && _offsetCalculation is null;
        OffsetReplacePreviewButton.Tag = previewMode == ENSampleOffsetApplyMode.Replace ? "ActivePreview" : null;
        OffsetAccumulatePreviewButton.Tag = previewMode == ENSampleOffsetApplyMode.Accumulate ? "ActivePreview" : null;
        OffsetApplyButton.IsEnabled = OffsetReplacePreviewButton.IsEnabled && previewMode is not null;
        OffsetRollbackButton.IsEnabled = OffsetInitButton.IsEnabled = !_offsetWriteBusy;
        InspectionBasisMode.IsEnabled = OnlyNgBasisMode.IsEnabled = ResultLevelBasisMode.IsEnabled = ResultLevelSelector.IsEnabled = !showingPreview;
    }

    private async void OffsetCalculate_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectionMode != ResultEditMode || _offsetCalculation is not null || _sampleResultPending || _offsetWriteBusy
            || InspectionPreviewProvider is not { IsSampleReviewActive: false } provider
            || CurrentLoadedSampleResult() is not { } frame
            || OffsetCalculationMethodSelector.SelectedItem is not OffsetMethodChoice choice) return;
        using var cancellation = new CancellationTokenSource();
        _offsetCalculation = cancellation;
        if (ResultMap.ContextMenu is { IsOpen: true } menu) menu.IsOpen = false;
        UpdateSampleOffsetControls(frame, CurrentSampleOffsetPreview() is not null);
        try
        {
            var values = await provider.CalculateSampleOffsetPreviewAsync(frame, choice.Method, cancellation.Token);
            if (cancellation.IsCancellationRequested || !IsLoaded || _inspectionMode != ResultEditMode
                || !ReferenceEquals(provider, InspectionPreviewProvider) || !ReferenceEquals(frame, CurrentLoadedSampleResult())) return;
            _offsetPreview = (frame, values);
            _offsetWritePreview = null;
            SetResultMode(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested && IsLoaded)
                CRecipeConfirmDialog.ShowWarning("OFFSET 계산", error.Message, Window.GetWindow(this));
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

    private void OffsetCalculateCancel_Click(object sender, RoutedEventArgs e) => CancelSampleOffsetPreview();
    private void OffsetCalculationMethod_SelectionChanged(object sender, SelectionChangedEventArgs e) => CancelSampleOffsetPreview();

    private void CancelSampleOffsetPreview()
    {
        if (_offsetWriteBusy || (_offsetPreview is null && _offsetCalculation is null)) return;
        ClearSampleOffsetPreview();
        if (IsLoaded) RefreshMaps();
    }

    private void ClearSampleOffsetPreview()
    {
        _offsetCalculation?.Cancel();
        _offsetCalculation = null;
        _offsetPreview = null;
        _offsetWritePreview = null;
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
            || CurrentLoadedSampleResult() is not { } frame || CurrentSampleOffsetWritePreview() is not { } preview
            || OffsetCalculationMethodSelector.SelectedItem is not OffsetMethodChoice choice) return;
        _offsetWriteBusy = true;
        InspectionModeSelector.IsEnabled = ResultEditFilesPanel.IsEnabled = false;
        UpdateSampleOffsetControls(frame, showingPreview: true);
        try
        {
            var mode = preview.Mode == ENSampleOffsetApplyMode.Replace ? "갱신" : "누적";
            var dialog = new CRecipeConfirmDialog("OFFSET 적용",
                $"계산 방식: {choice.Label}\n적용 방식: {mode}\n\n현재 미리보기 값을 새 Review Offset으로 적용하시겠습니까?",
                "적용", useDangerStyle: false) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true || !IsLoaded || !ReferenceEquals(provider, InspectionPreviewProvider)
                || !ReferenceEquals(frame, CurrentLoadedSampleResult()) || !ReferenceEquals(preview, CurrentSampleOffsetWritePreview())) return;

            if (await provider.SaveSampleOffsetApplyPreviewAsync(frame, preview) is not null)
                _offsetWritePreview = null;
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
    }

    private async void OffsetRollback_Click(object sender, RoutedEventArgs e) => await RunSampleOffsetHistoryAction(false);
    private async void OffsetInit_Click(object sender, RoutedEventArgs e) => await RunSampleOffsetHistoryAction(true);

    private async Task RunSampleOffsetHistoryAction(bool initialize)
    {
        if (_offsetWriteBusy || InspectionPreviewProvider is not { } provider) return;
        _offsetWriteBusy = true;
        InspectionModeSelector.IsEnabled = ResultEditFilesPanel.IsEnabled = false;
        UpdateSampleOffsetControls(CurrentLoadedSampleResult(), CurrentSampleOffsetPreview() is not null);
        try
        {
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
