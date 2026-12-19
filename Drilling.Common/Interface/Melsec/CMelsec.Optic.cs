namespace Drilling.Common.Interface;

public sealed partial class CMelsec
{
    private const int OpticDeviceNo = 0;
    private readonly COpticAliveMonitor _opticAlive = new();
    private readonly HashSet<string> _opticRunAbleIds = new(StringComparer.OrdinalIgnoreCase);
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
                  PollMs: > 0 and < COpticAliveMonitor.ToggleIntervalMs })
                return null;

            // @통신 [MELSEC] 배율 검증 - W4000은 0/10000을 0/1로 환산하고 W400A는 DWORD 원시값 0/101을 유지한다.
            var row = rows[0].Data;
            var valid = rows[0].Address.Number == 0x4000
                ? row is { DataType: EN_MELSEC_DATA_TYPE.DWord or EN_MELSEC_DATA_TYPE.Double, ReadScale: 0.0001 }
                : row is { DataType: EN_MELSEC_DATA_TYPE.DWord, ReadScale: 1, WriteScale: 1 };
            return valid ? NormalizeId(row.Id) : null;
        }

        _opticAlive.Reset();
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
        if (deviceNo == OpticDeviceNo)
            lock (_pollLock)
                _opticAlive.Reset();
    }

    internal ST_MELSEC_CACHED_VALUE? GetOpticRunAble()
    {
        lock (_pollLock)
            return _opticRunAbleId is not null && _cachedValues.TryGetValue(_opticRunAbleId, out var runAble)
                ? WithCacheFreshness(_opticRunAbleId, runAble, DateTimeOffset.UtcNow) : null;
    }

    private ST_MELSEC_CACHED_VALUE WithCacheFreshness(string id, ST_MELSEC_CACHED_VALUE sample, DateTimeOffset now)
    {
        var current = WithPollingFreshness(id, sample, now);
        if (!current.IsValid || !_opticRunAbleIds.Contains(id))
            return current;

        // @보호 [MELSEC] OPTIC 표시 - Main과 MELSEC DATA가 동일한 검증을 통과한 W400A만 사용한다.
        if (id != _opticRunAbleId || _opticAliveId is null || !_cachedValues.TryGetValue(_opticAliveId, out var alive))
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Error, ErrorMessage = "W4000 / W400A OPTIC 맵 확인 필요" };
        if (!_acceptRequests || ThreadState != Drilling.Common.Threading.EN_CTRL_THREAD_STATE.Running)
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Offline, ErrorMessage = "MELSEC 폴링 정지" };
        if (!_interfaceManager.IsConnect(EN_EQP_MODULE.Melsec, OpticDeviceNo))
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Offline, ErrorMessage = "MELSEC 연결 끊김" };
        alive = WithPollingFreshness(_opticAliveId, alive, now);
        if (!alive.IsValid)
            return current with { Value = null, State = alive.State, ErrorMessage = "W4000 ALIVE " + alive.ErrorMessage };
        if (alive.Value is not (0d or 1d))
            return current with { Value = null, State = EN_MELSEC_CACHE_STATE.Error, ErrorMessage = "W4000 ALIVE 값 오류 (0/1)" };
        var reason = _opticAlive.GetInvalidReason(current.Value, current.ReadCycleNo, Environment.TickCount64);
        return reason is null ? current : current with { Value = null, State = EN_MELSEC_CACHE_STATE.Stale, ErrorMessage = reason };
    }
}
