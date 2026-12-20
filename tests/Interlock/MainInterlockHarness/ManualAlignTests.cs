using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Drilling.Common.Interface;
using Drilling.UI.Menu.Menus;
using static Drilling.UI.Menu.Menus.CManualMofAlignPanel;

internal static class ManualAlignTests
{
    public static async Task Run()
    {
        // Exercise the real command panel and MELSEC worker with an in-memory driver only.
        NativeLibrary.SetDllImportResolver(typeof(CMelsec).Assembly, (_, _, _) =>
            throw new DllNotFoundException("Native calls are forbidden in this test"));
        ST_MELSEC_MAP_DATA[] map =
        [
            new(RequestId, true, "IF_ALIGN", "Request", 0, "W8111", EN_MELSEC_DATA_TYPE.DWord,
                EN_MELSEC_DIRECTION.Out, EN_MELSEC_ACCESS.ReadWrite, 0.0001, 10000, 2, 100, ""),
            new(AvailableId, true, "IF_ALIGN", "Available", 0, "WC300", EN_MELSEC_DATA_TYPE.Word,
                EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 0.0001, 10000, 1, 100, ""),
            new(CompleteId, true, "IF_ALIGN", "Complete", 0, "WC302", EN_MELSEC_DATA_TYPE.Word,
                EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 0.0001, 10000, 1, 100, "")
        ];
        var api = new AlignApi();
        var devices = new CInterfaceManager(simulationMode: false, melsecMap: map, melsecNetApi: api);
        RegisterTestDevice(devices, new(EN_INTERFACE_TYPE.MelsecNet, EN_EQP_MODULE.Melsec, 0, "TEST", "TEST",
            true, false, ["1", "1", "1", "1000", "0"]));
        using var plc = devices.Melsec;
        plc.Initialize();
        plc.Open();
        foreach (var row in map)
            await plc.RefreshCachedValueAsync(row.Id);

        bool confirm = false, blocked = false;
        var warnings = new List<string>();
        var panel = new CManualMofAlignPanel(plc, () => confirm, warnings.Add, _ => { }, () => blocked);
        panel.UpdateSnapshot(map, plc.GetCachedSnapshot());
        Require(panel.RequestCommand.CanExecute(null), "WC300 low must not disable manual Align");
        await panel.RequestAsync();
        confirm = true;
        blocked = true;
        await panel.RequestAsync();
        Require(api.Writes.IsEmpty, "Declined or blocked Align must not write");

        blocked = false;
        var pulse = panel.RequestAsync();
        await api.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Require(!panel.RequestCommand.CanExecute(null), "Pulse must disable duplicate clicks");
        await panel.RequestAsync();
        blocked = true; // A later command block must not strand an existing request.
        await pulse.WaitAsync(TimeSpan.FromSeconds(6));
        var frames = api.Writes.ToArray();
        Require(frames.Length == 2 && frames[0].Raw == 10000 && frames[1].Raw == 0,
            "A double click must produce one W8111 10000 -> 0 pair");
        var ms = Stopwatch.GetElapsedTime(frames[0].Time, frames[1].Time).TotalMilliseconds;
        Require(ms is >= 950 and < 3000, $"Expected one-second pulse, measured {ms:F1} ms");
        Require(warnings.Count == 0 && api.Level == 0 && api.OffObserved && !panel.IsRequested,
            "Manual Align must read back OFF without WC300 or WC302");
        Console.WriteLine($"PASS Manual Align W8111 pulse {ms:F1} ms, no Stage reply, decline, block, duplicate and OFF feedback");

        // A successful send is not proof that the remote bit was actually cleared.
        blocked = false;
        api.IgnoreOff = true;
        await panel.RequestAsync().WaitAsync(TimeSpan.FromSeconds(12));
        Require(warnings.Count > 0 && api.Level == 10000, "Missing OFF feedback must warn");
        var sent = api.Writes.Count;
        api.IgnoreOff = false;
        await plc.RefreshCachedValueAsync(RequestId);
        await panel.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(api.Writes.Count == sent + 1 && api.Writes.Last().Raw == 0 && api.Level == 0,
            "Recovery while W8111 is ON must only clear the request");
        Console.WriteLine("PASS Manual Align missing OFF feedback and clear-only recovery");

        // A high request from an earlier run is never pulsed again. On exit a failed
        // cancel gets just one OFF retry, without a modal warning or another ON.
        api.Level = 10000;
        api.IgnoreOff = true;
        sent = api.Writes.Count;
        await plc.RefreshCachedValueAsync(RequestId);
        panel.UpdateSnapshot(map, plc.GetCachedSnapshot());
        Require(panel.RequestButtonText == "REQUEST CANCEL", "Residual request must offer CANCEL");
        await panel.RequestAsync();
        Require(panel.IsPending && api.Writes.Count == sent + 1 && api.Writes.Last().Raw == 0,
            "Stale request must only attempt cancellation");
        api.IgnoreOff = false;
        var count = warnings.Count;
        typeof(CManualMofAlignPanel).GetMethod("FinishOnExit", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(panel, null);
        Require(api.Writes.Count == sent + 2 && api.Level == 0 && warnings.Count == count,
            "Exit must retry OFF once without another ON or dialog");
        Console.WriteLine("PASS Manual Align residual ON, cancellation only and shutdown retry");
    }

    // Normal registration discovers all drivers, including the vendor SDKs. Provide only the
    // external MELSEC endpoint to the real worker, without loading any driver assemblies.
    private static void RegisterTestDevice(CInterfaceManager manager, ST_INTERFACE_DATA data)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var device = (CInterfaceDevice)RuntimeHelpers.GetUninitializedObject(typeof(CInterfaceDevice));
        typeof(CInterfaceDevice).GetField("<Data>k__BackingField", flags)!.SetValue(device, data);
        typeof(CInterfaceDevice).GetField("_externalCommunication", flags)!.SetValue(device, true);
        var devices = (ConcurrentDictionary<string, CInterfaceDevice>)typeof(CInterfaceManager)
            .GetField("_devices", flags)!.GetValue(manager)!;
        Require(devices.TryAdd($"{data.Device}:{data.Number}", device), "Test device already registered");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class AlignApi : CMelsecNetApi
    {
        internal readonly ConcurrentQueue<(short Raw, long Time)> Writes = new();
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile short Level;
        internal volatile bool IgnoreOff, OffObserved;

        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;

        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            Require(deviceNo == 0x8111 && size == 4 && data is [0 or 10000, 0], "Unexpected Align frame");
            Writes.Enqueue((data[0], Stopwatch.GetTimestamp()));
            if (data[0] != 0 || !IgnoreOff) Level = data[0];
            if (data[0] != 0) Started.TrySetResult(true);
            return 0;
        }

        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            Array.Clear(data); // Availability and completion stay low throughout the test.
            if (deviceNo == 0x8111)
            {
                data[0] = Level;
                if (Level == 0 && Writes.Count >= 2) OffObserved = true;
            }
            return 0;
        }
    }
}
