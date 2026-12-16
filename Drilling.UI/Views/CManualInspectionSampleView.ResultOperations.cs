namespace Drilling.UI.Views;

using Drilling.UI.Popup;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

public partial class CManualInspectionSampleView
{
    private CManualInspectionUiPoint? _sampleCopyReference;

    private CManualInspectionUiPoint[] GetFindMarkSelection() =>
        _snapshot.Points.Where(point => _selected.Contains(point.Key)).DistinctBy(SamplePointId).Take(2).ToArray();

    private async void FindMarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sampleResultPending || _sampleStartClickInProgress || _offsetWriteBusy
            || InspectionPreviewProvider?.IsSampleReviewActive == true) return;
        var selected = GetFindMarkSelection();
        var owner = Window.GetWindow(this);
        if (selected.Length == 0)
        {
            CRecipeConfirmDialog.ShowWarning("Find Mark", "선택된 SHOT이 없습니다.", owner);
            return;
        }
        if (selected.Length != 1)
        {
            CRecipeConfirmDialog.ShowWarning("Find Mark", "선택된 SHOT이 여러 개입니다. SHOT을 하나만 선택해 주세요.", owner);
            return;
        }
        if (_inspectionMode != ResultEditMode || InspectionPreviewProvider is not { } provider
            || CurrentLoadedSampleResult() is not { } frame)
        {
            CRecipeConfirmDialog.ShowWarning("Find Mark", "결과를 반영할 수 있도록 RESULT EDIT에서 검사 결과 파일을 열어 주세요.", owner);
            return;
        }
        var point = selected[0];
        if (!IsDirectlyInspectedResultShot(point))
        {
            CRecipeConfirmDialog.ShowWarning("Find Mark", "직접 검사한 SHOT만 다시 측정할 수 있습니다.", owner);
            return;
        }
        if (_offsetCalculation is not null)
        {
            CRecipeConfirmDialog.ShowWarning("Find Mark", "OFFSET 계산이 끝난 후 다시 시도해 주세요.", owner);
            return;
        }

        var id = SamplePointId(point);
        await RunSampleResultActionAsync(provider, frame, async () =>
        {
            var message = $"CELL {point.CellNo:00} / H{point.HeadNo:00} / {CManualInspectionMapControl.MatrixShotName(point)} / BEAM {frame.GetShotBeam(id):00}\n\n"
                + "이동 없이 현재 REVIEW 카메라 위치에서 Find Mark Single을 실행합니다.\n"
                + "측정 결과는 선택한 SHOT에 바로 반영되며, 다른 SHOT의 OFFSET 보간값에도 영향을 줄 수 있습니다.\n\n진행하시겠습니까?";
            var dialog = new CRecipeConfirmDialog("Find Mark", message, "확인") { Owner = owner };
            if (dialog.ShowDialog() != true || !ReferenceEquals(frame, CurrentLoadedSampleResult())
                || !ReferenceEquals(provider, InspectionPreviewProvider)
                || GetFindMarkSelection() is not [var confirmed] || SamplePointId(confirmed) != id)
                return null;
            return await provider.FindSampleResultMarkAsync(frame, id);
        });
    }

    private IReadOnlyList<ST_REVIEW_SELECTED_SHOT_ROW> BuildSampleSelectedShotRows() =>
        _snapshot.Points.Where(point => _selected.Contains(point.Key) && IsDirectlyInspectedResultShot(point))
            .DistinctBy(SamplePointId)
            .OrderBy(point => point.CellNo).ThenBy(point => point.HeadNo).ThenBy(point => point.ShotNo)
            .Select(point => new ST_REVIEW_SELECTED_SHOT_ROW(point.HeadNo, point.CellNo, point.ShotNo,
                CManualInspectionMapControl.MatrixShotName(point))).ToArray();

    private void SampleSelectedShotList_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectionMode != ResultEditMode) return;
        var rows = BuildSampleSelectedShotRows();
        if (rows.Count == 0) return;
        new CSelectedReviewShotsDialog(rows, 0, groupByCell: true)
        {
            Owner = Window.GetWindow(this),
            Title = "현재 선택 SHOT 목록"
        }.ShowDialog();
    }

    private ContextMenu? BuildSampleResultOperationMenu(IReadOnlyList<string> keys, string? focusKey)
    {
        if (_inspectionMode != ResultEditMode || _sampleResultPending || _offsetCalculation is not null || _offsetWriteBusy
            || InspectionPreviewProvider is not { IsSampleReviewActive: false } provider
            || CurrentLoadedSampleResult() is not { } frame) return null;

        var selected = keys.ToHashSet(StringComparer.Ordinal);
        if (focusKey is not null && !_snapshot.Points.Any(point => point.Key == focusKey && IsDirectlyInspectedResultShot(point)))
            return null;
        var points = _snapshot.Points.Where(point => selected.Contains(point.Key) && !point.IsMasked
            && IsDirectlyInspectedResultShot(point)).ToArray();
        if (points.Length == 0) return null;
        var targets = points.Select(SamplePointId).Distinct().ToArray();
        var focus = points.FirstOrDefault(point => point.Key == focusKey) ?? points[0];
        var referenceKey = _sampleCopyReference?.Key;
        var reference = referenceKey is null ? null
            : _snapshot.Points.FirstOrDefault(point => point.Key == referenceKey && !point.IsMasked
                && IsDirectlyInspectedResultShot(point)
                && HasSampleCopyValue(frame.Shots.GetValueOrDefault(SamplePointId(point))));
        var copyTargets = points.Where(point => point.Key != reference?.Key).Select(SamplePointId).Distinct().ToArray();
        var menu = CManualInspectionDrawing.CreateContextMenu(ResultMap);
        var heading = $"선택 {points.Length}점 · {SampleResultShotLabel(focus)}";
        if (reference is not null)
            heading += $"\n복사 기준 · {SampleResultShotLabel(reference)}";
        menu.Items.Add(new MenuItem { Header = heading, IsEnabled = false });
        menu.Items.Add(new Separator());
        Add("이동만", points.Length == 1, () => RunSampleResultActionAsync(provider, frame, async () =>
        {
            await provider.MoveSampleResultShotAsync(frame, SamplePointId(focus));
            return null;
        }));
        Add("이동 후 검사", true, () => RunSampleResultActionAsync(provider, frame,
            () => provider.ReinspectSampleResultAsync(frame, targets)));
        Add("결과값 수기 입력", true, () => RunSampleResultActionAsync(provider, frame,
            () => EnterSampleResultAsync(provider, frame, targets, focus)));
        AddJudge("OK");
        menu.Items.Add(new Separator());
        Add("복사 기준 SHOT 지정", HasSampleCopyValue(frame.Shots.GetValueOrDefault(SamplePointId(focus))), () =>
        {
            if (ReferenceEquals(frame, CurrentLoadedSampleResult()) && !_sampleResultPending)
            {
                _sampleCopyReference = focus;
                RefreshMaps();
            }
            return Task.CompletedTask;
        });
        AddCopy("기준 SHOT X값 복사", ENSampleResultCopyAxes.X);
        AddCopy("기준 SHOT Y값 복사", ENSampleResultCopyAxes.Y);
        AddCopy("기준 SHOT X/Y/결과값 복사", ENSampleResultCopyAxes.XY);
        return menu;

        void Add(string title, bool enabled, Func<Task> command)
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled };
            item.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            item.Click += async (_, _) =>
            {
                if (item.IsEnabled) await command();
            };
            menu.Items.Add(item);
        }

        void AddCopy(string title, ENSampleResultCopyAxes axes)
        {
            var enabled = reference is not null && copyTargets.Length > 0 && copyTargets.All(target =>
                axes == ENSampleResultCopyAxes.XY || CManualInspectionUiPoint.Finite(axes == ENSampleResultCopyAxes.X
                    ? frame.Shots[target]?.YUm : frame.Shots[target]?.XUm));
            Add(title, enabled, () => RunSampleResultActionAsync(provider, frame, async () =>
            {
                var copyDescription = axes == ENSampleResultCopyAxes.XY
                    ? "X/Y 값과 판정(OK/NG)을 함께 복사합니다.\n원본 파일은 유지합니다."
                    : "선택한 축의 값을 복사합니다.\n원본 파일과 대상 판정은 유지합니다.";
                if (reference is null || !CRecipeConfirmDialog.ShowConfirmation(title,
                    $"{SampleResultShotLabel(reference)} → 선택 SHOT {copyTargets.Length}개\n{copyDescription}", "복사"))
                    return null;
                return await provider.CopySampleResultAsync(frame, SamplePointId(reference), copyTargets, axes);
            }));
        }

        void AddJudge(string judge)
        {
            var judgeTargets = targets.Where(id => frame.Shots[id]?.Judge != judge).ToArray();
            var enabled = judgeTargets.Length > 0 && (judge == "NG" || judgeTargets.All(id => HasSampleCopyValue(frame.Shots[id])));
            var title = $"결과 상태 {judge}로 변경";
            Add(title, enabled, () => RunSampleResultActionAsync(provider, frame, async () =>
            {
                if (!CRecipeConfirmDialog.ShowConfirmation(title,
                    $"선택 SHOT {judgeTargets.Length}개의 판정을 {judge}로 변경합니다. X/Y 값은 유지합니다.", "변경"))
                    return null;
                return await provider.SetSampleResultJudgeAsync(frame, judgeTargets, judge);
            }));
        }
    }

    private static string SampleResultShotLabel(CManualInspectionUiPoint point) =>
        $"CELL {point.CellNo:00} / {CManualInspectionMapControl.MatrixShotName(point)}";

    private static bool HasSampleCopyValue(CSampleReviewMeasurement? measurement) =>
        CManualInspectionUiPoint.Finite(measurement?.XUm) && CManualInspectionUiPoint.Finite(measurement?.YUm);

    private async Task<CSampleReviewResultFrame?> EnterSampleResultAsync(
        ISampleInspectionPreviewProvider provider, CSampleReviewResultFrame frame,
        IReadOnlyCollection<CSampleReviewPointId> targets, CManualInspectionUiPoint focus)
    {
        var previous = targets.Count == 1 ? frame.Shots.GetValueOrDefault(SamplePointId(focus)) : null;
        var prompt = targets.Count == 1 ? SampleResultShotLabel(focus) : $"선택 SHOT {targets.Count:N0}개";
        var dialog = new CValueInputDialog(prompt, FormatValue(previous?.XUm), FormatValue(previous?.YUm))
        {
            Owner = Window.GetWindow(this)
        };
        return dialog.ShowDialog() == true && ReferenceEquals(frame, CurrentLoadedSampleResult())
            ? await provider.EditSampleResultAsync(frame, targets, dialog.XResultMm, dialog.YResultMm)
            : null;

        static string FormatValue(double? valueUm) =>
            (valueUm / 1000.0)?.ToString("0.######", CultureInfo.InvariantCulture) ?? "";
    }

    private async Task RunSampleResultActionAsync(ISampleInspectionPreviewProvider provider, CSampleReviewResultFrame frame,
        Func<Task<CSampleReviewResultFrame?>> action)
    {
        if (_sampleResultPending || _inspectionMode != ResultEditMode || provider.IsSampleReviewActive
            || _offsetCalculation is not null || _offsetWriteBusy
            || !ReferenceEquals(provider, InspectionPreviewProvider) || !ReferenceEquals(frame, CurrentLoadedSampleResult())) return;
        _sampleResultPending = true;
        _offsetWritePreview = null;
        InspectionModeSelector.IsEnabled = false;
        try
        {
            if (!await ReadyForInspectionConfirmationAsync() || !ReferenceEquals(provider, InspectionPreviewProvider)
                || !ReferenceEquals(frame, CurrentLoadedSampleResult())) return;
            RefreshMapsCore(resultOnly: true);
            var revised = await action();
            if (revised is not null && IsLoaded && ReferenceEquals(provider, InspectionPreviewProvider)
                && ReferenceEquals(frame, CurrentLoadedSampleResult()))
            {
                ClearSampleOffsetPreview();
                _loadedSampleResult = revised;
            }
        }
        catch (CSampleReinspectionReloadException error)
        {
            if (ReferenceEquals(provider, InspectionPreviewProvider) && ReferenceEquals(frame, CurrentLoadedSampleResult()))
            {
                ClearSampleOffsetPreview();
                _loadedSampleResult = null;
                _sampleCopyReference = null;
                if (IsLoaded) RefreshMapsCore(resultOnly: true);
            }
            if (IsLoaded) CRecipeConfirmDialog.ShowWarning("재검사 결과 다시 열기 실패", error.Message);
        }
        catch (Exception error)
        {
            CRecipeConfirmDialog.ShowWarning("검사 결과 작업", error.Message);
        }
        finally
        {
            ClearLiveSampleOffsetPreview();
            InspectionModeSelector.IsEnabled = true;
            _sampleResultPending = false;
            if (IsLoaded) RefreshMaps();
        }
    }
}
