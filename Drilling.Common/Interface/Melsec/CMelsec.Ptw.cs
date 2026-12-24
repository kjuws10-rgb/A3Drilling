using System.Diagnostics;

namespace Drilling.Common.Interface;

// 각 값으로 바뀐 마지막 순번을 남긴다. Stage가 3초 뒤 0으로 복귀해도 직전 OK/NG를 구별한다.
public readonly record struct ST_PTW_INPUT(int? Value, string State,
    long Zero = 0, long Ok = 0, long Ng = 0, long Invalid = 0, long Sequence = 0);

public readonly record struct ST_PTW_SNAPSHOT(long Sequence, ST_PTW_INPUT Exist,
    ST_PTW_INPUT SequenceComplete, ST_PTW_INPUT Exchange, ST_PTW_INPUT Flatness,
    ST_PTW_INPUT ManualCount, ST_PTW_INPUT Request, ST_PTW_INPUT ManualRequest = default);

public sealed partial class CMelsec
{
    public const string StageProtectWindowExistId = "PTW_EXIST_FLAG";
    public const string StageProtectWindowExchangeId = "PTW_EXCHANGE_COMPLETE";
    public const string StageProtectWindowFlatnessId = "PTW_EXCHANGE_FLATNESS_COMPLETE";
    public const string StageProtectWindowManualCountId = "PTW_PROCESS_MANUAL_COUNT_COMPLETE";
    private const string PtwRequestId = "PROCESS_SEQUENCE_TPD_PTW_EXCHANGE_FLAG";
    private const string PtwManualRequestId = "PTW_PROCESS_MANUAL_COUNT";

    private sealed class PtwSignal(PollItem item, long revision)
    {
        public PollItem Item { get; } = item;
        public ST_PTW_INPUT Reading = new(null, "PENDING", Invalid: revision, Sequence: revision);
        public long Received;
        public long SimulationPulse;
        public bool? Simulation;
    }

    // _pollLock 안에서만 접근한다. 이전 맵 또는 다른 통신 세션의 OK는 재사용하지 않는다.
    private readonly Dictionary<string, PtwSignal> _ptw = new(StringComparer.OrdinalIgnoreCase);
    private long _ptwRevision;
    private long _ptwMapRevision;

    public static bool IsPtwResult(string id) => NormalizeId(id) is
        StageProtectWindowExchangeId or StageProtectWindowFlatnessId or StageProtectWindowManualCountId;

    private static bool IsPtwSignal(ST_MELSEC_MAP_DATA row)
    {
        if (!row.Use || row.DeviceNo != 0 || row.DataType != EN_MELSEC_DATA_TYPE.DWord ||
            row.Length != 2 || row.ReadScale != 0.0001 || row.WriteScale != 10000) return false;
        var id = NormalizeId(row.Id);
        var output = id is PtwRequestId or PtwManualRequestId;
        if (row.Direction != (output ? EN_MELSEC_DIRECTION.Out : EN_MELSEC_DIRECTION.In)
            || row.Access != (output ? EN_MELSEC_ACCESS.ReadWrite : EN_MELSEC_ACCESS.Read)) return false;
        var address = row.Address.Trim().ToUpperInvariant();
        return id switch
        {
            StageProtectWindowExistId => address == "WF140",
            StageProtectWindowCompleteId => address == "WF150",
            StageProtectWindowExchangeId => address == "WF152",
            StageProtectWindowFlatnessId => address == "WF154",
            StageProtectWindowManualCountId => address == "WF156",
            PtwRequestId => address == "W804E",
            // 주소가 확정된 현장 맵만 사용한다. 임의의 예비 주소를 배정하지 않는다.
            PtwManualRequestId => address.StartsWith('W') && ParseAddress(address).BitIndex is null,
            _ => false
        };
    }

    private void BindPtwInputs(List<PollItem> items, IReadOnlyList<ST_MELSEC_MAP_DATA> map)
    {
        _ptw.Clear();
        _ptwMapRevision = ++_ptwRevision;
        foreach (var item in items)
        {
            if (!IsPtwSignal(item.Data)) continue;
            if (map.Any(other => !ReferenceEquals(other, item.Data)
                && other.Address.TrimStart().StartsWith("W", StringComparison.OrdinalIgnoreCase)
                && OverlapsWords(item.Data, other))) continue;
            _ptw.Add(NormalizeId(item.Data.Id), new(item, _ptwMapRevision));
        }
    }

    private void InvalidatePtw(PtwSignal signal, string state, bool ownWrite = false)
    {
        if (signal.Reading.State == state && signal.Reading.Value is null) return;
        var revision = ++_ptwRevision;
        signal.Reading = signal.Reading with { Value = null, State = state, Sequence = revision,
            Invalid = ownWrite ? signal.Reading.Invalid : revision };
        NotifyStageChange();
    }

    private void CheckPtwContinuity(PtwSignal signal, long now, bool simulation)
    {
        if (signal.Simulation is { } mode && mode != simulation)
            InvalidatePtw(signal, "OFFLINE");
        else if (signal.Reading.Value is not null &&
                 Stopwatch.GetElapsedTime(signal.Received, now).TotalMilliseconds > PollStaleMs(signal.Item.IntervalMs))
            InvalidatePtw(signal, "STALE");
    }

    private bool ObservePtwRead(string id, ushort[] block, int start, long received, bool simulation)
    {
        if (!_ptw.TryGetValue(id, out var signal)) return true;
        CheckPtwContinuity(signal, received, simulation);
        signal.Simulation = simulation;
        signal.Received = received;
        // 읽은 2 Word 전체를 검사한다. 배율 적용 후 반올림하면 9999도 1로 오인할 수 있다.
        var offset = signal.Item.Address.Number - start;
        int raw = block[offset] | (block[offset + 1] << 16);
        if (raw is not (0 or 10000) && !(raw == 20000 && IsPtwResult(id)))
        {
            InvalidatePtw(signal, "INVALID");
            return false;
        }
        var value = raw / 10000;
        var reading = signal.Reading;
        var revision = ++_ptwRevision;
        if (value != reading.Value)
        {
            reading = value switch
            {
                0 => reading with { Zero = revision },
                1 => reading with { Ok = revision },
                _ => reading with { Ng = revision }
            };
            NotifyStageChange();
        }
        signal.Reading = reading with { Value = value, State = "OK", Sequence = revision };
        return true;
    }

    public ST_PTW_SNAPSHOT GetPtwSnapshot()
    {
        lock (_pollLock)
        {
            var available = _acceptRequests && !IsPaused && ThreadState == Drilling.Common.Threading.EN_CTRL_THREAD_STATE.Running
                && _interfaceManager.IsConnect(EN_EQP_MODULE.Melsec, 0);
            var simulation = _interfaceManager.IsSimul(EN_EQP_MODULE.Melsec, 0);
            var now = Stopwatch.GetTimestamp();
            foreach (var signal in _ptw.Values)
            {
                if (!available) InvalidatePtw(signal, "OFFLINE");
                else CheckPtwContinuity(signal, now, simulation);
            }
            ST_PTW_INPUT Read(string id) => _ptw.TryGetValue(id, out var signal)
                ? signal.Reading : new(null, "MAP", Invalid: _ptwMapRevision, Sequence: _ptwMapRevision);
            return new(_ptwRevision, Read(StageProtectWindowExistId), Read(StageProtectWindowCompleteId),
                Read(StageProtectWindowExchangeId), Read(StageProtectWindowFlatnessId),
                Read(StageProtectWindowManualCountId), Read(PtwRequestId), Read(PtwManualRequestId));
        }
    }

    private static void GuardPtwManualOutput(ST_MELSEC_MAP_DATA row, bool off)
    {
        if (row.Id.Equals(PtwManualRequestId, StringComparison.OrdinalIgnoreCase) && !off)
            throw new InvalidOperationException("보호윈도우 수동 카운트 ON은 전용 버튼을 사용하세요.");
    }

    private sealed record PtwManualWrite(ST_MELSEC_MAP_DATA Route, long? StartAfter);

    internal void WritePtwManualCount(ST_MELSEC_MAP_DATA route, long? startAfter, CancellationToken token) =>
        ExecuteThreadRequest(new(_requestCompletionSync, EN_MELSEC_THREAD_COMMAND.WritePtwManualCount, PtwManualRequestId,
            new PtwManualWrite(route, startAfter), token));

    // 송신 직전에 통신 소유 스레드에서 맵과 이전 응답을 다시 확인한다.
    // 갱신된 맵의 다른 주소에 요청/취소를 쓰거나 큐 대기 중의 이전 응답을 인계하지 않는다.
    private void WritePtwManualCountCore(PtwManualWrite command, CancellationToken token)
    {
        var row = PrepareWrite(PtwManualRequestId, EN_MELSEC_DATA_TYPE.DWord, token);
        var s = GetPtwSnapshot();
        if (row != command.Route || s.ManualRequest.State == "MAP" || !IsPtwSignal(row))
            throw new InvalidOperationException("보호윈도우 수동 카운트 요청 주소 변경 또는 등록 오류");
        if (command.StartAfter is { } start &&
            (s.ManualRequest.Value != 0 || s.ManualRequest.Invalid > start || s.ManualRequest.Ok > start ||
             s.ManualCount.Value != 0 || s.ManualCount.Invalid > start || s.ManualCount.Ok > start || s.ManualCount.Ng > start ||
             s.Exist.Value != 1 || s.Exist.Zero > start || s.Exist.Invalid > start || s.Request.Value != 0 || s.Request.Ok > start))
            throw new InvalidOperationException("보호윈도우 수동 카운트 송신 전 상태 변경");
        var raw = command.StartAfter.HasValue ? EncodeIntegerValue(row, row.WriteScale) : 0;
        WriteWords(row, ParseAddress(row.Address), Int32ToWords(raw, 2), token);
    }

    // SIM에서만 Stage의 자동 복귀를 흉내낸다. 수동 Count 타이머는 SIM에서 3초를 사용한다.
    private void ResetSimulatedPtwResults(bool exchangeStart)
    {
        foreach (var pair in _ptw)
        {
            var signal = pair.Value;
            if (signal.SimulationPulse == 0 || (exchangeStart
                ? pair.Key == StageProtectWindowManualCountId
                : Stopwatch.GetElapsedTime(signal.SimulationPulse).TotalSeconds < 3)) continue;
            signal.SimulationPulse = 0;
            WriteSimulationValue(signal.Item.Data, 0);
        }
    }
}
