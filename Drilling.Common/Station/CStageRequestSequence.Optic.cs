using Drilling.Common.Interface;

namespace Drilling.Common.Station;

// Only AUTO owns this permit. Manual commands and the shared safety checks do not consult it.
public sealed partial class CStageRequestSequence
{
    private bool _opticArmed, _opticLost, _opticProcessCommitted;
    private long _opticBaseline, _opticDelayBaseline;
    private bool _opticIdle, _opticWaiting;
    private DateTimeOffset? _stageInputsAfter;
    private enum OpticGate { Observe, WaitForStage, AcceptStage, Active, CommitProcess }
    private enum OpticDecision { Ready, Retry, Stop }

    // Called under _sync. AUTO INIT may restart the worker but must not erase a pending fault.
    private void ArmOpticAuto()
    {
        if (_readOpticPermit is null) return;
        var sample = _readOpticPermit();
        if (!_opticArmed)
        {
            if (!sample.Able)
                throw new InvalidOperationException("OPTIC W400A Run Able 확인 필요");
            _opticBaseline = sample.FaultRevision;
            _opticDelayBaseline = sample.DelayRevision;
            _opticArmed = true;
            _opticIdle = true;
        }
        else
        {
            // STOP may have ended the polling loop before the worker consumed a short delay.
            if (CanRecheckWhileIdle(sample))
            {
                if (!sample.Able) throw new InvalidOperationException("OPTIC W400A 재수신 후 AUTO를 시작하세요.");
                RecoverIdlePermit(sample);
            }
            if (LatchOpticFault(sample))
                throw new InvalidOperationException("OPTIC W400A 이상으로 AUTO 재시작 불가");
        }
    }

    private bool CanRecheckWhileIdle(ST_OPTIC_AUTO_PERMIT sample) =>
        _opticIdle && !_opticLost && !_opticProcessCommitted && sample.FaultRevision == _opticBaseline
        && (sample.Able || sample.RetryAgeMs.HasValue);

    private void RecoverIdlePermit(ST_OPTIC_AUTO_PERMIT sample)
    {
        if (!_opticWaiting && sample.DelayRevision == _opticDelayBaseline) return;
        _opticDelayBaseline = sample.DelayRevision;
        _opticWaiting = false;
        _stageInputsAfter = DateTimeOffset.UtcNow;
        LogEvent("OPTIC_RECOVERED W400A 101 재수신 · Stage 요청 재확인");
    }

    // A cached ABLE may have been withdrawn while W400A was delayed. Let each group
    // become eligible again with its own regular samples, without forcing a full scan.
    private ST_STAGE_SIGNAL_SNAPSHOT ReadIdleSignals()
    {
        var sample = ReadSignals();
        if (_stageInputsAfter is not { } after) return sample;
        if (sample.Values.Values.All(value => !value.IsValid || value.UpdatedAt >= after))
        {
            _stageInputsAfter = null;
            return sample;
        }
        return sample with
        {
            Values = sample.Values.Where(pair => pair.Value.UpdatedAt >= after)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
        };
    }

    private bool LatchOpticFault(ST_OPTIC_AUTO_PERMIT sample)
    {
        if (_opticLost || sample.Able && sample.FaultRevision == _opticBaseline && sample.DelayRevision == _opticDelayBaseline)
            return _opticLost;

        _opticLost = true;
        string reason = sample.Able ? "정상 복귀 전 이탈" : "운전 허가 없음";
        try { reason = _describeOpticLoss?.Invoke() ?? reason; }
        catch (Exception) { /* 진단 실패가 운전 허가 해제에 영향을 주지 않도록 한다. */ }
        var action = _opticProcessCommitted ? "가공 정리 후 AUTO 해제" : "AUTO 해제";
        LogEvent($"OPTIC_PERMIT_LOST W400A {reason} · {action}");
        return true;
    }

    public bool CheckOpticAuto() => CheckPermit(OpticGate.Observe) == OpticDecision.Stop;

    // The independent prewait monitor must not initiate a new move during revalidation.
    // This is not the cancellation predicate of a move that has already started.
    internal bool CanStartPrewait()
    {
        lock (_sync)
        {
            if (_stop?.IsCancellationRequested == true) return false;
            if (!_opticArmed) return true;
            var sample = _readOpticPermit!();
            return !_opticLost && !_opticWaiting && sample.Able && sample.FaultRevision == _opticBaseline
                && sample.DelayRevision == _opticDelayBaseline;
        }
    }

    private OpticDecision CheckPermit(OpticGate gate)
    {
        CancellationTokenSource? stop;
        lock (_sync)
        {
            if (!_opticArmed) return OpticDecision.Ready;
            var sample = _readOpticPermit!();
            // Never turn STALE into a valid 101. Only an idle AUTO session may wait for a new sample.
            // Interrupted connections, bad values and a missed 0 -> 101 still change FaultRevision.
            if (CanRecheckWhileIdle(sample) && gate is OpticGate.WaitForStage or OpticGate.AcceptStage or OpticGate.Observe)
            {
                if (!sample.Able && sample.RetryAgeMs is { } age)
                {
                    if (!_opticWaiting)
                        LogEvent($"OPTIC_WAIT W400A 수신 지연 {age} ms · AUTO 유지, 새 요청 보류");
                    _opticWaiting = true;
                    return OpticDecision.Retry;
                }
                if (sample.Able && (_opticWaiting || sample.DelayRevision != _opticDelayBaseline))
                {
                    // Only the worker may clear the hold and re-read the current Stage inputs.
                    if (gate == OpticGate.Observe) return OpticDecision.Retry;
                    RecoverIdlePermit(sample);
                    if (gate == OpticGate.AcceptStage) return OpticDecision.Retry;
                }
            }

            LatchOpticFault(sample);
            // After PRC START, retain the existing release and cleanup order, including deferred loss.
            if (_opticProcessCommitted) return OpticDecision.Ready;
            if (!_opticLost)
            {
                if (gate == OpticGate.WaitForStage) _opticIdle = true;
                else if (gate != OpticGate.Observe) _opticIdle = false;
                if (gate == OpticGate.CommitProcess) _opticProcessCommitted = true;
                return OpticDecision.Ready;
            }
            stop = _stop;
        }

        // Cancellation callbacks can enter the sequence again.
        try { stop?.Cancel(); }
        catch (ObjectDisposedException) { }
        return OpticDecision.Stop;
    }

    private bool CheckStagePermit(CancellationToken token, OpticGate gate)
    {
        token.ThrowIfCancellationRequested();
        var decision = CheckPermit(gate);
        if (decision == OpticDecision.Stop) throw new OperationCanceledException(token);
        return decision == OpticDecision.Ready;
    }

    private void EnsureOpticAuto(CancellationToken token, bool commitProcess = false)
    {
        token.ThrowIfCancellationRequested();
        if (CheckPermit(commitProcess ? OpticGate.CommitProcess : OpticGate.Active) != OpticDecision.Ready)
            throw new OperationCanceledException(token);
    }

    private void EndOpticProcess()
    {
        lock (_sync)
            _opticProcessCommitted = false;
        CheckOpticAuto();
    }

    // Only consume the fault when AUTO has actually ended, including the operator's exit path.
    public bool LeaveOpticAuto()
    {
        lock (_sync)
        {
            if (!_opticArmed || _worker is { IsCompleted: false } || NeedsCleanup) return false;
            var sample = _readOpticPermit!();
            // An operator exit while awaiting a fresh 101 is not an OPTIC failure.
            bool alarm = !CanRecheckWhileIdle(sample) && LatchOpticFault(sample);
            _stageInputsAfter = null;
            _opticArmed = _opticLost = _opticIdle = _opticWaiting = false;
            return alarm;
        }
    }
}
