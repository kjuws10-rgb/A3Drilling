using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Interface;
using Drilling.File.JHMI;
using Drilling.UI.Popup;

internal static class PtwMapTests
{
    private const string Exist = "PTW_EXIST_FLAG";
    private const string Sequence = "PTW_EXCHANGE_SEQ_COMPLETE";
    private const string Exchange = "PTW_EXCHANGE_COMPLETE";
    private const string Flatness = "PTW_EXCHANGE_FLATNESS_COMPLETE";
    private const string Manual = "PTW_PROCESS_MANUAL_COUNT_COMPLETE";
    private const string Request = "PROCESS_SEQUENCE_TPD_PTW_EXCHANGE_FLAG";
    private const string ManualRequest = "PTW_PROCESS_MANUAL_COUNT";
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;

    public static async Task Run(string config)
    {
        Check(File.Exists(Path.Combine(config, "JHMI_MELSEC_MAP.csv")), "Config missing");
        var map = new CMelsecMapFile(config).LoadAll();
        ValidateMap(map);
        var temp = Directory.CreateTempSubdirectory("ptw-map-");
        try { ValidateMap(new CMelsecMapFile(temp.FullName).LoadAll()); }
        finally { temp.Delete(true); }

        var manager = CreateSimulation(map.Where(x => x.Group == "IF_PTW").ToArray());
        using var plc = manager.Melsec;
        async Task Set(string id, int value)
        {
            plc.SetStageProtectWindowSimulationValue(id, value);
            await plc.RefreshCachedValueAsync(id);
        }
        await Set(Exist, 1);
        await Set(Sequence, 0);
        await plc.RefreshCachedValueAsync(Request);
        var before = plc.GetPtwSnapshot();
        Check(before.Exist.Value == 1 && before.SequenceComplete.Value == 0 && before.ManualRequest.State == "MAP", "initial");
        await Set(Exist, 1);
        Check(plc.GetPtwSnapshot().Exist.Ok == before.Exist.Ok, "held value created another edge");
        await Set(Flatness, 2);
        var old = plc.GetPtwSnapshot();
        Check(old.Flatness.Value == 2 && old.Flatness.Ng > before.Sequence, "NG edge");
        plc.WriteWord(Request, 1);
        await plc.RefreshCachedValueAsync(Request);
        await plc.RefreshCachedValueAsync(Flatness);
        var active = plc.GetPtwSnapshot();
        Check(active.Request.Value == 1 && active.Request.Invalid == before.Request.Invalid &&
            active.Flatness.Value == 0 && active.Flatness.Ng == old.Flatness.Ng, "request/reset");
        await Set(Exchange, 1);
        await Set(Flatness, 1);
        await Set(Manual, 2);
        await Set(Sequence, 1);
        var pulses = plc.GetPtwSnapshot();
        Check(pulses.Exchange.Ok > active.Sequence && pulses.Flatness.Ok > active.Sequence
            && pulses.ManualCount.Ng > active.Sequence && pulses.SequenceComplete.Value == 1, "pulse ordering");
        await Task.Delay(3150);
        await plc.RefreshCachedValueAsync(Exchange);
        var reset = plc.GetPtwSnapshot();
        Check(reset.Exchange.Value == 0 && reset.Flatness.Value == 0 && reset.ManualCount.Value == 0
            && reset.SequenceComplete.Value == 1 && reset.Exchange.Ok == pulses.Exchange.Ok
            && reset.Flatness.Ok == pulses.Flatness.Ok && reset.ManualCount.Ng == pulses.ManualCount.Ng, "3s history");
        var panel = new Drilling.UI.Menu.Menus.CMainProtectWindowPanel();
        typeof(Drilling.UI.Menu.Menus.CMainProtectWindowPanel).GetMethod("RefreshPtw", Instance)!.Invoke(panel, [manager]);
        Check(panel.Presence.Text == "장착" && panel.Exchange.Text == "직전 OK" &&
            panel.Flatness.Text == "직전 OK" && panel.ManualCount.Text == "직전 NG" && !panel.CountAllowed, "PTW UI pulse history");
        plc.WriteWord(Request, 0);
        await plc.RefreshCachedValueAsync(Request);
        Check(plc.GetPtwSnapshot().Request.Zero > pulses.Sequence, "request OFF");

        manager.ProtectWindow.IsManual = () => true;
        await Reject(manager.ProtectWindow.RequestManualCountAsync(), "주소 미등록");
        await TestManualCount(manager, map);

        // Inject bad low/high words into SIM only. No vendor transport is reachable.
        var parse = typeof(CMelsec).GetMethod("ParseAddress", BindingFlags.Static | BindingFlags.NonPublic)!;
        var inject = typeof(CMelsec).GetMethod("WriteSimulationWords", Instance)!;
        foreach (var words in new ushort[][] { [9999, 0], [10000, 1], [20000, 0] })
        {
            var edge = plc.GetPtwSnapshot().Sequence;
            inject.Invoke(plc, [0, parse.Invoke(null, ["WF140"]), words]);
            try { await plc.RefreshCachedValueAsync(Exist); }
            catch (IOException) { }
            var invalid = plc.GetPtwSnapshot().Exist;
            Check(invalid.Value is null && invalid.Invalid > edge && invalid.State == "INVALID", "invalid raw accepted");
            await Set(Exist, 1);
            Check(plc.GetPtwSnapshot().Exist.Ok > invalid.Invalid, "recovery");
        }
        var last = plc.GetPtwSnapshot();
        plc.Pause();
        await Task.Delay(1200);
        plc.Resume();
        await plc.RefreshCachedValueAsync(Exist);
        Check(plc.GetPtwSnapshot().Exist.Invalid > last.Sequence, "missed receiving gap without a UI reader");

        var presence = map.Single(row => row.Id == Exist);
        foreach (var row in new[] { presence with { Address = "WF142" }, presence with { ReadScale = 1 },
            presence with { Length = 1, DataType = EN_MELSEC_DATA_TYPE.Word } })
        {
            plc.ReloadMap([row]);
            Check(plc.GetPtwSnapshot().Exist.State == "MAP", "invalid route");
        }
        plc.ReloadMap([presence, presence with { Id = "ALIAS", Address = "WF141" }]);
        Check(plc.GetPtwSnapshot().Exist.State == "MAP", "second word overlap");
        plc.ReloadMap([presence]);
        await plc.RefreshCachedValueAsync(Exist);
        Check(plc.GetPtwSnapshot().Exist.Invalid > last.Sequence, "reload reset epoch");
        Console.WriteLine("PASS PTW Config/default map, raw DWORD, SIM 3s pulses, readback, freshness, alias and reload");
    }

    private static async Task TestManualCount(CInterfaceManager manager, IReadOnlyList<ST_MELSEC_MAP_DATA> map)
    {
        // Test-only address in SIM memory. It is intentionally absent from the deployment map.
        var plc = manager.Melsec;
        var permit = manager.ProtectWindow;
        var rows = map.Where(row => row.Group == "IF_PTW").Select(row =>
            row.Id == ManualRequest ? row with { Use = true, Address = "W8FF0", PollMs = 50 } : row).ToArray();
        plc.ReloadMap(rows);
        foreach (var id in new[] { Request, Exist, Sequence, ManualRequest })
            await plc.RefreshCachedValueAsync(id);
        async Task Answer(int value)
        {
            plc.SetStageProtectWindowSimulationValue(Manual, value);
            await plc.RefreshCachedValueAsync(Manual);
        }
        async Task Ready()
        {
            for (int i = 0; i < 200; i++)
            {
                if (plc.GetPtwSnapshot().ManualRequest.Value == 1) return;
                await Task.Delay(10);
            }
            throw new InvalidOperationException("Manual count ON not observed");
        }
        void CheckOff() => Check(!permit.IsCounting && plc.GetPtwSnapshot().ManualRequest.Value == 0, "manual request left ON");

        await Reject(Task.Run(() => plc.WriteWord(ManualRequest, 1)), "전용 버튼");
        var queued = plc.QueueWriteWord(ManualRequest, 1);
        Check(plc.GetWriteResult(queued) == EN_MELSEC_WRITE_RESULT.InvalidParameter, "generic queued ON bypassed guard");
        CheckOff();
        permit.IsManual = () => false;
        await Reject(permit.RequestManualCountAsync(), "수동 모드");
        permit.IsManual = () => true;
        plc.SetStageProtectWindowSimulationValue(Exist, 0);
        await plc.RefreshCachedValueAsync(Exist);
        await Reject(permit.RequestManualCountAsync(), "WF140");
        plc.SetStageProtectWindowSimulationValue(Exist, 1);
        await plc.RefreshCachedValueAsync(Exist);
        await Answer(1);
        await Reject(permit.RequestManualCountAsync(), "대기(0)");
        CheckOff();
        await Answer(0);
        var ok = permit.RequestManualCountAsync();
        await Ready();
        Check(permit.IsCounting && permit.EmissionBlockReason is not null, "manual count should block emission");
        await Reject(permit.RequestManualCountAsync(), "수동 매수");
        await Answer(1);
        await ok;
        CheckOff();
        await Reject(permit.RequestManualCountAsync(), "대기(0)");
        await Answer(0);
        var ng = permit.RequestManualCountAsync();
        await Ready();
        await Answer(2);
        await Reject(ng, "NG");
        CheckOff();
        await Answer(0);
        using var cts = new CancellationTokenSource();
        var canceled = permit.RequestManualCountAsync(cts.Token);
        await Ready();
        cts.Cancel();
        try { await canceled; throw new InvalidOperationException("Expected manual cancellation"); }
        catch (OperationCanceledException) { }
        CheckOff();
        var expired = permit.RequestManualCountAsync();
        await Ready();
        var raised = plc.GetPtwSnapshot().ManualRequest.Ok;
        try { await expired; throw new InvalidOperationException("Expected manual timeout"); }
        catch (TimeoutException) { }
        CheckOff();
        Check(plc.GetPtwSnapshot().ManualRequest.Ok == raised, "manual request retried");
        Console.WriteLine("PASS PTW manual missing address, MANUAL, absence, stale result, concurrent, OK/NG, OFF, cancel and timeout");
    }

    private static async Task Reject(Task task, string contains)
    {
        try { await task; }
        catch (InvalidOperationException error) when (error.Message.Contains(contains)) { return; }
        throw new InvalidOperationException("Expected manual count rejection: " + contains);
    }

    private static void ValidateMap(IReadOnlyList<ST_MELSEC_MAP_DATA> map)
    {
        foreach (var (id, address) in new[] { (Exist, "WF140"), (Sequence, "WF150"), (Exchange, "WF152"),
            (Flatness, "WF154"), (Manual, "WF156") })
        {
            var row = map.Single(x => x.Id == id);
            Check(row.Address == address && row is { Use: true, DeviceNo: 0, DataType: EN_MELSEC_DATA_TYPE.DWord,
                Length: 2, Direction: EN_MELSEC_DIRECTION.In, Access: EN_MELSEC_ACCESS.Read,
                ReadScale: 0.0001, WriteScale: 10000, PollMs: 100 }, id);
            Check(!map.Any(other => other.Use && other.Id != id && other.Address.StartsWith('W')
                && CMelsec.OverlapsWords(row, other)), "address conflict " + id);
            Check(CMelsec.IsStageProtectWindowSimulationSignal(row), "missing simulation " + id);
            var sim = new CMelsecStageSimulationRow(row, _ => { });
            Check(sim.IsNumeric == (id is Exchange or Flatness or Manual), "UI input " + id);
        }
        Check(map.Single(row => row.Id == Request) is { Use: true, Address: "W804E", DeviceNo: 0,
            DataType: EN_MELSEC_DATA_TYPE.DWord, Length: 2, Direction: EN_MELSEC_DIRECTION.Out,
            Access: EN_MELSEC_ACCESS.ReadWrite, ReadScale: 0.0001, WriteScale: 10000 }, "W804E format");
        Check(map.Single(row => row.Id == ManualRequest) is { Use: false, Address: "UNASSIGNED" }, "unconfirmed manual output");
    }

    // Register only the in-memory MELSEC endpoint. Device discovery would load unrelated hardware libraries.
    internal static CInterfaceManager CreateSimulation(IReadOnlyList<ST_MELSEC_MAP_DATA> map)
    {
        var manager = new CInterfaceManager(simulationMode: true, melsecMap: map, melsecNetApi: new ForbiddenApi());
        var data = new ST_INTERFACE_DATA(EN_INTERFACE_TYPE.MelsecNet, EN_EQP_MODULE.Melsec, 0,
            "TEST", "TEST", true, false, ["1", "1", "1", "1000", "0"]);
        var device = (CInterfaceDevice)RuntimeHelpers.GetUninitializedObject(typeof(CInterfaceDevice));
        typeof(CInterfaceDevice).GetField("<Data>k__BackingField", Instance)!.SetValue(device, data);
        typeof(CInterfaceDevice).GetField("_simulationMode", Instance)!.SetValue(device, true);
        var devices = (ConcurrentDictionary<string, CInterfaceDevice>)typeof(CInterfaceManager)
            .GetField("_devices", Instance)!.GetValue(manager)!;
        Check(devices.TryAdd($"{data.Device}:{data.Number}", device), "duplicate test device");
        manager.Melsec.Initialize();
        manager.Melsec.Open();
        return manager;
    }

    private sealed class ForbiddenApi : CMelsecNetApi
    {
        public override int Open(short channelNo, out int path) => throw new NotSupportedException();
        public override int Close(int path) => throw new NotSupportedException();
        public override int SendEx(int p, int n, int s, int t, int d, ref int size, short[] data) => throw new NotSupportedException();
        public override int ReceiveEx(int p, int n, int s, int t, int d, ref int size, short[] data) => throw new NotSupportedException();
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("PTW map: " + label);
    }
}
