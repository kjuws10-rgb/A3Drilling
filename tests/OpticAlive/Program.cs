using System.Runtime.InteropServices;
using Drilling.Common.Interface;

// @시뮬 [MELSEC] 검증 - 가짜 API 외에 Native DLL을 요청하는 경로가 있으면 즉시 실패한다.
NativeLibrary.SetDllImportResolver(typeof(CMelsec).Assembly, (_, _, _) => throw new DllNotFoundException("Native access forbidden"));
await MonitorGroupTests.Run();
await ProcessAliveTests.Run();

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// @시뮬 [MELSEC] 경계 검증 - DWORD 원시값과 기존 배율 환산값을 실제 캐시의 자료형으로 각각 검증한다.
foreach (var (initial, opposite) in new (object, object)[] { (0, 1), (1, 0), (0d, 1d), (1d, 0d) })
{
    var monitor = new COpticAliveMonitor();
    long cycle = 0;
    void Sample(object level, long ms) => monitor.Observe(level, ++cycle, ms);
    string? Reason(long ms) => monitor.GetInvalidReason(101, cycle, ms);
    void Hold(object level, long start, bool qualified)
    {
        Sample(level, start);
        for (int offset = 200; offset < 10000; offset += 200)
        {
            Sample(level, start + offset);
            var reason = Reason(start + offset);
            Check(reason != COpticAliveMonitor.AlarmReason && (reason is null) == qualified, "Early timeout");
        }
        Sample(level, start + 9999);
        var last = Reason(start + 9999);
        Check(last != COpticAliveMonitor.AlarmReason && (last is null) == qualified, "No alarm at 9,999 ms");
        Check(!monitor.IsTimedOut(start + 10000), "Clock alone cannot extend the last reading");
        Sample(level, start + 10000);
        Check(monitor.IsTimedOut(start + 10000) && Reason(start + 10000) == COpticAliveMonitor.AlarmReason, "Alarm at 10,000 ms");
        Sample(level, start + 10200);
        Check(monitor.GetInvalidReason(0, cycle, start + 10200) == COpticAliveMonitor.AlarmReason, "Run Unable cannot mask ALIVE alarm");
    }

    Check(Reason(0) is not null, "Missing heartbeat");
    Hold(initial, 0, false);
    monitor.Reset();
    Check(!monitor.IsTimedOut(11000), "Reset cancels live timeout");
    Sample(initial, 11000);
    Sample(opposite, 12000);
    Check(Reason(12000) is not null, "One edge");
    Sample(initial, 13000);
    Check(monitor.GetInvalidReason(101, cycle - 1, 13000) is not null && Reason(13000) is null, "Only W400A read after qualification");
    Check(monitor.GetInvalidReason(0, cycle, 13000) is null, "Zero is a valid Run Unable indication");
    foreach (var invalid in new object?[] { null, -1, 1, 10000, 1010000, 101d })
        Check(monitor.GetInvalidReason(invalid, cycle, 13000) is not null, "Require raw DWORD 0 or 101");
    for (int ms = 13200; ms < 23000; ms += 200) Sample(initial, ms);
    Hold(opposite, 22999, true); // Changing just before 10 s restarts the full timer.
    Sample(initial, 33500);
    Sample(opposite, 34500);
    Check(Reason(34500) is { } waiting && waiting != COpticAliveMonitor.AlarmReason, "No pre-timeout edge reuse");
    Sample(initial, 35500);
    Check(Reason(35500) is null, "Recovered");
    Check(Reason(36501) is not null, "Lost polling");
    Check(Reason(45500) is { } lost && lost != COpticAliveMonitor.AlarmReason, "Missing samples are not a frozen signal");
    Sample(opposite, 45500);
    Check(Reason(45500) is not null, "No pre-gap edge reuse");
    Sample(initial, 46500);
    Sample(opposite, 47500);
    Check(Reason(47500) is null, "Recovered after polling gap");
    Sample(0.0001d, 47700);
    Check(Reason(47700) is not null, "Malformed W4000");
}
Console.WriteLine("PASS: W4000 OFF/ON at startup and after qualification, 9999/10000 ms, timer reset, polling gap, recovery");

static ST_MELSEC_MAP_DATA Row(string id, string address) => new(id, true, "OPTIC", id, 0, address,
    EN_MELSEC_DATA_TYPE.DWord, EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 0.0001, 10000, 2, 200, "");
var alive = Row("OPTIC_ALIVE", "W4000");
var runAble = Row("OPTIC_EQ_RUN_ABLE", "W400A") with { ReadScale = 1, WriteScale = 1 };
var api = new MemoryApi { RunAble = 101 };
var devices = new CInterfaceManager();
using var plc = new CMelsec(devices, map: [alive, runAble], melsecNetApi: api);
bool Qualified() => plc.GetOpticRunAble() is { IsValid: true };
void Wait(Func<bool> success, string message, int timeoutMs = 6000) =>
    Check(SpinWait.SpinUntil(success, timeoutMs), message + " " + plc.GetOpticRunAble());
void Pulse(short raw)
{
    api.Alive = raw;
    object expected = alive.ReadScale == 1 ? (object)(int)raw : raw * alive.ReadScale;
    Wait(() => plc.GetCachedValue(alive.Id) is { IsValid: true } sample && Equals(sample.Value, expected), "Read W4000");
}

Check(!Qualified(), "Not running");
plc.Initialize();
plc.Open();
Pulse(0);
Check(!Qualified(), "Static zero");
Pulse(10000);
Check(!Qualified(), "One change only");
Pulse(0);
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 101 }, "W400A Run Able");
var permit = plc.ReadOpticAutoPermit();
Check(permit.Able, "Qualified AUTO permit");
api.RunAble = 0;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 0 }, "W400A Run Unable");
api.RunAble = 101;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 101 }, "W400A recovered between AUTO checks");
var restoredPermit = plc.ReadOpticAutoPermit();
Check(restoredPermit.Able && restoredPermit.FaultRevision != permit.FaultRevision, "Remember transient W400A drop");
foreach (var invalid in new[] { 1, 1010000, 65536 + 101 })
{
    var before = plc.GetOpticRunAble()!.ReadCycleNo;
    api.RunAble = invalid;
    Wait(() => plc.GetOpticRunAble() is { IsValid: false, Value: null } sample &&
        sample.ReadCycleNo > before && sample.ErrorMessage.Contains("0/101"), "Reject unexpected W400A raw value");
}
api.RunAble = 101;
Wait(() => plc.GetCachedSnapshot()[runAble.Id] is { IsValid: true, Value: 101 }, "Run Able restored");
devices.Online = false;
Check(plc.GetOpticRunAble()?.State == EN_MELSEC_CACHE_STATE.Offline, "Offline interface");
devices.Online = true;
api.Fault = true;
try
{
    plc.ReadWordNoLog(alive.Id);
    throw new InvalidOperationException("Direct read fault expected");
}
catch (IOException) { }
Check(!Qualified(), "Direct unlogged read failure invalidates ALIVE");
Wait(() => plc.GetOpticRunAble()?.State == EN_MELSEC_CACHE_STATE.Error, "Read failure");
Check(!plc.GetCachedSnapshot()[runAble.Id].IsValid, "Do not publish old W400A");
api.Fault = false;
plc.Open();
Pulse(0);
Pulse(10000);
Check(!Qualified(), "Reconnect requires both edges");
Pulse(0);
Wait(Qualified, "Recovered");
plc.ReloadMap([alive, runAble with { Id = "EQ_RUN_ABLE" }]);
Check(!Qualified(), "No old qualification after map reload");
Pulse(0);
Pulse(10000);
Pulse(0);
Wait(Qualified, "Alias by address");
alive = alive with { ReadScale = 1, WriteScale = 1 };
plc.ReloadMap([alive, runAble]);
Pulse(0);
Pulse(1);
Pulse(0);
Wait(Qualified, "Raw DWORD 0/1");
Check(!plc.HasOpticAliveAlarm && !plc.ConsumeOpticAliveAlarm(), "No false alarm after startup, link failure or map reload");
Wait(() => plc.GetOpticRunAble() is { IsValid: false, Value: null } sample && sample.ErrorMessage == COpticAliveMonitor.AlarmReason,
    "Repeated fresh W4000=0 must suppress W400A=101", 16000);
Wait(() => plc.HasOpticAliveAlarm, "Alarm is visible even before the alarm worker consumes it");
Check(plc.GetCachedSnapshot()[runAble.Id].ErrorMessage == COpticAliveMonitor.AlarmReason, "Monitor and Main agree");
Pulse(1);
Pulse(0);
Check(!Qualified(), "Require fresh qualification after alarm");
Pulse(1);
Wait(Qualified, "Recovered from ALIVE alarm");
Check(!plc.HasOpticAliveAlarm, "Recovery clears the live alarm");
Check(plc.ConsumeOpticAliveAlarm() && !plc.ConsumeOpticAliveAlarm(), "A recovered alarm must reach a delayed alarm worker exactly once");
plc.ReloadMap([alive]);
Pulse(1);
Wait(() => plc.HasOpticAliveAlarm, "Frozen W4000=1 must raise ALIVE without a W400A map or screen", 16000);
Check(plc.GetOpticRunAble() is null && plc.ConsumeOpticAliveAlarm() && plc.ConsumeOpticAliveAlarm(), "Active alarm persists across worker checks");
var consumedAt = plc.GetCachedValue(alive.Id)!.ReadCycleNo;
Wait(() => plc.GetCachedValue(alive.Id) is { IsValid: true, Value: 1 } sample && sample.ReadCycleNo > consumedAt,
    "One more frozen sample after the alarm worker consumed this incident");
Pulse(0);
Check(!plc.HasOpticAliveAlarm && !plc.ConsumeOpticAliveAlarm(), "Recovered W4000 must not requeue the same incident");
foreach (var wrong in new[] { runAble with { Address = "W4008" }, runAble with { DeviceNo = 1 }, runAble with { Length = 1 },
    runAble with { Direction = EN_MELSEC_DIRECTION.Out }, runAble with { ReadScale = 0.0001 }, runAble with { WriteScale = 10000 },
    runAble with { PollMs = 1000 }, runAble with { DataType = EN_MELSEC_DATA_TYPE.Double } })
{
    plc.ReloadMap([alive, wrong]);
    Check(plc.GetOpticRunAble() is null, "Reject incompatible W400A map");
}
plc.DeInitialize();
Check(!Qualified(), "Stopped");
Console.WriteLine("PASS: fake API with real polling, W4000 raw 0/1 and scaled 0/10000, 10 s ALIVE alarm, W400A raw 0/101, failures, reopen and map changes");
