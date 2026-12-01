namespace Drilling.UI.Menu.Menus;

using Drilling.Common.Review;
using Drilling.UI.Popup;

public sealed partial class CMenuCorrection
{
    private async Task<bool> ExecuteSampleOffsetInit(Func<string, string, bool>? confirm = null)
    {
        if (_isReviewOperationRunning) return false;
        SetReviewOperationRunning(true);
        ExecuteCommand.NotifyCanExecuteChanged();
        try
        {
            var recipe = await LoadSelectedOutputViewerRecipe(CancellationToken.None, fallbackToFirst: false)
                ?? throw new InvalidOperationException("현재 선택된 레시피가 없습니다.");
            var basis = await _reviewOffsetFile.LoadLatest(recipe.Id);
            var rows = await Task.Run(() =>
            {
                var plan = _reviewManager.CreateAllPlan(recipe, 1);
                if (plan.Points.Count == 0) throw new InvalidOperationException("초기화할 SHOT이 없습니다.");
                return basis.Rows.Select(row => (Cell: row.CellId, Shot: NormalizeReviewOffsetShotId(row.ShotId)))
                    .Concat(plan.Points.Select(point => (Cell: point.CellNo, Shot: FormatReviewShotName(point))))
                    .Distinct().OrderBy(key => key.Cell).ThenBy(key => key.Shot, StringComparer.Ordinal)
                    .Select(key => new ST_REVIEW_OFFSET_ROW(key.Cell, key.Shot, 0, 0)
                    {
                        IsDesignCoordinate = true,
                        IsMeasurementOffsetInitialized = true
                    }).ToArray();
            });

            confirm ??= (title, message) => CRecipeConfirmDialog.ShowConfirmation(title, message, "초기화", useDangerStyle: true);
            if (!confirm("OFFSET INIT", $"{recipe.Name}의 Review Offset 전체를 X/Y 0으로 초기화하시겠습니까?\n이전 파일은 유지하고 새 파일을 적용합니다."))
                return false;

            var currentRecipe = await LoadSelectedOutputViewerRecipe(CancellationToken.None, fallbackToFirst: false);
            if (!recipe.Id.Equals(currentRecipe?.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("확인 중 선택 레시피가 변경되었습니다. 현재 값을 다시 확인해 주세요.");

            var saved = await _reviewOffsetFile.SaveNewIfLatestUnchanged(recipe.Id, basis, rows);
            _defaultManager?.Station().InvalidatePreparedReviewOffset();
            ObserveSharedReviewInitialization(saved);
            _statusReporter($"OFFSET INIT 완료: {saved.FileName}");
            return true;
        }
        finally
        {
            SetReviewOperationRunning(false);
            ExecuteCommand.NotifyCanExecuteChanged();
        }
    }
}
