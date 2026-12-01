namespace Drilling.UI.Menu.Menus;

using Drilling.Common.Recipe;
using Drilling.Common.Review;
using Drilling.UI.Views;
using System.IO;

public sealed partial class CMenuReview
{
    internal CReviewOffsetFileBase? SampleOffsetFile { get; set; }
    internal Func<string, IReadOnlyList<ST_REVIEW_OFFSET_ROW>, string, ST_REVIEW_OFFSET_FILE_DATA,
        Task<ST_REVIEW_OFFSET_FILE_DATA?>>? SaveSampleOffsetFromResultAsync { get; set; }
    internal Func<bool, Task<bool>>? ChangeSampleOffsetHistoryAsync { get; set; }

    private sealed record SampleOffsetWritePlan(CSampleReviewResultFrame Frame, ENSampleOffsetApplyMode ApplyMode,
        ST_REVIEW_OFFSET_FILE_DATA Basis, IReadOnlyList<ST_REVIEW_OFFSET_ROW> Rows,
        IReadOnlyDictionary<CSampleReviewPointId, CSampleOffsetDisplayValue> Display, int UpdatedCount)
        : CSampleOffsetApplyPreview(ApplyMode, Basis.FileName, Display, UpdatedCount);

    public Task<CSampleOffsetApplyPreview> BuildSampleOffsetApplyPreviewAsync(CSampleReviewResultFrame frame,
        IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset> calculated, ENSampleOffsetApplyMode mode)
    {
        if (calculated.Count == 0 || !Enum.IsDefined(mode))
            throw new InvalidOperationException("Offset 계산 결과가 없습니다. 다시 계산해 주세요.");
        if (_lastRecipe is not { } recipe || _lastAllPlan is not { } plan
            || !frame.RecipeId.Equals(plan.RecipeId, StringComparison.OrdinalIgnoreCase)
            || !frame.RecipeId.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase)
            || !frame.RecipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 Recipe의 검사 결과를 다시 열어 주세요.");
        var store = SampleOffsetFile ?? throw new InvalidOperationException("Review Offset 저장소가 연결되지 않았습니다.");
        var parameters = SampleResultCoordinateParameters(recipe);
        return Task.Run<CSampleOffsetApplyPreview>(async () =>
        {
            var basis = await store.LoadLatest(frame.RecipeId).ConfigureAwait(false);
            if (!basis.RecipeId.Equals(frame.RecipeId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("현재 Review Offset의 Recipe가 다릅니다.");
            var rows = basis.Rows.ToDictionary(row => (row.CellId, row.ShotId));
            var display = new Dictionary<CSampleReviewPointId, CSampleOffsetDisplayValue>();
            var updated = 0;
            foreach (var point in plan.Points)
            {
                var id = new CSampleReviewPointId(point.CellNo, point.ShotNo, point.HeadNo);
                var rowKey = (point.CellNo, ToMatrixShotName(point));
                var row = rows.GetValueOrDefault(rowKey);
                if (calculated.TryGetValue(id, out var delta) && IsSampleReviewTarget(point))
                {
                    var previous = mode == ENSampleOffsetApplyMode.Accumulate && row is { IsMeasurementOffsetInitialized: false }
                        ? CManualInspectionCoordinateBridge.FromFile(row, parameters, point.HeadNo) : default;
                    var x = (previous.XUm + delta.XUm) / 1000;
                    var y = (previous.YUm + delta.YUm) / 1000;
                    if (!double.IsFinite(x) || !double.IsFinite(y)) throw new InvalidDataException("Offset X/Y 값이 유효하지 않습니다.");
                    // Show the same precision that will be written to the new Review Offset file.
                    row = new(point.CellNo, rowKey.Item2, Math.Round(x, 6), Math.Round(y, 6)) { IsDesignCoordinate = true };
                    rows[rowKey] = row;
                    updated++;
                }
                if (row is not null)
                {
                    if (!row.IsDesignCoordinate && !row.IsMeasurementOffsetInitialized && point.HeadNo is < 1 or > 8) continue;
                    var value = CManualInspectionCoordinateBridge.FromFile(row, parameters, Math.Max(1, point.HeadNo));
                    display[id] = new(value.XUm, value.YUm, row.IsMeasurementOffsetInitialized);
                }
            }
            if (updated != calculated.Count)
                throw new InvalidDataException("계산 대상 SHOT과 현재 Recipe 배치가 일치하지 않습니다. 다시 계산해 주세요.");
            return new SampleOffsetWritePlan(frame, mode, basis, rows.Values.ToArray(), display, updated);
        });
    }

    public async Task<string?> SaveSampleOffsetApplyPreviewAsync(CSampleReviewResultFrame frame, CSampleOffsetApplyPreview preview)
    {
        if (preview is not SampleOffsetWritePlan plan || !ReferenceEquals(frame, plan.Frame)
            || !frame.RecipeId.Equals(_lastRecipe?.Id, StringComparison.OrdinalIgnoreCase)
            || !frame.RecipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 Recipe에서 Offset 미리보기를 다시 열어 주세요.");
        if (IsInspectionNavigationLocked) throw new InvalidOperationException("다른 검사 또는 정지 처리가 진행 중입니다.");
        if (SampleReviewBlockReason() is { } reason) throw new InvalidOperationException(reason);
        if (!frame.ResultStatus.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("완료된 검사 결과만 Review Offset에 적용할 수 있습니다.");
        var save = SaveSampleOffsetFromResultAsync ?? throw new InvalidOperationException("Review Offset 저장 기능이 연결되지 않았습니다.");
        var saved = await save(frame.RecipeId, plan.Rows, frame.FilePath, plan.Basis);
        if (saved is not null) _statusReporter($"SAMPLE Review Offset 저장: {saved.FileName}");
        return saved?.FileName;
    }

    public Task<bool> RunSampleOffsetHistoryActionAsync(bool initialize)
    {
        if (IsInspectionNavigationLocked) throw new InvalidOperationException("다른 검사 또는 정지 처리가 진행 중입니다.");
        if (SampleReviewBlockReason() is { } reason) throw new InvalidOperationException(reason);
        var change = ChangeSampleOffsetHistoryAsync ?? throw new InvalidOperationException("Review Offset 작업이 연결되지 않았습니다.");
        return change(initialize);
    }
}
