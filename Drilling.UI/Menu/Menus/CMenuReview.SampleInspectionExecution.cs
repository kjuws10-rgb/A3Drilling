namespace Drilling.UI.Menu.Menus;

using Drilling.Common.Managers;
using Drilling.Common.Review;
using Drilling.UI.Popup;
using Drilling.UI.Views;
using System.Collections.Concurrent;
using System.Windows.Threading;

public sealed partial class CMenuReview
{
    private CancellationTokenSource? _sampleReviewCancellation;
    private bool _sampleReviewSubmitted;
    private bool _sampleReviewFinishing;
    private ST_REVIEW_PLAN? _sampleReviewPreviousPlan;

    internal Func<string?> SampleReviewBlockReason { get; set; } = () => "MANUAL/PM 운전 조건이 연결되지 않았습니다.";
    public bool IsSampleReviewActive => _sampleReviewCancellation is not null;
    public bool CanStopSampleReview =>
        _sampleReviewCancellation is { IsCancellationRequested: false } && !_sampleReviewFinishing;
    public CSampleReviewResultFrame? SampleReviewResults { get; private set; }
    public event EventHandler? SampleReviewResultsChanged;

    public async Task<string?> StartSampleReviewAsync(CSampleInspectionPreviewRequest request, string recipeId, string runId)
    {
        if (!CanStartSampleReview()) return null;
        if (!recipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase)
            || !recipeId.Equals(_lastRecipe?.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 Recipe의 도면을 불러온 후 다시 시도해 주세요.");

        var preview = BuildSampleInspectionPreview(request);
        if (preview.Targets.Count == 0)
            throw new InvalidOperationException(preview.ValidationMessage ?? "검사 대상 Shot이 없습니다. 검사 조건 또는 Shot 선택을 확인해 주세요.");

        var detail = $"Recipe: {recipeId}\n{preview.Summary}\n{request.InspectionMethod} / Beam {request.BeamNo}";
        var shift = (X: 0.0, Y: 0.0);
        if (_stationManager.LastCompletedManualMof is { } completion)
        {
            var choice = CReviewShiftOffsetDialog.Show(completion, detail, recipeId);
            if (choice == EN_REVIEW_SHIFT_OFFSET_CHOICE.Cancel) return null;
            if (choice == EN_REVIEW_SHIFT_OFFSET_CHOICE.Apply)
                shift = (completion.ShiftOffsetX, completion.ShiftOffsetY);
        }
        else if (!CRecipeConfirmDialog.ShowConfirmation(
                     "SAMPLE 검사 시작",
                     $"{detail}\n\n성공 완료한 Manual MOF 이력이 없습니다.\nShift Offset 0.000 / 0.000 mm로 검사를 시작하시겠습니까?",
                     "시작"))
        {
            return null;
        }

        if (!CanStartSampleReview()) return null;
        using var cancellation = new CancellationTokenSource();
        _sampleReviewCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            NotifySampleReviewStateChanged();
            _statusReporter("SAMPLE 검사 준비 중...");
            await Dispatcher.Yield(DispatcherPriority.Background);
            var recipes = await _recipeManager.LoadRecipes(token);
            var recipe = recipes.FirstOrDefault(item => item.Id.Equals(recipeId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("현재 Recipe를 찾을 수 없습니다.");
            var plan = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var allPlan = _reviewManager.CreateAllPlan(recipe, request.BeamNo, shift.X, shift.Y);
                return CreateSampleReviewRunPlan(request, allPlan, preview.Targets);
            }, token);

            token.ThrowIfCancellationRequested();
            if (!recipeId.Equals(_selectedRecipeIdProvider(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Recipe가 변경되었습니다. 검사 대상을 다시 확인해 주세요.");
            if (!CheckOperationAlarm("SAMPLE REVIEW START")) return null;

            var product = await ResolveReviewProduct(plan, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(product.ProductId))
                throw new InvalidOperationException("Review 가능한 Glass가 없습니다. 현재 Glass와 Recipe를 확인해 주세요.");

            _statusReporter($"SAMPLE {request.Mode} 검사 시작 · {plan.ReviewPoints.Count:N0} Shot");
            var result = await RunSampleReview(plan, product.ProductId, recipe, runId, request, token);
            _sampleReviewFinishing = true;
            NotifySampleReviewStateChanged();
            if (result.State == EN_REVIEW_SEQUENCE_STATE.Failed)
            {
                ReportAndShowReviewFailure(result.Message);
            }
            else if (result.State == EN_REVIEW_SEQUENCE_STATE.Completed)
            {
                var message = $"SAMPLE 검사 완료 · {result.CompletedCount:N0}/{result.TotalCount:N0} Shot · NG {result.NgCount:N0}";
                var savedPath = _reviewManager.LastSavedResultPath;
                _statusReporter(string.IsNullOrWhiteSpace(savedPath) ? message : $"{message} · {savedPath}");
                if (RefreshInspectionResultsAsync is { } refresh)
                {
                    try { await refresh(); }
                    catch (Exception ex)
                    {
                        _statusReporter($"{message} · 결과는 저장됐지만 화면 갱신에 실패했습니다. {ex.Message}");
                    }
                }
                return savedPath;
            }
            else
            {
                _statusReporter($"SAMPLE · {result.Message} ({result.CompletedCount:N0}/{result.TotalCount:N0} Shot)");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _statusReporter("SAMPLE 검사를 중지했습니다.");
        }
        finally
        {
            _sampleReviewSubmitted = false;
            _sampleReviewFinishing = false;
            _sampleReviewPreviousPlan = null;
            _sampleReviewCancellation = null;
            NotifySampleReviewStateChanged();
        }
        return null;
    }

    public void StopSampleReview()
    {
        if (!CanStopSampleReview || _sampleReviewCancellation is not { } cancellation) return;

        // 시퀀스 동작이 이미 끝났다면 완료 결과 저장은 중단하지 않는다.
        var state = _reviewManager.SequenceState;
        if (_sampleReviewSubmitted && state == EN_REVIEW_SEQUENCE_STATE.Completed
            && !ReferenceEquals(_sampleReviewPreviousPlan, _reviewManager.CurrentPlan))
            return;

        try
        {
            if (_sampleReviewSubmitted && state is EN_REVIEW_SEQUENCE_STATE.Running or EN_REVIEW_SEQUENCE_STATE.Stopping)
                _reviewManager.Stop();
        }
        finally
        {
            cancellation.Cancel();
            NotifySampleReviewStateChanged();
            _statusReporter("SAMPLE 검사 정지 요청");
        }
    }

    private bool CanStartSampleReview()
    {
        if (IsInspectionNavigationLocked)
            throw new InvalidOperationException("다른 검사 또는 정지 처리가 진행 중입니다.");
        if (SampleReviewBlockReason() is { } reason)
            throw new InvalidOperationException(reason);
        return CheckOperationAlarm("SAMPLE REVIEW START");
    }

    private void NotifySampleReviewStateChanged()
    {
        OnPropertyChanged(nameof(IsSampleReviewActive));
        OnPropertyChanged(nameof(CanStopSampleReview));
        NotifyReviewExecutionCommandStates(refreshBeamInspectionDisplay: false);
    }

    private async Task<ST_REVIEW_SEQUENCE_STATUS> RunSampleReview(
        ST_REVIEW_PLAN plan, string productId, ST_RECIPE_DEFINITION recipe, string runId,
        CSampleInspectionPreviewRequest request, CancellationToken token)
    {
        var parameters = SampleResultCoordinateParameters(recipe);

        static CSampleReviewPointId PointId(ST_REVIEW_PLAN_POINT point) =>
            new(point.CellNo, point.ShotNo, point.HeadNo);
        var results = plan.ReviewPoints.ToDictionary(PointId, _ => (CSampleReviewMeasurement?)null);
        var pending = new ConcurrentQueue<(CSampleReviewPointId Id, CSampleReviewMeasurement Value)>();
        void Publish(ST_REVIEW_PLAN update)
        {
            // 새로 측정된 Shot만 큐에 넣고 도면과 화면은 UI 틱에서 한 번에 갱신한다.
            if (update.PointUpdates is not { } points) return;
            foreach (var point in points)
            {
                if (point.State is not (EN_REVIEW_POINT_STATE.Ok or EN_REVIEW_POINT_STATE.Ng)) continue;
                double? x = null, y = null;
                if (HasReviewLevelResult(point))
                {
                    try
                    {
                        var offset = CManualInspectionCoordinateBridge.FromVision(
                            point.ErrorX, point.ErrorY, update.VisionFlipType, parameters, point.HeadNo);
                        if (offset.IsFinite) { x = offset.XUm; y = offset.YUm; }
                    }
                    catch (InvalidOperationException error)
                    {
                        System.Diagnostics.Trace.TraceWarning("SAMPLE Review display conversion: " + error.Message);
                    }
                }
                pending.Enqueue((PointId(point), new(point.Judge, x, y)));
            }
        }
        void FlushMeasurements()
        {
            var dirty = false;
            var count = pending.Count;
            for (var index = 0; index < count && pending.TryDequeue(out var measurement); index++)
            {
                if (Equals(results[measurement.Id], measurement.Value)) continue;
                results[measurement.Id] = measurement.Value;
                dirty = true;
            }
            if (dirty) SampleReviewResultsChanged?.Invoke(this, EventArgs.Empty);
        }

        SampleReviewResults = new(recipe.Id, runId, request.Mode, request.BeamNo, results);
        SampleReviewResultsChanged?.Invoke(this, EventArgs.Empty);
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        timer.Tick += (_, _) => FlushMeasurements();
        _sampleReviewPreviousPlan = _reviewManager.CurrentPlan;
        _sampleReviewSubmitted = true;
        timer.Start();
        try
        {
            return await Task.Run(() => _reviewManager.Start(plan, productId, Publish, token), token);
        }
        finally
        {
            timer.Stop();
            FlushMeasurements();
        }
    }

    internal static ST_REVIEW_PLAN CreateSampleReviewRunPlan(
        CSampleInspectionPreviewRequest request,
        ST_REVIEW_PLAN allPlan,
        IReadOnlyList<CSampleInspectionTarget> confirmedTargets)
    {
        var confirmed = confirmedTargets.ToHashSet();
        var preview = BuildSampleInspectionPreview(request, allPlan);
        var targets = preview.Targets;
        if (preview.ValidationMessage is { } validationMessage)
            throw new InvalidOperationException(validationMessage);
        if (confirmed.Count == 0 || !confirmed.SetEquals(targets))
            throw new InvalidOperationException("Recipe 또는 Setting 변경으로 검사 대상이 달라졌습니다. 도면을 다시 확인해 주세요.");

        var keys = targets.Select(target => target.ShotKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var points = allPlan.ReviewPoints.Where(point => keys.Contains(point.ShotKey)).ToArray();
        var correction = request.Mode switch
        {
            "ROUGH" => new ST_REVIEW_CORRECTION_PLAN(EN_REVIEW_CORRECTION_RULE.Rough,
                request.UseHeadCellScope ? EN_REVIEW_CORRECTION_SCOPE.HeadCell : EN_REVIEW_CORRECTION_SCOPE.Head,
                allPlan.Points),
            "FINE" => new ST_REVIEW_CORRECTION_PLAN(EN_REVIEW_CORRECTION_RULE.Fine,
                EN_REVIEW_CORRECTION_SCOPE.HeadCell, allPlan.Points, FineLineCount: request.FineLineCount),
            _ => null
        };
        return allPlan with
        {
            Points = points,
            CorrectionPlan = correction,
            InspectionMethod = request.InspectionMethod switch
            {
                "PtoP" => PointToPointInspectionMethod,
                "FLYING" => InspectionOnFlyMethod,
                _ => throw new ArgumentException("지원하지 않는 검사 방식입니다.", nameof(request))
            },
            ResultType = request.Mode.Replace(' ', '_')
        };
    }
}
