using System.Runtime.InteropServices;
using Drilling.Common.Interface;

// @시뮬 [MELSEC] 검증 - 가짜 API 외에 Native DLL을 요청하는 경로가 있으면 즉시 실패한다.
NativeLibrary.SetDllImportResolver(typeof(CMelsec).Assembly, (_, _, _) => throw new DllNotFoundException("Native access forbidden"));
await ShutdownTests.Run();
await MonitorGroupTests.Run();
await HandshakeTests.Run();
await ProcessAliveTests.Run();

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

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
var running = plc.ReadOpticAutoPermit();
Check(running.Able, "W400A expected before holding W4000");
// @시뮬 [MELSEC] W4000이 10초를 넘어 고정돼도 표시용 수신은 계속하고 AUTO 판정은 W400A만 따른다.
var heldFrom = plc.GetCachedValue(alive.Id)!.UpdatedAt!.Value;
Wait(() => plc.GetCachedValue(alive.Id) is { IsValid: true, Value: 0, UpdatedAt: { } now } &&
    now - heldFrom > TimeSpan.FromSeconds(10), "Fresh W4000 sample after 10 s at zero", 16000);
Check(plc.GetCachedSnapshot()[runAble.Id] is { IsValid: true, Value: 101 } && plc.ReadOpticAutoPermit() == running,
    "Frozen W4000 must not mask W400A or latch an AUTO fault");
api.RunAble = 0;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 0 }, "W400A loss while W4000 is frozen");
Check(!plc.ReadOpticAutoPermit().Able, "W400A zero must still deny AUTO while W4000 is frozen");
api.RunAble = 101;
Wait(() => plc.ReadOpticAutoPermit().Able, "101 alone recovers the permit");
Check(plc.ReadOpticAutoPermit().FaultRevision != running.FaultRevision, "Real W400A loss is still latched");
Pulse(1);
plc.ReloadMap([alive]);
Pulse(1);
Check(plc.GetOpticRunAble() is null && !plc.ReadOpticAutoPermit().Able, "W4000 alone cannot grant AUTO");
Pulse(0);
foreach (var wrong in new[] { runAble with { Address = "W4008" }, runAble with { DeviceNo = 1 }, runAble with { Length = 1 },
    runAble with { Direction = EN_MELSEC_DIRECTION.Out }, runAble with { ReadScale = 0.0001 }, runAble with { WriteScale = 10000 },
    runAble with { PollMs = 1000 }, runAble with { DataType = EN_MELSEC_DATA_TYPE.Double } })
{
    plc.ReloadMap([alive, wrong]);
    Check(plc.GetOpticRunAble() is null, "Reject incompatible W400A map");
}
plc.DeInitialize();
Check(!Qualified(), "Stopped");
Console.WriteLine("PASS: fake API with real polling, W400A raw 0/101 independent of absent, malformed or frozen W4000 (>10 s), failures, reopen and map changes");
