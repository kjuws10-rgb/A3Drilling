using System.Diagnostics;
using Drilling.Common.Interface;

namespace Drilling.Common.Station;

public sealed partial class CProtectWindowUsageRequest
{
    // Only the monitor and Update change state (under _gate). Laser/sequence guards read without blocking.
    private enum ExchangePhase { Idle, WaitForReset, Active, Failed }
    private ExchangePhase _phase;
    private long _idleSample;
    private long _baseline;
    private long _started;
    private volatile string? _emissionBlockReason;
    public string? EmissionBlockReason => _emissionBlockReason;
    public Action<string>? ExchangeFailed { get; set; }

    private static string Signal(ST_PTW_INPUT input) => input.Value?.ToString() ?? input.State;

    private void RequireExchangeIdle()
    {
        if (_emissionBlockReason is { } reason)
            throw new InvalidOperationException(reason);
        var request = interfaces.Melsec.GetPtwSnapshot().Request;
        if (request.Value != 0)
            throw new InvalidOperationException($"보호윈도우 W804E 교체 요청 OFF 미확인 · {Signal(request)}");
    }

    private static bool ResultsReset(ST_PTW_SNAPSHOT s) =>
        s.SequenceComplete.Value == 0 && s.Exchange.Value == 0 && s.Flatness.Value == 0;

    private void BeginExchange(string recipeId, int maximum, int retryLimit)
    {
        _pendingRecipeId = recipeId;
        _pendingCycle = _currentCycle;
        _pendingMaximumCount = maximum;
        _retryLimit = retryLimit;
        _retryRequestsIssued = 0;
        WaitForReset();
    }

    private void WaitForReset()
    {
        _emissionBlockReason = "보호윈도우 교체 신호 초기화 대기";
        _phase = ExchangePhase.WaitForReset;
        _started = Stopwatch.GetTimestamp();
        _committedHandoverCount = null;
        _idleSample = 0;
    }

    private void Arm(long baseline)
    {
        _emissionBlockReason = "보호윈도우 교체 및 평탄도 확인 중";
        _phase = ExchangePhase.Active;
        _baseline = baseline;
        _started = Stopwatch.GetTimestamp();
    }

    private async Task TryStartExchange(ST_PTW_SNAPSHOT s, CancellationToken token)
    {
        // Do not reuse a previous request or a result still high during the Stage's 3 s hold.
        if (s.Request.Value == 1)
        {
            FailExchange("교체 준비 중 다른 W804E 요청 감지");
            return;
        }
        if (s.Request.Value != 0 || !ResultsReset(s) || s.Exist.Value is null ||
            interfaces.ProtectWindow.IsCounting || s.ManualRequest.Value == 1)
            return;
        Arm(s.Sequence);
        WriteLog($"EXCHANGE_REQUEST Recipe={_pendingRecipeId}; Retry={_retryRequestsIssued}/{_retryLimit}; Baseline={_baseline}");
        // Arm before writing. A very fast result may arrive during the W804E readback wait.
        await PublishIfChanged(RequestId, 1, token).ConfigureAwait(false);
    }

    /// <summary>Consume Stage pulses from the MELSEC owner's history, once per W804E request.</summary>
    public async Task CheckCompletion(Func<string> selectedRecipe, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var s = interfaces.Melsec.GetPtwSnapshot();
            var trace = $"W804E={Signal(s.Request)}; WF140={Signal(s.Exist)}; WF150={Signal(s.SequenceComplete)}; WF152={Signal(s.Exchange)}; WF154={Signal(s.Flatness)}";
            if (_lastSignalTrace != trace)
            {
                _lastSignalTrace = trace;
                WriteLog($"EXCHANGE_SIGNALS {trace}; Recipe={_pendingRecipeId}");
            }

            if (_phase is ExchangePhase.Idle or ExchangePhase.Failed)
            {
                if (s.Request.Value == 0)
                {
                    // A failed exchange stays blocked until a new request has completed successfully.
                    _idleSample = ResultsReset(s) ? s.Sequence : 0;
                    return;
                }
                if (s.Request.Value != 1 || (_phase == ExchangePhase.Failed && _idleSample == 0))
                    return;

                // On startup W804E and Stage feedback are read in different polling blocks.
                if (s.SequenceComplete.State == "PENDING" || s.Flatness.State == "PENDING" ||
                    s.Exchange.State == "PENDING" || s.Exist.State == "PENDING")
                    return;

                // A manual request can arrive between monitor ticks. On restart without an observed
                // idle state we can only adopt a request with all results still at zero.
                bool fromIdle = _idleSample > 0 && s.Request.Ok > _idleSample && s.Request.Invalid <= _idleSample;
                if (!fromIdle && (!ResultsReset(s) || s.Exchange.Ng > s.Request.Ok || s.Flatness.Ng > s.Request.Ok))
                {
                    FailExchange("W804E 기존 요청 · 교체 신호 초기화 이력 없음");
                    return;
                }
                var recipeId = selectedRecipe();
                var policy = await LoadPolicy(recipeId, token).ConfigureAwait(false);
                BeginExchange(recipeId, policy.MaximumCount, policy.RetryCount);
                Arm(fromIdle ? s.Request.Ok : s.Sequence);
                WriteLog($"EXCHANGE_RECOVERY_REQUEST Recipe={recipeId}; Baseline={_baseline}");
            }

            if (Stopwatch.GetElapsedTime(_started) >= TimeSpan.FromMinutes(2))
            {
                FailExchange($"교체 확인 120초 초과 · {_phase} · {trace}");
                return;
            }
            if (_phase == ExchangePhase.WaitForReset)
            {
                await TryStartExchange(s, token).ConfigureAwait(false);
                return;
            }
            if (!ReadyForHandover(s))
                return;

            var map = interfaces.Melsec.Map;
            EnsureConnectedRoute(RequestId, map);
            EnsureConnectedRoute(CountId, map);
            var recipe = _pendingRecipeId!;
            if (_committedHandoverCount is null)
            {
                var count = await ReadHandoverCount(map, token).ConfigureAwait(false);
                if (!ReadyForHandover(interfaces.Melsec.GetPtwSnapshot()))
                    return;
                _committedHandoverCount = await recipes.SetProtectWindowCount(recipe, count, token).ConfigureAwait(false);
                WriteLog($"TRAY_COUNT_PERSISTED Recipe={recipe}; Count={_committedHandoverCount}");
            }

            // A failed W8052 readback must not cause another Recipe persistence on retry.
            var completedCount = _committedHandoverCount.Value;
            if (!ReadyForHandover(interfaces.Melsec.GetPtwSnapshot()))
                return;
            await PublishIfChanged(CountId, completedCount, token).ConfigureAwait(false);
            if (!ReadyForHandover(interfaces.Melsec.GetPtwSnapshot()))
                return;
            await PublishIfChanged(RequestId, 0, token).ConfigureAwait(false);
            if (completedCount >= _pendingMaximumCount && _retryRequestsIssued < _retryLimit)
            {
                _retryRequestsIssued++;
                WaitForReset();
                WriteLog($"EXCHANGE_RETRY_PENDING Recipe={recipe}; TrayCount={completedCount}; Maximum={_pendingMaximumCount}; Attempt={_retryRequestsIssued}/{_retryLimit}");
                return;
            }

            _phase = ExchangePhase.Idle;
            _acknowledgedCycle = _pendingCycle;
            _pendingRecipeId = null;
            _pendingCycle = null;
            _emissionBlockReason = null;
            MonitoringError = "";
            if (completedCount >= _pendingMaximumCount)
            {
                WriteLog($"EXCHANGE_RETRY_EXHAUSTED Recipe={recipe}; TrayCount={completedCount}; Maximum={_pendingMaximumCount}; RetryCount={_retryRequestsIssued}");
                NotifyRetryExhausted(new(recipe, completedCount, _pendingMaximumCount, _retryRequestsIssued));
            }
            else
                WriteLog($"EXCHANGE_COMPLETE Recipe={recipe}; TrayCount={completedCount}; W804E=OFF");
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool ReadyForHandover(ST_PTW_SNAPSHOT s)
    {
        // OK/NG record the last transition ordinal, not the current level. NG wins, even after
        // automatic reset to zero. A lost observation or a different request invalidates the cycle.
        if (s.Exchange.Ng > _baseline || s.Flatness.Ng > _baseline)
            return FailExchange(s.Exchange.Ng > _baseline ? "WF152 교체 NG" : "WF154 평탄도 NG");
        if (s.Request.Invalid > _baseline || s.SequenceComplete.Invalid > _baseline ||
            s.Exchange.Invalid > _baseline || s.Flatness.Invalid > _baseline || s.Exist.Invalid > _baseline)
            return FailExchange("교체 중 MELSEC 신호 유효성 상실");
        if (s.Request.Zero > _baseline || s.Request.Value == 0)
            return FailExchange("교체 인계 전 W804E 요청 해제");
        if (s.Request.Value != 1 || s.SequenceComplete.Value != 1 || s.SequenceComplete.Ok <= _baseline ||
            s.Exchange.Value is null || s.Flatness.Value is null || s.Exchange.Ok <= _baseline || s.Flatness.Ok <= _baseline)
            return false;
        // Require a presence sample at or after sequence completion, not the pre-exchange window.
        if (s.Exist.Sequence < s.SequenceComplete.Ok || s.Exist.Value is null)
            return false;
        return s.Exist.Value == 1 || FailExchange("교체 완료 후 WF140 보호윈도우 없음");
    }

    private bool FailExchange(string reason)
    {
        _phase = ExchangePhase.Failed;
        _idleSample = 0;
        _emissionBlockReason = MonitoringError = $"보호윈도우 · {reason}";
        WriteLog($"EXCHANGE_FAILED Recipe={_pendingRecipeId}; {MonitoringError}");
        try { ExchangeFailed?.Invoke(MonitoringError); }
        catch (Exception error) { WriteLog($"EXCHANGE_ALARM_FAILED {error.Message}"); }
        return false;
    }
}
