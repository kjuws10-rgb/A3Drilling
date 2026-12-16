namespace Drilling.UI.Menu.Menus;

using Drilling.Common.Review;
using Drilling.UI.Views;
using System.Globalization;

public sealed partial class CMenuReview
{
    private readonly SemaphoreSlim _sampleInspectionPreviewPreparationGate = new(1, 1);
    private long _sampleRecipeGeneration;
    private readonly Dictionary<string, CSampleInspectionPreview> _sampleInspectionPreviewCache =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, ST_REVIEW_GLASS_PREVIEW> _sampleReviewViewerGlassCache =
        new(StringComparer.Ordinal);
    private readonly CButtonCommand _sampleReviewViewerShotCommand = new(_ => { });

    public object ReviewViewerCamera => Camera;

    internal void ResetSampleInspectionForRecipeChange()
    {
        ++_sampleRecipeGeneration;
        _sampleInspectionPreviewCache.Clear();
        _sampleReviewViewerGlassCache.Clear();
        SampleReviewResults = null;
        _lastRecipe = null;
        _lastAllPlan = null;
        _lastAllPlanBeamNo = 0;
        _sampleSelectionRecipeId = "";
        _pendingSimpleShot = "";
        _selectedRunShotKey = "";
        _selectedLineShotKeys.Clear();
        _lastCorrectionRulePlan = null;
        _lastCorrectionRuleSource = null;
        _sampleScopeCountPlan = null;
        InvalidateMaterializedRunShotMap();
        InvalidateRunReviewResultLoad(clearLoaded: true);
        InvalidateBeamInspectionResultLoad(clearLoaded: true);
        _beamInspectionSnapshot = null;
    }

    public async Task PrepareSampleInspectionPreviewAsync(CancellationToken cancellationToken = default)
    {
        var generation = _sampleRecipeGeneration;
        var selectedRecipeId = _selectedRecipeIdProvider();
        if (_lastRecipe is not null && _lastAllPlan is not null
            && (string.IsNullOrWhiteSpace(selectedRecipeId)
                || _lastRecipe.Id.Equals(selectedRecipeId, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        await _sampleInspectionPreviewPreparationGate.WaitAsync(cancellationToken);
        try
        {
            if (generation != _sampleRecipeGeneration) return;
            selectedRecipeId = _selectedRecipeIdProvider();
            if (_lastRecipe is not null && _lastAllPlan is not null
                && (string.IsNullOrWhiteSpace(selectedRecipeId)
                    || _lastRecipe.Id.Equals(selectedRecipeId, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var recipe = await LoadSelectedRecipe(cancellationToken) ?? CreateFallbackRecipe();
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _sampleRecipeGeneration) return;
            ApplySplitBeamContext(recipe);
            var beam = _selectedRunBeamNo;
            var allPlan = await Task.Run(() => _reviewManager.CreateAllPlan(recipe, beam), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _sampleRecipeGeneration || beam != _selectedRunBeamNo
                || !string.Equals(selectedRecipeId, _selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
                return;
            _lastRecipe = recipe;
            _lastAllPlan = allPlan;
            _lastAllPlanBeamNo = _selectedRunBeamNo;
        }
        finally
        {
            _sampleInspectionPreviewPreparationGate.Release();
        }
    }

    public CSampleInspectionPreview BuildSampleInspectionPreview(CSampleInspectionPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_lastRecipe is null || _lastAllPlan is null)
        {
            return CSampleInspectionPreview.Empty("INSPECTION 도면을 준비 중입니다.");
        }

        var key = CreateSampleInspectionPreviewCacheKey(request);
        if (_sampleInspectionPreviewCache.TryGetValue(key, out var cached)) return cached;
        var preview = BuildSampleInspectionPreview(request, _lastAllPlan);
        if (_sampleInspectionPreviewCache.Count >= 32) _sampleInspectionPreviewCache.Clear();
        _sampleInspectionPreviewCache[key] = preview;
        return preview;
    }

    private static CSampleInspectionPreview BuildSampleInspectionPreview(
        CSampleInspectionPreviewRequest request, ST_REVIEW_PLAN plan) => request.Mode switch
    {
        "ROUGH" => BuildSampleRoughInspectionPreview(request, plan),
        "FINE" => BuildSampleFineInspectionPreview(request, plan),
        "ALL SHOT" or "SELECT SHOT" or "SELECT LINE" or "RESULT EDIT" => BuildSampleSelectionInspectionPreview(request, plan),
        _ => throw new ArgumentException("지원하지 않는 검사 모드입니다.", nameof(request))
    };

    public CSampleReviewViewerSnapshot BuildSampleReviewViewer(
        CSampleInspectionPreviewRequest request,
        int selectedCellNo)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_lastRecipe is null || _lastAllPlan is null)
            return CSampleReviewViewerSnapshot.Empty("INSPECTION 도면을 준비 중입니다.");

        var motion = request.Mode == "RESULT EDIT" ? SampleResultMotion : null;
        if (motion is not null) request = request with { SelectedShots = motion.Targets };
        var plan = _lastAllPlan;
        var inspectionPreview = BuildSampleInspectionPreview(request);
        var targetKeys = inspectionPreview.Targets
            .Select(target => target.ShotKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetCellNos = inspectionPreview.Targets
            .Select(target => target.CellNo)
            .Where(cellNo => cellNo > 0)
            .ToHashSet();
        var normalizedCellNo = selectedCellNo > 0 && plan.GetCellPoints(selectedCellNo).Count > 0
            ? selectedCellNo
            : inspectionPreview.Targets.FirstOrDefault()?.CellNo
                ?? plan.Points.FirstOrDefault(point => point.CellNo > 0)?.CellNo ?? 0;

        var glassPreview = GetOrBuildSampleReviewViewerGlass(request, inspectionPreview);
        SetCameraPreviewGeometry(glassPreview);
        var labels = glassPreview.CellLabels.Select(label => new CSampleCellPreviewLabel(
            label.CellNo,
            label.CanvasCenterX,
            label.CanvasCenterY,
            label.DesignWidth,
            label.DesignHeight)
        {
            IsSelected = label.CellNo == normalizedCellNo,
            HasSelectedShots = targetCellNos.Contains(label.CellNo)
        }).ToArray();
        var shotRows = BuildSampleReviewViewerShotRows(plan, normalizedCellNo, targetKeys, motion?.ActiveShot);
        var heads = plan.GetCellPoints(normalizedCellNo)
            .Select(point => point.HeadNo)
            .Where(headNo => headNo > 0)
            .Distinct()
            .Order()
            .Select(headNo => $"H{headNo:00}")
            .ToArray();
        var headText = heads.Length == 0 ? "HEAD 미배정" : string.Join(" / ", heads);
        var summary = inspectionPreview.Summary;
        if (motion is not null)
        {
            summary = $"{motion.Operation} · {motion.Step}";
            if (motion.ActiveShot is { } shot && plan.FindPoint(shot.CellNo, shot.ShotNo) is { } point)
                summary += $" · CELL {point.CellNo:00} / {ToMatrixShotName(point)} · BEAM {motion.BeamNo}";
        }
        return new(
            glassPreview.Image,
            glassPreview.InspectionOverlayImage,
            labels,
            summary,
            normalizedCellNo,
            normalizedCellNo > 0 ? $"SHOT VIEW · CELL {normalizedCellNo:00} · {headText}" : "SHOT VIEW",
            shotRows,
            shotRows.Count);
    }

    public void RefreshSampleReviewViewerCamera(double viewportWidth, double viewportHeight) =>
        RefreshCameraFeedback(viewportWidth, viewportHeight);

    // A plan can contain hundreds of thousands of targets. Share immutable labels between
    // the display, target list and head selections without retaining the previous plan.
    private sealed class SampleTargets(IReadOnlyList<ST_REVIEW_PLAN_POINT> points)
    {
        public readonly Lazy<CSampleInspectionTarget[]> Display = new(() => points.Select(ToSampleTarget).ToArray());
        public readonly Lazy<int[]> Ordered = new(() =>
        {
            var result = new List<int>(points.Count);
            bool sorted = true;
            int last = int.MinValue;
            for (int i = 0; i < points.Count; ++i)
            {
                var point = points[i];
                if (!IsSampleReviewTarget(point)) continue;
                if (point.PointNo <= last) sorted = false;
                result.Add(i);
                last = point.PointNo;
            }
            return sorted ? result.ToArray() : result.OrderBy(i => points[i].PointNo)
                .ThenBy(i => points[i].CellNo).ThenBy(i => points[i].ShotNo).ToArray();
        });
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ST_REVIEW_PLAN, SampleTargets> TargetCache = new();

    private static CSampleInspectionPreview BuildSampleSelectionInspectionPreview(
        CSampleInspectionPreviewRequest request, ST_REVIEW_PLAN plan)
    {
        var mode = request.Mode;
        if (mode == "ALL SHOT")
        {
            var all = TargetCache.GetValue(plan, static p => new(p.Points)).Display.Value;
            var active = new List<CSampleInspectionTarget>(all.Length);
            for (int i = 0; i < all.Length; ++i)
                if (IsSampleReviewTarget(plan.Points[i])) active.Add(all[i]);
            return new(null, null, [], $"ALL SHOT · 검사 대상 {active.Count:N0}개")
            {
                Targets = active.AsReadOnly(), DisplayShots = all
            };
        }

        var selectedKeys = request.SelectedShots
            .Where(shot => shot.CellNo > 0 && shot.ShotNo > 0)
            .Select(shot => CReviewManager.ToShotKey(shot.CellNo, shot.ShotNo))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<ST_REVIEW_PLAN_POINT> inspectionPoints = [];
        if (mode is "SELECT SHOT" or "SELECT LINE" or "RESULT EDIT")
        {
            inspectionPoints = selectedKeys
                .Select(key => TryParseShotKey(key, out var cellNo, out var shotNo) ? plan.FindPoint(cellNo, shotNo) : null)
                .OfType<ST_REVIEW_PLAN_POINT>().Where(IsSampleReviewTarget).ToArray();
        }

        var targets = inspectionPoints
            .Select(ToSampleTarget)
            .DistinctBy(target => target.ShotKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var summary = mode switch
        {
            "SELECT SHOT" => $"SELECT SHOT · 검사 대상 {targets.Length:N0}개",
            "SELECT LINE" => $"SELECT LINE · 검사 대상 {targets.Length:N0}개",
            "RESULT EDIT" => $"RESULT EDIT · 대기 · 선택 SHOT {targets.Length:N0}개",
            _ => $"ALL SHOT · 검사 대상 {plan.Points.Count(IsSampleReviewTarget):N0}개"
        };
        return new(null, null, [], summary)
        {
            Targets = targets,
            DisplayShots = targets
        };
    }

    private string CreateSampleInspectionPreviewCacheKey(CSampleInspectionPreviewRequest request) =>
        string.Join("|",
            _lastRecipe?.Id ?? "",
            _lastAllPlan?.CreatedAt.ToString("O", CultureInfo.InvariantCulture) ?? "",
            request.Mode,
            string.Join(",", request.HeadNos.Order()),
            request.UseHeadCellScope,
            request.FineLineCount,
            request.InspectionMethod,
            request.BeamNo,
            string.Join(",", request.RoughRepresentativeShotKeys.Order(StringComparer.OrdinalIgnoreCase)),
            string.Join(",", request.SelectedShots.OrderBy(shot => shot.CellNo).ThenBy(shot => shot.ShotNo)
                .Select(shot => $"{shot.CellNo}:{shot.ShotNo}")));

    private ST_REVIEW_GLASS_PREVIEW GetOrBuildSampleReviewViewerGlass(
        CSampleInspectionPreviewRequest request,
        CSampleInspectionPreview inspectionPreview)
    {
        var key = "REVIEW_VIEWER|" + CreateSampleInspectionPreviewCacheKey(request);
        if (_sampleReviewViewerGlassCache.TryGetValue(key, out var cached)) return cached;

        var plan = _lastAllPlan!;
        var mode = request.Mode.Trim().ToUpperInvariant();
        var displayTargets = inspectionPreview.DisplayShots.Count > 0
            ? inspectionPreview.DisplayShots
            : inspectionPreview.Targets;
        var displayPoints = displayTargets
            .Select(target => FindPointByShotKey(plan, target.ShotKey))
            .OfType<ST_REVIEW_PLAN_POINT>()
            .DistinctBy(point => point.ShotKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targetPoints = inspectionPreview.Targets
            .Select(target => FindPointByShotKey(plan, target.ShotKey))
            .OfType<ST_REVIEW_PLAN_POINT>()
            .DistinctBy(point => point.ShotKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var inspectionPoints = mode switch
        {
            "ALL SHOT" => [],
            "FINE" => displayPoints,
            _ => targetPoints
        };
        var inspectionRule = mode switch
        {
            "ROUGH" => EN_REVIEW_CORRECTION_RULE.Rough,
            "FINE" => EN_REVIEW_CORRECTION_RULE.Fine,
            _ => (EN_REVIEW_CORRECTION_RULE?)null
        };
        IReadOnlyList<ST_REVIEW_SCOPE_TARGET>? scopeTargets = mode == "ROUGH"
            ? targetPoints
                .GroupBy(point => (point.HeadNo, CellNo: request.UseHeadCellScope ? point.CellNo : 0))
                .Select(group => new ST_REVIEW_SCOPE_TARGET(group.Key.HeadNo, group.Key.CellNo))
                .ToArray()
            : null;
        IReadOnlySet<int>? filledCellNos = mode is "ALL SHOT" or "SELECT SHOT" or "SELECT LINE" or "RESULT EDIT"
            ? targetPoints.Select(point => point.CellNo).Where(cellNo => cellNo > 0).ToHashSet()
            : null;
        var glassPreview = CReviewGlassPreviewBuilder.Build(
            _lastRecipe!,
            plan.CellCount,
            showShotPoints: false,
            inspectionPoints: inspectionPoints,
            inspectionRule: inspectionRule,
            scopeTargets: scopeTargets,
            scopePoints: mode == "ROUGH" ? plan.Points : null,
            headScopes: mode == "ROUGH" ? _reviewManager.GetHeadScopes(_lastRecipe!) : null,
            currentHolePoint: mode == "ROUGH" ? targetPoints.FirstOrDefault() : null,
            expandSmallCellBounds: false,
            filledCellNos: filledCellNos,
            settings: LoadCoordinatePreviewSettings());
        if (_sampleReviewViewerGlassCache.Count >= 16) _sampleReviewViewerGlassCache.Clear();
        _sampleReviewViewerGlassCache[key] = glassPreview;
        return glassPreview;
    }

    private IReadOnlyList<ST_REVIEW_RUN_SHOT_MATRIX_ROW> BuildSampleReviewViewerShotRows(
        ST_REVIEW_PLAN plan,
        int cellNo,
        IReadOnlySet<string> targetKeys,
        CSampleInspectionShot? activeShot)
    {
        var points = plan.GetCellPoints(cellNo);
        if (points.Count == 0) return [];
        var columnCount = Math.Max(1, points[0].PixelCountX);
        var rowCount = (points.Count + columnCount - 1) / columnCount;
        return Enumerable.Range(0, rowCount).Select(rowIndex =>
        {
            var start = rowIndex * columnCount;
            var count = Math.Min(columnCount, points.Count - start);
            var shots = points.Skip(start).Take(count).Select(point =>
            {
                var active = activeShot is { } shot && shot.CellNo == point.CellNo && shot.ShotNo == point.ShotNo;
                return new ST_REVIEW_RUN_SHOT_ROW(
                    point.ShotKey,
                    ToMatrixShotName(point),
                    active ? "CURRENT" : ToRunShotDetail(point),
                    active ? ToStateText(EN_REVIEW_POINT_STATE.Current) : ToRunShotState(point),
                    active || point.State == EN_REVIEW_POINT_STATE.Current,
                    targetKeys.Contains(point.ShotKey),
                    false,
                    HasReviewLevelResult(point),
                    GetReviewLevelBrush(point),
                    point.ExclusionReason,
                    _sampleReviewViewerShotCommand);
            }).ToArray();
            return new ST_REVIEW_RUN_SHOT_MATRIX_ROW(rowIndex + 1, shots);
        }).ToArray();
    }

    private static CSampleInspectionPreview BuildSampleRoughInspectionPreview(
        CSampleInspectionPreviewRequest request, ST_REVIEW_PLAN plan)
    {
        var selectedHeads = request.HeadNos.Where(head => head is >= 1 and <= 8).Distinct().Order().ToArray();
        var headSet = selectedHeads.ToHashSet();
        var index = TargetCache.GetValue(plan, static p => new(p.Points));
        var labels = index.Display.Value;
        var candidates = new List<CSampleInspectionTarget>();
        var representatives = new Dictionary<(int HeadNo, int CellNo), CSampleInspectionTarget>();
        var requested = request.RoughRepresentativeShotKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var overrides = new Dictionary<string, CSampleInspectionTarget>(StringComparer.OrdinalIgnoreCase);
        (int, int) Group(CSampleInspectionTarget target) => (target.HeadNo, request.UseHeadCellScope ? target.CellNo : 0);
        foreach (var i in index.Ordered.Value)
        {
            var target = labels[i];
            if (!headSet.Contains(target.HeadNo)) continue;
            candidates.Add(target);
            representatives.TryAdd(Group(target), target);
            if (requested.Contains(target.ShotKey)) overrides.TryAdd(target.ShotKey, target);
        }
        foreach (var key in request.RoughRepresentativeShotKeys)
            if (overrides.TryGetValue(key, out var target)) representatives[Group(target)] = target;
        var targets = representatives.OrderBy(pair => pair.Key.HeadNo).ThenBy(pair => pair.Key.CellNo)
            .Select(pair => pair.Value).ToArray();
        var heads = string.Join(", ", selectedHeads.Select(head => $"H{head:00}"));
        return new(null, null, [],
            $"ROUGH · {(heads.Length == 0 ? "HEAD 선택 없음" : heads)} · {(request.UseHeadCellScope ? "HEAD + CELL" : "HEAD")} · 검사 대상 {targets.Length:N0}개")
        {
            Targets = targets,
            DisplayShots = targets,
            SelectableShots = candidates.ToArray()
        };
    }

    private static CSampleInspectionPreview BuildSampleFineInspectionPreview(
        CSampleInspectionPreviewRequest request, ST_REVIEW_PLAN plan)
    {
        var lineCount = request.FineLineCount is 1 or 3 or 5 or 7 ? request.FineLineCount : 1;
        var selection = CReviewRulePlanBuilder.Build(plan, new(
            EN_REVIEW_CORRECTION_RULE.Fine,
            EN_REVIEW_CORRECTION_SCOPE.HeadCell,
            request.BeamNo,
            "",
            EN_REVIEW_REFERENCE_LINE.First,
            lineCount));
        if (selection.ValidationMessage.Length > 0)
            return CSampleInspectionPreview.Empty(selection.ValidationMessage) with { ValidationMessage = selection.ValidationMessage };
        var selectedKeys = selection.ShotKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var displayPoints = plan.Points.Where(point => selectedKeys.Contains(point.ShotKey)).ToArray();
        var displayShots = displayPoints.Select(ToSampleTarget).ToArray();
        var targets = displayShots.Where((_, i) => IsSampleReviewTarget(displayPoints[i])).ToArray();
        var method = request.InspectionMethod.Equals("FLYING", StringComparison.OrdinalIgnoreCase) ? "FLYING" : "P2P";
        var inspectionLines = displayPoints.Select(point => (point.CellNo, Y: Math.Round(point.DesignY, 6))).Distinct().Count();
        return new(null, null, [],
            $"FINE · {lineCount} LINE · {method} · Beam {request.BeamNo} · 검사 Line {inspectionLines:N0}개")
        {
            Targets = targets,
            DisplayShots = displayShots
        };
    }

    private static bool IsSampleReviewTarget(ST_REVIEW_PLAN_POINT point) =>
        point.Use && point.HeadNo > 0 && !IsReviewPointExcluded(point);

    private static CSampleInspectionTarget ToSampleTarget(ST_REVIEW_PLAN_POINT point) => new(
        point.ShotKey,
        point.HeadNo,
        point.CellNo,
        CReviewShotNameFormatter.ToMatrixName(point.ShotNo, point.PixelCountX));

}
