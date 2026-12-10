namespace Drilling.UI.Menu.Menus;

using Drilling.Common.Managers;
using Drilling.Common.Recipe;
using Drilling.Common.Review;
using Drilling.UI.Popup;
using Drilling.UI.Views;
using System.IO;
using System.Windows.Threading;

public sealed partial class CMenuReview
{
    internal CReviewResultFileBase? SampleResultFile { get; set; }
    public string SampleResultDirectory => SampleResultFile?.RootPath ?? "";
    private CSampleResultMotionProgress? _sampleResultMotion;
    public CSampleResultMotionProgress? SampleResultMotion => Volatile.Read(ref _sampleResultMotion);

    public async Task<CSampleReviewResultFrame> OpenSampleResultAsync(string? path, string recipeId, string runId)
    {
        var store = SampleResultFile ?? throw new InvalidOperationException("검사 결과 저장소가 연결되지 않았습니다.");
        if (string.IsNullOrWhiteSpace(path))
        {
            var catalog = await store.ListCorrectionResults();
            path = catalog.FirstOrDefault(item =>
                item.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)
                && item.ResultStatus == "COMPLETED"
                && item.ResultType != "BEAM_INSPECTION")?.FilePath
                ?? throw new InvalidOperationException("현재 Recipe의 완료된 검사 결과가 없습니다.");
        }
        var (_, _, frame) = await ReadSampleResult(path, recipeId, runId);
        return frame;
    }

    public Task<IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>> CalculateSampleOffsetPreviewAsync(
        CSampleReviewResultFrame frame, ENSampleOffsetMethod method, CancellationToken token)
    {
        if (method != frame.NativeOffsetMethod)
            throw new InvalidOperationException("이 검사 결과에서 사용할 수 없는 계산 방식입니다.");
        if (_lastAllPlan is not { } plan || !frame.RecipeId.Equals(plan.RecipeId, StringComparison.OrdinalIgnoreCase)
            || !frame.RecipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 Recipe의 검사 결과를 다시 열어 주세요.");

        return Task.Run<IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>>(() =>
        {
            var targets = plan.Points.Where(IsSampleReviewTarget).ToArray();
            var measured = new List<ST_REVIEW_PLAN_POINT>();
            foreach (var point in targets)
            {
                token.ThrowIfCancellationRequested();
                if (frame.Shots.GetValueOrDefault(new(point.CellNo, point.ShotNo, point.HeadNo)) is not
                    { Judge: "OK", XUm: double x, YUm: double y } || !double.IsFinite(x) || !double.IsFinite(y)) continue;
                // The displayed result is already in DESIGN coordinates. Interpolate in mm without flipping it again.
                measured.Add(point with { Judge = "OK", State = EN_REVIEW_POINT_STATE.Ok, ErrorX = x / 1000, ErrorY = y / 1000 });
            }

            if (method == ENSampleOffsetMethod.Fine && measured.Count != frame.Shots.Count)
                throw new InvalidOperationException("FINE 보간은 유효한 OK 결과만 있을 때 가능합니다. 검사 결과를 확인하고 수정하거나 재검사해 주세요.");
            if (measured.Count == 0) throw new InvalidOperationException("Offset을 계산할 OK SHOT이 없습니다.");

            IEnumerable<ST_FINE_OFFSET_DELTA> deltas;
            if (method == ENSampleOffsetMethod.Fine)
                deltas = CReviewManager.CalculateFineOffsets(targets, measured, EN_VISION_FLIP_TYPE.Normal);
            else if (method == ENSampleOffsetMethod.Rough)
            {
                var scope = frame.RoughScope switch
                {
                    "HEAD" => EN_REVIEW_CORRECTION_SCOPE.Head,
                    "HEAD_CELL" => EN_REVIEW_CORRECTION_SCOPE.HeadCell,
                    _ => throw new InvalidDataException("ROUGH 결과에 HEAD 또는 HEAD + CELL 기준이 없습니다.")
                };
                if (measured.GroupBy(point => (point.HeadNo, scope == EN_REVIEW_CORRECTION_SCOPE.HeadCell ? point.CellNo : 0))
                    .Any(group => group.Count() > 1))
                    throw new InvalidDataException("ROUGH 적용 범위에 기준 SHOT이 여러 개 있습니다. 검사 결과와 HEAD/CELL 기준을 확인해 주세요.");
                var rough = plan with { CorrectionPlan = new(EN_REVIEW_CORRECTION_RULE.Rough, scope, targets) };
                deltas = CReviewManager.ProjectCorrectionRows(rough, measured)
                    .Select(point => new ST_FINE_OFFSET_DELTA(point, point.ErrorX, point.ErrorY));
            }
            else deltas = measured.Select(point => new ST_FINE_OFFSET_DELTA(point, point.ErrorX, point.ErrorY));

            token.ThrowIfCancellationRequested();
            return deltas.ToDictionary(delta => new CSampleReviewPointId(delta.Shot.CellNo, delta.Shot.ShotNo, delta.Shot.HeadNo),
                delta => new CManualInspectionUiOffset(delta.X * 1000, delta.Y * 1000));
        }, token);
    }

    public async Task<CSampleReviewResultFrame> EditSampleResultAsync(
        CSampleReviewResultFrame frame, IReadOnlyCollection<CSampleReviewPointId> points, double xMm, double yMm)
    {
        if (!double.IsFinite(xMm) || !double.IsFinite(yMm))
            throw new ArgumentException("결과값을 유효한 숫자로 입력해 주세요.");
        if (points.Count == 0)
            throw new ArgumentException("결과값을 수정할 SHOT을 선택해 주세요.", nameof(points));
        var (source, rows, loaded) = await ReadSampleResult(frame.FilePath, frame.RecipeId, frame.RunId);
        RequireDirectlyInspectedShots(loaded, points);
        var parameters = SampleResultCoordinateParameters(_lastRecipe!);
        var stageY = yMm * CScannerAxisTransform.ReadStageDirection(parameters);
        var updates = points.Distinct().Select(point =>
        {
            if (!rows.TryGetValue(point, out var row))
                throw new InvalidOperationException("결과 파일에서 선택한 SHOT을 찾을 수 없습니다.");
            return new ST_REVIEW_RESULT_EDIT_UPDATE(row.CellNo, row.ShotKey, row.ShotName,
                loaded.GetShotBeam(point), xMm, stageY, row.Judge);
        }).ToArray();
        var store = SampleResultFile!;
        var path = await Task.Run(() => store.SaveEditedRevision(source, updates, DateTimeOffset.Now));
        return await OpenSampleResultAsync(path, frame.RecipeId, frame.RunId);
    }

    public async Task<CSampleReviewResultFrame> SetSampleResultJudgeAsync(CSampleReviewResultFrame frame,
        IReadOnlyCollection<CSampleReviewPointId> points, string judge)
    {
        if (judge is not ("OK" or "NG"))
            throw new ArgumentException("OK 또는 NG를 선택해 주세요.", nameof(judge));
        var (source, rows, loaded) = await ReadSampleResult(frame.FilePath, frame.RecipeId, frame.RunId);
        var updates = new List<ST_REVIEW_RESULT_JUDGE_UPDATE>();
        RequireDirectlyInspectedShots(loaded, points);
        foreach (var point in points.Distinct())
        {
            if (!rows.TryGetValue(point, out var row))
                throw new InvalidOperationException("판정을 변경할 SHOT을 결과 파일에서 찾을 수 없습니다.");
            if (row.Judge == judge) continue;
            var measurement = loaded.Shots.GetValueOrDefault(point);
            if (judge == "OK" && (!CManualInspectionUiPoint.Finite(measurement?.XUm) || !CManualInspectionUiPoint.Finite(measurement?.YUm)))
                throw new InvalidOperationException("X/Y 값이 없는 SHOT은 결과값을 먼저 입력해 주세요.");
            updates.Add(new(row.CellNo, row.ShotKey, row.ShotName, loaded.GetShotBeam(point), judge));
        }
        if (updates.Count == 0) return loaded;
        var store = SampleResultFile!;
        var path = await Task.Run(() => store.SaveJudgeRevision(source, updates, DateTimeOffset.Now));
        return await OpenSampleResultAsync(path, frame.RecipeId, frame.RunId);
    }

    public async Task<CSampleReviewResultFrame> CopySampleResultAsync(CSampleReviewResultFrame frame,
        CSampleReviewPointId reference, IReadOnlyCollection<CSampleReviewPointId> targets, ENSampleResultCopyAxes axes)
    {
        if (!Enum.IsDefined(axes))
            throw new ArgumentOutOfRangeException(nameof(axes));
        var (source, rows, loaded) = await ReadSampleResult(frame.FilePath, frame.RecipeId, frame.RunId);
        RequireDirectlyInspectedShots(loaded, targets.Append(reference));
        if (!rows.TryGetValue(reference, out var referenceRow)
            || loaded.Shots.GetValueOrDefault(reference) is not { XUm: double x, YUm: double y }
            || !double.IsFinite(x) || !double.IsFinite(y))
            throw new InvalidOperationException("복사 기준 SHOT에 유효한 X/Y 값이 없습니다.");
        var updates = targets.Where(target => target != reference).Distinct().Select(target =>
        {
            if (!rows.TryGetValue(target, out var row))
                throw new InvalidOperationException("복사할 SHOT을 결과 파일에서 찾을 수 없습니다.");
            var measurement = loaded.Shots.GetValueOrDefault(target);
            if (axes == ENSampleResultCopyAxes.X && !CManualInspectionUiPoint.Finite(measurement?.YUm)
                || axes == ENSampleResultCopyAxes.Y && !CManualInspectionUiPoint.Finite(measurement?.XUm))
                throw new InvalidOperationException("유지할 축의 값이 없는 SHOT에는 X/Y/결과값 복사를 사용해 주세요.");
            return new ST_REVIEW_RESULT_EDIT_UPDATE(row.CellNo, row.ShotKey, row.ShotName, loaded.GetShotBeam(target),
                axes == ENSampleResultCopyAxes.Y ? row.ErrorX : referenceRow.ErrorX,
                axes == ENSampleResultCopyAxes.X ? row.ErrorY : referenceRow.ErrorY,
                axes == ENSampleResultCopyAxes.XY ? referenceRow.Judge : row.Judge);
        }).ToArray();
        if (updates.Length == 0)
            throw new InvalidOperationException("기준 SHOT 외에 복사할 SHOT을 선택해 주세요.");
        var store = SampleResultFile!;
        var path = await Task.Run(() => store.SaveEditedRevision(source, updates, DateTimeOffset.Now));
        return await OpenSampleResultAsync(path, frame.RecipeId, frame.RunId);
    }

    public async Task MoveSampleResultShotAsync(CSampleReviewResultFrame frame, CSampleReviewPointId point)
        => await RunSampleResultMotionAsync(frame, [point], moveOnly: true);

    public Task<CSampleReviewResultFrame?> ReinspectSampleResultAsync(
        CSampleReviewResultFrame frame, IReadOnlyCollection<CSampleReviewPointId> points)
        => RunSampleResultMotionAsync(frame, points, moveOnly: false);

    public Task<CSampleReviewResultFrame?> FindSampleResultMarkAsync(CSampleReviewResultFrame frame, CSampleReviewPointId point)
        => RunSampleResultInspectionAsync(frame, [point], EN_ONE_SHOT_ACTION.Inspection);

    private Task<CSampleReviewResultFrame?> RunSampleResultMotionAsync(
        CSampleReviewResultFrame frame, IReadOnlyCollection<CSampleReviewPointId> points, bool moveOnly,
        Func<bool, string, int, int?>? showBeamChoice = null)
        => RunSampleResultInspectionAsync(frame, points,
            moveOnly ? EN_ONE_SHOT_ACTION.Move : EN_ONE_SHOT_ACTION.MoveAndInspection, showBeamChoice);

    private async Task<CSampleReviewResultFrame?> RunSampleResultInspectionAsync(
        CSampleReviewResultFrame frame, IReadOnlyCollection<CSampleReviewPointId> points, EN_ONE_SHOT_ACTION action,
        Func<bool, string, int, int?>? showBeamChoice = null)
    {
        if (points.Count == 0) return null;
        RequireDirectlyInspectedShots(frame, points);
        var moveOnly = action == EN_ONE_SHOT_ACTION.Move;
        var findMark = action == EN_ONE_SHOT_ACTION.Inspection;
        if (moveOnly && points.Count != 1)
            throw new InvalidOperationException("이동만 하려면 SHOT 하나를 선택해 주세요.");
        if (!CanStartSampleReview()) return null;
        var currentRecipe = _lastRecipe;
        if (currentRecipe is null || !frame.RecipeId.Equals(currentRecipe.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 Recipe를 먼저 불러와 주세요.");
        var maxBeamNo = GetSampleResultMaxBeam(currentRecipe);
        var selectedBeam = 0;
        if (!findMark)
        {
            var originalBeams = string.Join(", ", points.Select(frame.GetShotBeam).Distinct().Order());
            var message = moveOnly
                ? $"선택한 SHOT으로 이동합니다. Beam {originalBeams} 기준이며 검사 결과는 바뀌지 않습니다."
                : $"선택한 {points.Count:N0}개 SHOT을 PtoP로 재검사합니다. 기존 Beam: {originalBeams}\n원본은 보존하고 재검사한 SHOT만 새 결과에 반영합니다.";
            showBeamChoice ??= (move, text, maximum) => move
                ? CRecipeConfirmDialog.ShowConfirmation("이동만", text, "이동") ? 0 : null
                : CRecipeConfirmDialog.ShowReinspectionBeamChoice(text, maximum);
            if (showBeamChoice(moveOnly, message, maxBeamNo) is not int beam || !CanStartSampleReview()) return null;
            selectedBeam = beam;
        }
        var operation = findMark ? "Find Mark" : moveOnly ? "이동만" : "이동 후 검사";

        using var cancellation = new CancellationTokenSource();
        _sampleReviewCancellation = cancellation;
        var token = cancellation.Token;
        var progress = new CSampleResultMotionProgress(operation, "준비 중",
            points.Select(point => new CSampleInspectionShot(point.CellNo, point.ShotNo)).Distinct().ToArray());
        Volatile.Write(ref _sampleResultMotion, progress);
        try
        {
            NotifySampleReviewStateChanged();
            await Dispatcher.Yield(DispatcherPriority.Background);
            var (source, rows, loaded) = await ReadSampleResult(frame.FilePath, frame.RecipeId, frame.RunId, token);
            RequireDirectlyInspectedShots(loaded, points);
            var store = SampleResultFile!;
            var modes = _reviewManager.ReadReviewSimulationModes();

            var recipe = (await _recipeManager.LoadRecipes(token)).FirstOrDefault(item =>
                item.Id.Equals(frame.RecipeId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("현재 Recipe를 찾을 수 없습니다.");
            var maxCurrentBeam = GetSampleResultMaxBeam(recipe);
            if (selectedBeam < 0 || selectedBeam > maxCurrentBeam || (moveOnly && selectedBeam != 0))
                throw new InvalidOperationException("현재 Recipe에서 사용할 수 있는 Beam을 선택해 주세요.");
            var targets = await Task.Run(() =>
            {
                var plans = new Dictionary<int, ST_REVIEW_PLAN>();
                return points.Distinct().Select(id =>
                {
                    token.ThrowIfCancellationRequested();
                    var sourceBeam = loaded.GetShotBeam(id);
                    var beam = selectedBeam == 0 ? sourceBeam : selectedBeam;
                    if (sourceBeam != frame.GetShotBeam(id) || beam < 1 || beam > maxCurrentBeam)
                        throw new InvalidOperationException("SHOT의 원본 또는 검사 Beam이 변경됐습니다. 결과를 다시 열어 주세요.");
                    if (!plans.TryGetValue(beam, out var plan))
                        plans[beam] = plan = _reviewManager.CreateAllPlan(recipe, beam, source.ShiftOffsetX, source.ShiftOffsetY);
                    var point = plan.FindPoint(id.CellNo, id.ShotNo);
                    if (point is null || point.BeamNo != beam || !IsSampleReviewTarget(point) || point.HeadNo != id.HeadNo
                        || !rows.TryGetValue(id, out var row) || !MatchesResultGeometry(row, point))
                        throw new InvalidOperationException("SHOT의 Recipe 배치·마스킹 또는 Beam을 확인해 주세요.");
                    return (Plan: plan, Point: point, Row: row, SourceBeam: sourceBeam);
                }).OrderBy(target => target.Point.PointNo).ToArray();
            }, token);
            if (!frame.RecipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Recipe가 변경되었습니다.");
            if (!CheckOperationAlarm(findMark ? "FIND MARK SINGLE" : moveOnly ? "SAMPLE MOVE" : "SAMPLE REINSPECTION")) return null;

            var updates = new List<ST_REVIEW_REINSPECTION_UPDATE>(targets.Length);
            var liveShots = new Dictionary<CSampleReviewPointId, CSampleReviewMeasurement?>(loaded.Shots);
            var displayParameters = SampleResultCoordinateParameters(recipe);
            _sampleReviewPreviousPlan = _reviewManager.CurrentPlan;
            // Inspection-only can be cancelled without issuing a Stage STOP.
            _sampleReviewSubmitted = !findMark;
            foreach (var (plan, point, row, sourceBeam) in targets)
            {
                token.ThrowIfCancellationRequested();
                if (!frame.RecipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase)
                    || _reviewManager.ReadReviewSimulationModes() != modes)
                    throw new InvalidOperationException("이동·검사 중 Recipe 또는 장치 모드가 변경되었습니다.");
                var shotProgress = (SampleResultMotion ?? progress) with
                {
                    Step = findMark ? "Vision 응답 대기 중" : "이동 중",
                    ActiveShot = new(point.CellNo, point.ShotNo),
                    BeamNo = point.BeamNo
                };
                Volatile.Write(ref _sampleResultMotion, shotProgress);
                var measured = await Task.Run(() => _reviewManager.ExecuteOneShot(plan with { Points = [point] },
                    point, action,
                    EN_ONE_SHOT_METHOD.MarkFindSingle,
                    step => Volatile.Write(ref _sampleResultMotion, shotProgress with { Step = step }),
                    token, saveResult: false), token);
                if ((measured.IsStageSimulation, measured.IsVisionSimulation) != modes
                    || _reviewManager.ReadReviewSimulationModes() != modes)
                    throw new InvalidOperationException("이동·검사 중 장치 모드가 변경되었습니다.");
                if (moveOnly)
                {
                    _statusReporter($"SAMPLE 이동 완료: CELL {row.CellNo:00} / {row.ShotName}");
                    return null;
                }
                var result = measured.Point;
                var converted = CReviewManager.VisionErrorToStageOffset(result.ErrorX, result.ErrorY, plan.VisionFlipType);
                updates.Add(new(row.CellNo, row.ShotKey, row.ShotName, sourceBeam, point.BeamNo,
                    result.ErrorX, result.ErrorY, converted.X, converted.Y, result.Judge)
                {
                    NgReason = string.IsNullOrWhiteSpace(result.NgReason) ? null : result.NgReason,
                    IsStageSimulation = measured.IsStageSimulation,
                    IsVisionSimulation = measured.IsVisionSimulation
                });
                // Reject a single-shot NG before it can reach the live map or interpolation.
                if (findMark && !string.Equals(result.Judge, "OK", StringComparison.OrdinalIgnoreCase))
                    break;

                double? x = null, y = null;
                if (HasReviewLevelResult(result))
                {
                    var offset = CManualInspectionCoordinateBridge.FromStage(
                        converted.X, converted.Y, displayParameters, point.HeadNo);
                    if (offset.IsFinite) { x = offset.XUm; y = offset.YUm; }
                }
                liveShots[new(point.CellNo, point.ShotNo, point.HeadNo)] = new(result.Judge, x, y)
                {
                    BeamNo = point.BeamNo,
                    IsDirectlyInspected = true
                };
                Volatile.Write(ref _sampleResultMotion, (SampleResultMotion ?? shotProgress) with
                {
                    DisplayResult = loaded with { Shots = new Dictionary<CSampleReviewPointId, CSampleReviewMeasurement?>(liveShots) }
                });
                SampleReviewResultsChanged?.Invoke(this, EventArgs.Empty);
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            token.ThrowIfCancellationRequested();
            _sampleReviewFinishing = true;
            var rejected = updates.Where(update => !string.Equals(update.Judge, "OK", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (rejected.Length > 0)
            {
                var shotList = string.Join("\n", rejected.Select(update =>
                    $"CELL {update.CellNo:00} / {update.ShotName} / BEAM {update.BeamNo:00} · {update.Judge}"));
                throw new InvalidOperationException(
                    $"재검사 결과 중 NG 또는 비정상 판정이 {rejected.Length}개 있습니다.\n\n{shotList}\n\n이번 재검사 결과 전체를 반영하지 않습니다.\n정상 SHOT을 포함한 모든 검사 결과와 OFFSET은 재검사 전 상태로 유지됩니다.");
            }
            Volatile.Write(ref _sampleResultMotion, (SampleResultMotion ?? progress) with { Step = "결과 저장 중" });
            NotifySampleReviewStateChanged();
            var path = await Task.Run(() => store.SaveReinspectionRevision(source, updates, DateTimeOffset.Now));
            CSampleReviewResultFrame revised;
            try
            {
                revised = await OpenSampleResultAsync(path, frame.RecipeId, frame.RunId);
            }
            catch (Exception error)
            {
                throw new CSampleReinspectionReloadException(path, error);
            }
            _statusReporter($"SAMPLE {operation} 결과 저장: {path}");
            return revised;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _statusReporter($"SAMPLE {operation} 작업을 중지했습니다.");
            return null;
        }
        finally
        {
            _sampleReviewSubmitted = false;
            _sampleReviewFinishing = false;
            _sampleReviewPreviousPlan = null;
            _sampleReviewCancellation = null;
            var hadDisplayResult = SampleResultMotion?.DisplayResult is not null;
            Volatile.Write(ref _sampleResultMotion, null);
            NotifySampleReviewStateChanged();
            if (hadDisplayResult) SampleReviewResultsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static void RequireDirectlyInspectedShots(CSampleReviewResultFrame frame, IEnumerable<CSampleReviewPointId> points)
    {
        if (points.Any(point => frame.Shots.GetValueOrDefault(point) is not { IsDirectlyInspected: true }))
            throw new InvalidOperationException("직접 검사한 SHOT만 결과 작업을 수행할 수 있습니다. 계산으로 산출된 SHOT은 작업할 수 없습니다.");
    }

    private static int GetSampleResultMaxBeam(ST_RECIPE_DEFINITION recipe)
    {
        var split = ReadRecipeInt(recipe, 1, "SPLITED_BEAM_COUNT");
        return CCellPatternCalculator.IsSupportedSplitBeamCount(split) ? split * split : 1;
    }

    private async Task<(ST_REVIEW_RESULT_FILE_DATA Source,
        Dictionary<CSampleReviewPointId, ST_REVIEW_RESULT_FILE_ROW> Rows, CSampleReviewResultFrame Frame)>
        ReadSampleResult(string path, string recipeId, string runId, CancellationToken token = default)
    {
        var recipe = _lastRecipe;
        var plan = _lastAllPlan;
        if (recipe is null || plan is null || !recipe.Id.Equals(recipeId, StringComparison.OrdinalIgnoreCase)
            || !recipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 Recipe 도면을 먼저 불러와 주세요.");
        var store = SampleResultFile ?? throw new InvalidOperationException("검사 결과 저장소가 연결되지 않았습니다.");
        var parameters = SampleResultCoordinateParameters(recipe);
        return await Task.Run(async () =>
        {
            var source = await store.Load(path, token);
            if (!source.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("현재 Recipe와 다른 검사 결과입니다.");
            var layout = plan.Points.ToDictionary(point => (point.CellNo, ToMatrixShotName(point)));
            var rows = new Dictionary<CSampleReviewPointId, ST_REVIEW_RESULT_FILE_ROW>();
            var values = new Dictionary<CSampleReviewPointId, CSampleReviewMeasurement?>();
            foreach (var row in source.Rows)
            {
                token.ThrowIfCancellationRequested();
                if (!layout.TryGetValue((row.CellNo, row.ShotName.Trim().ToUpperInvariant()), out var point))
                    throw new InvalidDataException($"CELL {row.CellNo} / {row.ShotName}을 현재 Recipe에서 찾을 수 없습니다.");
                if (row.HeadNo != point.HeadNo)
                    throw new InvalidDataException($"CELL {row.CellNo} / {row.ShotName}의 Head가 다릅니다. (파일 H{row.HeadNo:00} / 현재 H{point.HeadNo:00})");
                if (!MatchesResultGeometry(row, point))
                    throw new InvalidDataException($"CELL {row.CellNo} / {row.ShotName} 위치가 현재 Recipe와 다릅니다.");
                if (row.Judge is not ("OK" or "NG")) continue;
                double? x = null, y = null;
                if (!row.NgReason.Equals(CReviewNgReasons.VisionFind, StringComparison.OrdinalIgnoreCase)
                    && double.IsFinite(row.ErrorX) && double.IsFinite(row.ErrorY))
                {
                    var design = CManualInspectionCoordinateBridge.FromStage(row.ErrorX, row.ErrorY, parameters, row.HeadNo);
                    x = design.XUm;
                    y = design.YUm;
                }
                var id = new CSampleReviewPointId(point.CellNo, point.ShotNo, point.HeadNo);
                if (!rows.TryAdd(id, row))
                    throw new InvalidDataException($"CELL {row.CellNo} / {row.ShotName} 결과가 중복됩니다. 같은 SHOT의 여러 Beam 결과는 INSPECTION에서 확인해 주세요.");
                values.Add(id, new(row.Judge, x, y)
                {
                    BeamNo = row.BeamNo > 0 ? row.BeamNo : source.BeamNo,
                    // Legacy result files have no source column; calculated/retained rows are not new inspections.
                    IsDirectlyInspected = row.ResultSource is "" or "MEASURED" or "EDITED" or "MANUAL" or "ERROR"
                });
            }
            if (values.Count == 0) throw new InvalidDataException("표시할 검사 결과가 없습니다.");
            var beams = values.Values.OfType<CSampleReviewMeasurement>().Select(value => value.BeamNo).Distinct().Order().ToArray();
            return (source, rows, new CSampleReviewResultFrame(recipeId, runId, source.RunType, beams[0], values)
            {
                FilePath = source.FilePath,
                InspectionSummary = DescribeSampleResultInspection(source, beams),
                FileOffsetMethod = SampleResultType(source) switch
                {
                    "ROUGH" => ENSampleOffsetMethod.Rough,
                    "FINE" => ENSampleOffsetMethod.Fine,
                    _ => ENSampleOffsetMethod.Direct
                },
                RoughScope = CReviewResultCategory.Normalize(source.RuleScope),
                ResultStatus = source.ResultStatus
            });
        }, token);
    }

    private static string SampleResultType(ST_REVIEW_RESULT_FILE_DATA source)
    {
        var runType = CReviewResultCategory.Normalize(source.RunType);
        var rule = CReviewResultCategory.Normalize(source.Rule);
        var scope = CReviewResultCategory.Normalize(source.RuleScope);
        var lines = source.FineLineCount > 0 ? source.FineLineCount : source.LineCount;
        return runType switch
        {
            "ALL_SHOT" or "SELECT_SHOT" or "SELECT_LINE" or "SELECT" or "ROUGH" or "FINE"
                or "ONE_SHOT" or "ONE_LINE" or "BEAM_INSPECTION" => runType,
            _ when source.Origin.StartsWith("AUTO ZERO_LINE_FOLLOWUP", StringComparison.OrdinalIgnoreCase) => "AUTO 0선 후속",
            _ when rule == "FINE" || lines > 0 => "FINE",
            _ when rule == "SIMPLE" => "SIMPLE",
            _ when rule == "ROUGH" || scope is "HEAD" or "HEAD_CELL" => "ROUGH",
            _ => CReviewResultCategory.Manual(Path.GetFileName(Path.GetDirectoryName(source.FilePath))) ?? "종류 미기록"
        };
    }

    private static string DescribeSampleResultInspection(ST_REVIEW_RESULT_FILE_DATA source, IReadOnlyList<int> beams)
    {
        var mode = SampleResultType(source);
        var scope = CReviewResultCategory.Normalize(source.RuleScope);
        var lines = source.FineLineCount > 0 ? source.FineLineCount : source.LineCount;
        var method = source.InspectionMethod.Trim().ToUpperInvariant() switch
        {
            "IOF" or "FLYING" => "FLYING",
            "P2P" or "PTOP" => "PtoP",
            "" => "방식 미기록",
            _ => source.InspectionMethod.Trim()
        };
        var summary = mode.Replace('_', ' ');
        if (mode == "FINE")
        {
            if (source.Origin.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
                summary = $"AUTO {summary}";
            if (lines > 0)
                summary += $" {lines} LINE";
        }
        else if (mode == "ROUGH")
        {
            summary += scope switch { "HEAD" => " · HEAD", "HEAD_CELL" => " · HEAD + CELL", _ => "" };
        }
        return $"{summary} · {method} · BEAM {string.Join(", ", beams)}";
    }

    private static bool MatchesResultGeometry(ST_REVIEW_RESULT_FILE_ROW row, ST_REVIEW_PLAN_POINT point) =>
        row.HeadNo == point.HeadNo
        && MatchesStoredDesignCoordinate(row.DesignX, point.DesignX, row.DesignXStoredAtMicrometerPrecision)
        && MatchesStoredDesignCoordinate(row.DesignY, point.DesignY, row.DesignYStoredAtMicrometerPrecision);

    // 소수점 3자리로 저장된 구버전 좌표는 절반 단위(0.5 um)의 반올림 오차만 추가로 허용한다.
    private static bool MatchesStoredDesignCoordinate(double? stored, double current, bool micrometerPrecision) =>
        stored is not { } value || Math.Abs(value - current) <= (micrometerPrecision ? 0.000500001 : 0.0001);

    private Dictionary<string, string> SampleResultCoordinateParameters(ST_RECIPE_DEFINITION recipe)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in recipe.Parameters)
            if (!string.IsNullOrWhiteSpace(entry.Key)) parameters[entry.Key] = entry.Value;
        foreach (var entry in LoadCoordinatePreviewSettings())
            if (!string.IsNullOrWhiteSpace(entry.Key)) parameters[entry.Key] = entry.Value;
        return parameters;
    }
}
