namespace Drilling.Common.Interface;

// @스레드 [MELSEC] OPTIC 감시 - CMelsec의 폴링 잠금 안에서만 접근하며 화면 갱신은 상태를 변경하지 않는다.
internal sealed class COpticAliveMonitor
{
    internal const int ToggleIntervalMs = 1000;
    private const int TimeoutMs = 3 * ToggleIntervalMs;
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

    public void Observe(object? value, long readCycle, long nowMs)
    {
        if (value is not (0d or 1d))
        {
            Reset();
            return;
        }

        // @보호 [MELSEC] 재연결 - 읽기 공백이나 점멸 정지 전의 신호를 복구 후의 첫 변화로 세지 않는다.
        if (_level.HasValue && nowMs - _lastReadMs > ToggleIntervalMs)
            Reset();

        var on = value is 1d;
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

    public string? GetInvalidReason(object? runAbleValue, long runAbleCycle, long nowMs)
    {
        if (!_level.HasValue)
            return "W4000 ALIVE 0/1 수신 대기";
        if (nowMs - _lastReadMs > ToggleIntervalMs)
            return "W4000 ALIVE 수신 지연";
        if (nowMs - _lastChangeMs >= TimeoutMs)
            return "W4000 ALIVE 3초 이상 변화 없음";
        if (_changes < 2)
            return "W4000 ALIVE ON/OFF 양방향 전환 확인 중";
        if (runAbleCycle < _qualifiedCycle)
            return "ALIVE 확인 후 새 W400A 수신 대기";
        if (runAbleValue is not (0 or 101))
            return "W400A EQ RUN ABLE 값 오류 (0/101)";
        return null;
    }
}
