using System.Runtime.InteropServices;
using Drilling.Common.Interface;

// @시뮬 [MELSEC] 검증 - 가짜 API 외에 Native DLL을 요청하는 경로가 있으면 즉시 실패한다.
NativeLibrary.SetDllImportResolver(typeof(CMelsec).Assembly, (_, _, _) => throw new DllNotFoundException("Native access forbidden"));
await MonitorGroupTests.Run();
await HandshakeTests.Run();
await ProcessAliveTests.Run();

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// @시뮬 [MELSEC] 경계 검증 - DWORD 원시값과 기존 배율 환산값을 실제 캐시의 자료형으로 각각 검증한다.
foreach (var (initial, opposite) in new (object, object)[] { (0, 1), (1, 0), (0d, 1d), (1d, 0d) })
{
    var monitor = new COpticAliveMonitor();
    void Hold(object level, long start)
    {
        for (int offset = 0; offset < 10000; offset += 200)
        {
            monitor.Observe(level, start + offset);
            Check(!monitor.IsTimedOut(start + offset), "Early timeout");
        }
        monitor.Observe(level, start + 9999);
        Check(!monitor.IsTimedOut(start + 9999), "No alarm at 9,999 ms");
        Check(!monitor.IsTimedOut(start + 10000), "Clock alone cannot extend the last reading");
        monitor.Observe(level, start + 10000);
        Check(monitor.IsTimedOut(start + 10000), "Alarm at 10,000 ms");
        monitor.Observe(level, start + 10200);
        Check(monitor.IsTimedOut(start + 10200), "Alarm persists");
    }

    Hold(initial, 0);
    monitor.Reset();
    Check(!monitor.IsTimedOut(11000), "Reset cancels live timeout");
    for (int ms = 11000; ms < 21000; ms += 200) monitor.Observe(initial, ms);
    Hold(opposite, 20999);
    monitor.Observe(initial, 31500);
    Check(!monitor.IsTimedOut(31500), "Recovered");
    Hold(initial, 41500); // A gap in reads does not count as a frozen level.
    monitor.Observe(0.0001d, 51800);
    Check(!monitor.IsTimedOut(51800), "Malformed W4000 resets timer");
}
Console.WriteLine("PASS: independent W4000 9999/10000 ms, timer reset, polling gap and recovery");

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
Wait(() => plc.ReadOpticAutoPermit().Able, "Fresh W400A 101 permits AUTO before any W4000 edge");
var permit = plc.ReadOpticAutoPermit();
Pulse(10000);
Pulse(777);
Pulse(0);
Check(plc.ReadOpticAutoPermit() == permit, "W4000 edges or malformed level changed the W400A revision");
api.RunAble = 0;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 0 }, "W400A Run Unable");
Check(!plc.ReadOpticAutoPermit().Able, "Zero must deny AUTO");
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
Check(!Qualified(), "Direct unlogged device read failure invalidates prior W400A");
Wait(() => plc.GetOpticRunAble()?.State == EN_MELSEC_CACHE_STATE.Error, "Read failure");
Check(!plc.GetCachedSnapshot()[runAble.Id].IsValid, "Do not publish old W400A");
api.Fault = false;
plc.Open();
Pulse(0);
Wait(() => plc.ReadOpticAutoPermit().Able, "New W400A after reconnect without Alive edges");
plc.ReloadMap([alive, runAble with { Id = "EQ_RUN_ABLE" }]);
Wait(() => plc.ReadOpticAutoPermit().Able, "Alias by address");
plc.ReloadMap([runAble]);
Wait(() => plc.ReadOpticAutoPermit().Able, "W400A is independent of missing W4000 map");
api.RunAble = 0;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 0 }, "W400A zero with no W4000 map");
Check(!plc.ReadOpticAutoPermit().Able, "Run Unable without Alive map");
api.RunAble = 101;
alive = alive with { ReadScale = 1, WriteScale = 1 };
plc.ReloadMap([alive, runAble]);
Pulse(0);
Pulse(1);
Pulse(0);
Wait(Qualified, "Raw DWORD 0/1");
Check(!plc.HasOpticAliveAlarm && !plc.ConsumeOpticAliveAlarm(), "No false alarm after startup, link failure or map reload");
var running = plc.ReadOpticAutoPermit();
Check(running.Able, "W400A expected before alarm");
Wait(() => plc.HasOpticAliveAlarm, "W4000 frozen independently of W400A", 16000);
Check(plc.GetCachedSnapshot()[runAble.Id] is { IsValid: true, Value: 101 } && plc.ReadOpticAutoPermit() == running,
    "Frozen W4000 must not mask W400A or latch an AUTO fault");
api.RunAble = 0;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 0 }, "W400A loss while W4000 is frozen");
Check(!plc.ReadOpticAutoPermit().Able && plc.HasOpticAliveAlarm, "Independent Run Unable and Alive alarm");
api.RunAble = 101;
Wait(() => plc.ReadOpticAutoPermit().Able, "101 alone recovers the permit");
Check(plc.ReadOpticAutoPermit().FaultRevision != running.FaultRevision, "Real W400A loss is still latched");
Pulse(1);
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
Console.WriteLine("PASS: fake API with real polling, W400A raw 0/101 independent of absent, malformed or frozen W4000, separate 10 s ALIVE alarm, failures, reopen and map changes");
