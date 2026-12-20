namespace Drilling.Common.Station;

// Only AUTO owns this permit. Manual commands and the shared safety checks do not consult it.
public sealed partial class CStageRequestSequence
{
    private bool _opticArmed, _opticLost, _opticProcessCommitted;
    private long _opticBaseline;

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
            _opticArmed = true;
        }
        else if (LatchOpticFault(sample))
            throw new InvalidOperationException("OPTIC W400A 이상으로 AUTO 재시작 불가");
    }

    private bool LatchOpticFault((bool Able, long FaultRevision) sample)
    {
        if (_opticLost || sample.Able && sample.FaultRevision == _opticBaseline)
            return _opticLost;

        _opticLost = true;
        string reason = sample.Able ? "정상 복귀 전 이탈" : "운전 허가 없음";
        try { reason = _describeOpticLoss?.Invoke() ?? reason; }
        catch (Exception) { /* 진단 실패가 운전 허가 해제에 영향을 주지 않도록 한다. */ }
        var action = _opticProcessCommitted ? "가공 정리 후 AUTO 해제" : "AUTO 해제";
        LogEvent($"OPTIC_PERMIT_LOST W400A {reason} · {action}");
        return true;
    }

    public bool CheckOpticAuto() => CheckOpticAuto(commitProcess: false);

    private bool CheckOpticAuto(bool commitProcess)
    {
        CancellationTokenSource? stop;
        lock (_sync)
        {
            if (!_opticArmed) return false;
            LatchOpticFault(_readOpticPermit!());
            // Once PRC START is authorized, finish all heads, results, COMPLETE and release.
            // Independent safety, STOP and timeout cancellation remain in force.
            if (_opticProcessCommitted) return false;
            if (!_opticLost)
            {
                if (commitProcess) _opticProcessCommitted = true;
                return false;
            }
            stop = _stop;
        }

        // Cancellation callbacks can enter the sequence again.
        try { stop?.Cancel(); }
        catch (ObjectDisposedException) { }
        return true;
    }

    private void EnsureOpticAuto(CancellationToken token, bool commitProcess = false)
    {
        token.ThrowIfCancellationRequested();
        if (CheckOpticAuto(commitProcess))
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
            bool alarm = LatchOpticFault(_readOpticPermit!());
            _opticArmed = _opticLost = false;
            return alarm;
        }
    }
}
