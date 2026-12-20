namespace Drilling.Common.Interface;

// @스레드 [MELSEC] OPTIC 감시 - CMelsec의 폴링 잠금 안에서만 접근하며 화면 갱신은 상태를 변경하지 않는다.
internal sealed class COpticAliveMonitor
{
    internal const int ToggleIntervalMs = 1000;
    private const int TimeoutMs = 10_000;
    internal const string AlarmReason = "W4000 ALIVE 10초 이상 동일값 수신";
    private bool? _level;
    private long _lastReadMs;
    private long _lastChangeMs;
    private int _changes;
    private long _qualifiedCycle;

    public void Reset()
    {
        _level = null;
        _changes = 0;
        _qualifiedCycle = 0;
    }

    // @통신 [MELSEC] DWORD 무배율 수신은 int, 기존 배율로 환산한 값은 double이다.
    internal static bool IsLevel(object? value) => value is 0 or 1 or 0d or 1d;

    // @알람 [OPTIC] 화면 조회나 판독 공백으로 고정 시간을 늘리지 않고 마지막 정상 표본까지의 시간만 센다.
    internal bool IsTimedOut(long nowMs) => _level.HasValue && nowMs - _lastReadMs <= ToggleIntervalMs
        && _lastReadMs - _lastChangeMs >= TimeoutMs;

    public void Observe(object? value, long readCycle, long nowMs)
    {
        if (!IsLevel(value))
        {
            Reset();
            return;
        }

        // @보호 [MELSEC] 재연결 - 읽기 공백이나 점멸 정지 전의 신호를 복구 후의 첫 변화로 세지 않는다.
        if (_level.HasValue && nowMs - _lastReadMs > ToggleIntervalMs)
            Reset();

        var on = value is 1 or 1d;
        _lastReadMs = nowMs;
        if (_level == on)
            return;
        if (_level.HasValue && nowMs - _lastChangeMs >= TimeoutMs)
            Reset();

        // @통신 [MELSEC] OPTIC 검증 - 최초 수신 후 상승과 하강을 모두 확인한 주기부터 W400A를 신뢰한다.
        if (_level.HasValue && _changes < 2)
        {
            _changes++;
            if (_changes == 2)
                _qualifiedCycle = readCycle;
        }
        _level = on;
        _lastChangeMs = nowMs;
    }

    internal string? GetAliveInvalidReason(long nowMs)
    {
        if (!_level.HasValue)
            return "W4000 ALIVE 0/1 수신 대기";
        if (nowMs - _lastReadMs > ToggleIntervalMs)
            return "W4000 ALIVE 수신 지연";
        if (IsTimedOut(nowMs))
            return AlarmReason;
        if (_changes < 2)
            return "W4000 ALIVE ON/OFF 양방향 전환 확인 중";
        return null;
    }

    public string? GetInvalidReason(object? runAbleValue, long runAbleCycle, long nowMs)
    {
        if (GetAliveInvalidReason(nowMs) is { } reason)
            return reason;
        if (runAbleCycle < _qualifiedCycle)
            return "ALIVE 확인 후 새 W400A 수신 대기";
        if (runAbleValue is not (0 or 101))
            return "W400A EQ RUN ABLE 값 오류 (0/101)";
        return null;
    }
}
