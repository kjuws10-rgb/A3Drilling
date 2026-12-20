namespace Drilling.Common.Interface;

// @스레드 [MELSEC] OPTIC 감시 - CMelsec의 폴링 잠금 안에서만 접근하며 화면 갱신은 상태를 변경하지 않는다.
internal sealed class COpticAliveMonitor
{
    internal const int ToggleIntervalMs = 1000;
    private const int TimeoutMs = 10_000;
    private bool? _level;
    private long _lastReadMs;
    private long _lastChangeMs;
    public void Reset() => _level = null;

    // @통신 [MELSEC] DWORD 무배율 수신은 int, 기존 배율로 환산한 값은 double이다.
    internal static bool IsLevel(object? value) => value is 0 or 1 or 0d or 1d;

    // @알람 [OPTIC] 화면 조회나 판독 공백으로 고정 시간을 늘리지 않고 마지막 정상 표본까지의 시간만 센다.
    internal bool IsTimedOut(long nowMs) => _level.HasValue && nowMs - _lastReadMs <= ToggleIntervalMs
        && _lastReadMs - _lastChangeMs >= TimeoutMs;

    public void Observe(object? value, long nowMs)
    {
        if (!IsLevel(value))
        {
            Reset();
            return;
        }

        // @보호 [MELSEC] 재연결 - 수신 공백은 같은 값이 지속된 시간에 포함하지 않는다.
        if (_level.HasValue && nowMs - _lastReadMs > ToggleIntervalMs)
            Reset();

        var on = value is 1 or 1d;
        _lastReadMs = nowMs;
        if (_level == on)
            return;
        _level = on;
        _lastChangeMs = nowMs;
    }
}
