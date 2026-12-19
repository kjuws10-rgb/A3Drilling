using System.Runtime.InteropServices;
using Drilling.Common.Interface;

// @시뮬 [MELSEC] 검증 - 가짜 API 외에 Native DLL을 요청하는 경로가 있으면 즉시 실패한다.
NativeLibrary.SetDllImportResolver(typeof(CMelsec).Assembly, (_, _, _) => throw new DllNotFoundException("Native access forbidden"));

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

foreach (var initial in new[] { 0d, 1d })
{
    var monitor = new COpticAliveMonitor();
    bool Valid(long ms, long cycle = 20) => monitor.GetInvalidReason(101, cycle, ms) is null;
    Check(!Valid(0), "Missing heartbeat");
    monitor.Observe(initial, 1, 0);
    monitor.Observe(initial, 2, 200);
    Check(!Valid(200), "Static at startup");
    monitor.Observe(1 - initial, 3, 1000);
    Check(!Valid(1000), "One edge");
    monitor.Observe(initial, 4, 2000);
    Check(!Valid(2000, 3) && Valid(2000, 4), "Only W400A read after qualification");
    Check(monitor.GetInvalidReason(0, 4, 2000) is null, "Zero is a valid Run Unable indication");
    foreach (var invalid in new object?[] { null, -1, 1, 10000, 1010000, 101d })
        Check(monitor.GetInvalidReason(invalid, 4, 2000) is not null, "Require raw DWORD 0 or 101");
    for (int ms = 2200; ms <= 5000; ms += 200)
    {
        monitor.Observe(initial, ms / 200, ms);
        Check(Valid(ms, ms / 200) == (ms < 5000), "Three-second timeout with repeated fresh samples");
    }
    monitor.Observe(1 - initial, 26, 5200);
    monitor.Observe(initial, 27, 6200);
    Check(!Valid(6200, 28), "No pre-timeout edge reuse");
    monitor.Observe(1 - initial, 28, 7200);
    Check(Valid(7200, 29), "Recovered");
    Check(!Valid(8201, 29), "Lost polling");
    monitor.Observe(initial, 30, 8201);
    Check(!Valid(8201, 31), "No pre-gap edge reuse");
    monitor.Observe(1 - initial, 32, 9201);
    monitor.Observe(initial, 33, 10201);
    Check(Valid(10201, 34), "Recovered after polling gap");
    monitor.Observe(0.0001d, 35, 10401);
    Check(!Valid(10401, 36), "Malformed W4000");
}
Console.WriteLine("PASS: startup, both directions, Run Able cycle, timeout, polling gap, recovery, malformed values");

static ST_MELSEC_MAP_DATA Row(string id, string address) => new(id, true, "OPTIC", id, 0, address,
    EN_MELSEC_DATA_TYPE.DWord, EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 0.0001, 10000, 2, 200, "");
var alive = Row("OPTIC_ALIVE", "W4000");
var runAble = Row("OPTIC_EQ_RUN_ABLE", "W400A") with { ReadScale = 1, WriteScale = 1 };
var api = new MemoryApi { RunAble = 101 };
var devices = new CInterfaceManager();
using var plc = new CMelsec(devices, map: [alive, runAble], melsecNetApi: api);
bool Qualified() => plc.GetOpticRunAble() is { IsValid: true };
void Wait(Func<bool> success, string message) => Check(SpinWait.SpinUntil(success, 4000), message + " " + plc.GetOpticRunAble());
void Pulse(short raw)
{
    api.Alive = raw;
    Wait(() => plc.GetCachedValue(alive.Id) is { IsValid: true, Value: double level } && level == raw * 0.0001, "Read W4000");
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
api.RunAble = 0;
Wait(() => plc.GetOpticRunAble() is { IsValid: true, Value: 0 }, "W400A Run Unable");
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
foreach (var wrong in new[] { runAble with { Address = "W4008" }, runAble with { DeviceNo = 1 }, runAble with { Length = 1 },
    runAble with { Direction = EN_MELSEC_DIRECTION.Out }, runAble with { ReadScale = 0.0001 }, runAble with { WriteScale = 10000 },
    runAble with { PollMs = 1000 }, runAble with { DataType = EN_MELSEC_DATA_TYPE.Double } })
{
    plc.ReloadMap([alive, wrong]);
    Check(plc.GetOpticRunAble() is null, "Reject incompatible W400A map");
}
plc.DeInitialize();
Check(!Qualified(), "Stopped");
Console.WriteLine("PASS: real polling code with a fake API, W4000 scaled 0/10000, W400A raw 0/101, failures, reopen and map changes");
