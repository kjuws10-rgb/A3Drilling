namespace Drilling.UI.Views;

using Drilling.UI.Popup;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

public partial class CManualInspectionSampleView
{
    private CManualInspectionUiPoint? _sampleCopyReference;

    private ContextMenu? BuildSampleResultOperationMenu(IReadOnlyList<string> keys, string? focusKey)
    {
        if (_inspectionMode != ResultEditMode || _sampleResultPending || _offsetCalculation is not null || CurrentSampleOffsetPreview() is not null
            || InspectionPreviewProvider is not { IsSampleReviewActive: false } provider
            || CurrentLoadedSampleResult() is not { } frame) return null;

        var selected = keys.ToHashSet(StringComparer.Ordinal);
        var points = _snapshot.Points.Where(point => selected.Contains(point.Key) && !point.IsMasked
            && frame.Shots.ContainsKey(SamplePointId(point))).ToArray();
        if (points.Length == 0) return null;
        var targets = points.Select(SamplePointId).Distinct().ToArray();
        var focus = points.FirstOrDefault(point => point.Key == focusKey) ?? points[0];
        var referenceKey = _sampleCopyReference?.Key;
        var reference = referenceKey is null ? null
            : _snapshot.Points.FirstOrDefault(point => point.Key == referenceKey && !point.IsMasked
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
        AddJudge("NG");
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
        AddCopy("기준 SHOT X/Y값 복사", ENSampleResultCopyAxes.XY);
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
                if (reference is null || !CRecipeConfirmDialog.ShowConfirmation(title,
                    $"{SampleResultShotLabel(reference)}의 값을 선택 SHOT {copyTargets.Length}개에 복사합니다.\n원본 파일과 대상 판정은 유지합니다.", "복사"))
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
            || _offsetCalculation is not null || CurrentSampleOffsetPreview() is not null
            || !ReferenceEquals(provider, InspectionPreviewProvider) || !ReferenceEquals(frame, CurrentLoadedSampleResult())) return;
        _sampleResultPending = true;
        InspectionModeSelector.IsEnabled = false;
        try
        {
            var revised = await action();
            if (revised is not null && IsLoaded && ReferenceEquals(frame, CurrentLoadedSampleResult()))
            {
                _loadedSampleResult = revised;
                RefreshMaps();
            }
        }
        catch (Exception error)
        {
            CRecipeConfirmDialog.ShowWarning("검사 결과 작업", error.Message);
        }
        finally
        {
            InspectionModeSelector.IsEnabled = true;
            _sampleResultPending = false;
        }
    }
}
