using System.Diagnostics;

namespace Drilling.Common.Interface;

// RetryAgeMs describes a short gap after a valid 101. It is never a permit to start work.
public readonly record struct ST_OPTIC_AUTO_PERMIT(
    bool Able, long FaultRevision, long DelayRevision = 0, int? RetryAgeMs = null);

public sealed partial class CMelsec
{
    private const int OpticDeviceNo = 0;
    private const int OpticPollLimitMs = 1000;
    private readonly HashSet<string> _opticRunAbleIds = new(StringComparer.OrdinalIgnoreCase);
    // AUTO 진입 시점의 번호와 비교한다. 0을 수신한 뒤 101로 돌아와도 중간 이탈을 놓치지 않는다.
    private long _opticFaultRevision;
    private long _opticDelayRevision;
    private long _lastOpticReceive;
    private const int OpticRecheckMs = 1000;
    private string _lastOpticFault = "";

    // _pollLock 안에서 이탈 번호와 근거를 함께 갱신한다. 다음 정상 수신도 직전 이탈을 지우지 않는다.
    private void RecordOpticFault(string reason)
    {
        _opticFaultRevision++;
        _lastOpticFault = reason;
    }

    internal string DescribeOpticLoss()
    {
        lock (_pollLock)
        {
            var current = CurrentOpticRunAble();
            if (current is null) return "맵 미설정";
            if (current is { IsValid: true, Value: 101 }) return $"현재 101 · 직전 {_lastOpticFault}";
            if (current.IsValid) return $"수신값 {current.Value}";
            return current.State switch
            {
                EN_MELSEC_CACHE_STATE.Stale when _opticRunAbleId is { } id && _cachedValues.TryGetValue(id, out var last)
                    && last.UpdatedAt is { } at => $"수신 지연 (STALE) · 마지막 수신 후 {OpticAge(at, DateTimeOffset.UtcNow).TotalMilliseconds:F0} ms",
                EN_MELSEC_CACHE_STATE.Stale => "수신 지연 (STALE)",
                EN_MELSEC_CACHE_STATE.Offline => "통신 끊김 (OFFLINE)",
                EN_MELSEC_CACHE_STATE.Pending => "수신 대기 (PENDING)",
                _ => $"수신 오류 · {current.ErrorMessage}"
            };
        }
    }
    private string? _opticAliveId;
    private string? _opticRunAbleId;

    private void BindOpticInputs(List<PollItem> items)
    {
        // @보호 [MELSEC] OPTIC 맵 검증 - 별칭도 실제 W 주소로 확인하고 중복되거나 형식이 다른 입력은 사용하지 않는다.
        static bool At(PollItem item, int address) =>
            item.Data.DeviceNo == OpticDeviceNo && item.Address.Device == "W" &&
            item.Address.Number == address && item.Address.BitIndex is null;

        static string? Match(PollItem[] rows)
        {
            if (rows.Length != 1 || rows[0].Data is not
                { Direction: EN_MELSEC_DIRECTION.In, Access: EN_MELSEC_ACCESS.Read, Length: 2,
                  PollMs: > 0 and < OpticPollLimitMs })
                return null;

            // @통신 [MELSEC] 배율 검증 - W4000은 현재 원시 0/1과 기존 0/10000 맵을 지원한다. W400A는 원시 0/101만 사용한다.
            var row = rows[0].Data;
            var valid = rows[0].Address.Number == 0x4000
                ? row is { DataType: EN_MELSEC_DATA_TYPE.DWord, ReadScale: 1, WriteScale: 1 }
                    or { DataType: EN_MELSEC_DATA_TYPE.DWord or EN_MELSEC_DATA_TYPE.Double, ReadScale: 0.0001, WriteScale: 10000 }
                : row is { DataType: EN_MELSEC_DATA_TYPE.DWord, ReadScale: 1, WriteScale: 1 };
            return valid ? NormalizeId(row.Id) : null;
        }

        RecordOpticFault("맵 변경");
        _lastOpticReceive = 0;
        _opticAliveId = Match(items.Where(item => At(item, 0x4000)).ToArray());
        var runInputs = items.Where(item => At(item, 0x400A)).ToArray();
        _opticRunAbleId = Match(runInputs);
        _opticRunAbleIds.Clear();
        _opticRunAbleIds.Add("OPTIC_EQ_RUN_ABLE");
        foreach (var item in runInputs)
            _opticRunAbleIds.Add(NormalizeId(item.Data.Id));
    }

    private void ResetOpticConnection(int deviceNo)
    {
        if (deviceNo != OpticDeviceNo) return;
        lock (_pollLock)
        {
            RecordOpticFault("통신 끊김");
            // On link loss discard the previous 101. The next valid W400A read is sufficient.
            if (_opticRunAbleId is { } id && _cachedValues.TryGetValue(id, out var previous) && previous.IsValid)
                _cachedValues[id] = previous with { Value = null, State = EN_MELSEC_CACHE_STATE.Error,
                    ErrorMessage = "MELSEC 통신 오류 · W400A 재수신 필요" };
        }
    }

    // Called under _pollLock. A wall-clock correction must not prolong an idle hold.
    private TimeSpan OpticAge(DateTimeOffset last, DateTimeOffset now)
    {
        var elapsed = _lastOpticReceive == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_lastOpticReceive);
        return now - last > elapsed ? now - last : elapsed;
    }

    private void ObserveOpticRead(ST_MELSEC_CACHED_VALUE? previous, object value,
        DateTimeOffset now, long received, int intervalMs)
    {
        // Use the same deadline even when the worker and UI both missed the gap.
        if (value is not 101)
            RecordOpticFault($"수신값 {value}");
        else if (previous is { IsValid: true, Value: 101, UpdatedAt: { } last })
        {
            var gap = OpticAge(last, now).TotalMilliseconds;
            var staleMs = PollStaleMs(intervalMs);
            if (gap >= staleMs + OpticRecheckMs)
                RecordOpticFault($"수신 지연 (STALE) · 수신 간격 {gap:F0} ms");
            else if (gap > staleMs)
            {
                _opticDelayRevision++;
                _lastOpticFault = $"수신 지연 (STALE) · 수신 간격 {gap:F0} ms";
            }
        }
        _lastOpticReceive = received;
    }

    internal ST_OPTIC_AUTO_PERMIT ReadOpticAutoPermit()
    {
        lock (_pollLock)
        {
            var current = CurrentOpticRunAble();
            int? retryAge = null;
            // Only age-derived STALE can be retried. Explicit failures discard the stored value.
            if (current?.State == EN_MELSEC_CACHE_STATE.Stale && _opticRunAbleId is { } id
                && _cachedValues[id] is { IsValid: true, Value: 101, UpdatedAt: { } last }
                && _pollBlockById.TryGetValue(id, out var block)
                && _acceptRequests && !IsPaused && ThreadState == Drilling.Common.Threading.EN_CTRL_THREAD_STATE.Running
                && _interfaceManager.IsConnect(EN_EQP_MODULE.Melsec, OpticDeviceNo))
            {
                var now = DateTimeOffset.UtcNow;
                var age = OpticAge(last, now).TotalMilliseconds;
                if (age < PollStaleMs(block.IntervalMs) + OpticRecheckMs)
                {
                    retryAge = (int)age;
                    if (PollDue(block, now)) RequestPollingBlock(block);
                }
            }
            return new(current is { IsValid: true, Value: 101 }, _opticFaultRevision, _opticDelayRevision, retryAge);
        }
    }

    internal ST_MELSEC_CACHED_VALUE? GetOpticRunAble()
    {
        lock (_pollLock)
            return CurrentOpticRunAble();
    }

    private ST_MELSEC_CACHED_VALUE? CurrentOpticRunAble() =>
        _opticRunAbleId is not null && _cachedValues.TryGetValue(_opticRunAbleId, out var runAble)
            ? WithCacheFreshness(_opticRunAbleId, runAble, DateTimeOffset.UtcNow) : null;

    private ST_MELSEC_CACHED_VALUE WithCacheFreshness(string id, ST_MELSEC_CACHED_VALUE sample, DateTimeOffset now)
    {
        var current = WithPollingFreshness(id, sample, now);
        if (!current.IsValid || !_opticRunAbleIds.Contains(id))
            return current;

        // @보호 [MELSEC] OPTIC 표시 - Main과 MELSEC DATA가 동일한 검증을 통과한 W400A만 사용한다.
        if (id != _opticRunAbleId)
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Error, ErrorMessage = "W400A OPTIC 맵 확인 필요" };
        if (!_acceptRequests || ThreadState != Drilling.Common.Threading.EN_CTRL_THREAD_STATE.Running)
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Offline, ErrorMessage = "MELSEC 폴링 정지" };
        if (!_interfaceManager.IsConnect(EN_EQP_MODULE.Melsec, OpticDeviceNo))
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Offline, ErrorMessage = "MELSEC 연결 끊김" };
        // W4000은 조회용 입력이다. 운전 허가는 W400A만 사용한다.
        return current.Value is 0 or 101 ? current : current with
        {
            Value = null, State = EN_MELSEC_CACHE_STATE.Error, ErrorMessage = "W400A EQ RUN ABLE 값 오류 (0/101)"
        };
    }
}
