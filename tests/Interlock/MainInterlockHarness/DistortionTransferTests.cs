using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Correction;
using Drilling.Common.Interface;
using Drilling.File.JHMI;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;

internal static class DistortionTransferTests
{
    // Keep the expected addresses independent of the map and production ID builder.
    private const int First = 0x80C0;
    private static readonly string[] Ids =
    [
        "PROCESS_DISTORTION_COUNT",
        "PROCESS_DISTORTION_INDEX_0", "PROCESS_DISTORTION_INDEX_1", "PROCESS_DISTORTION_INDEX_2",
        "PROCESS_DISTORTION_INDEX_0_POSITION", "PROCESS_DISTORTION_INDEX_1_POSITION", "PROCESS_DISTORTION_INDEX_2_POSITION"
    ];

    public static async Task Run(string configRoot)
    {
        // CMelsecMapFile generates a default file if missing. Never create one in a supplied Config.
        Require(File.Exists(Path.Combine(configRoot, "JHMI_MELSEC_MAP.csv")), "Config map missing");
        var map = new CMelsecMapFile(configRoot).LoadAll()
            .Where(row => row.Group == "DISTORTION" || row.Id.StartsWith("PROCESS_WAPAGE_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        for (int i = 0; i < Ids.Length; i++)
        {
            var row = map.Single(item => item.Id == Ids[i]);
            Require(row is { Use: true, DeviceNo: 0, DataType: EN_MELSEC_DATA_TYPE.Double, Length: 2,
                Direction: EN_MELSEC_DIRECTION.Out, Access: EN_MELSEC_ACCESS.ReadWrite, ReadScale: 0.0001,
                WriteScale: 10000, PollMs: 0 } && row.Address == $"W{First + i * 2:X}", $"unexpected map for {Ids[i]}");
        }

        var api = new MemoryApi();
        var manager = new CInterfaceManager(simulationMode: false, melsecMap: map, melsecNetApi: api);
        RegisterTestDevice(manager);
        using var plc = manager.Melsec;
        plc.Initialize();
        plc.Open();
        var service = new CAlignWapageService(manager);
        using var guard = CAlignWapageService.Enter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (int mask = 0; mask < 8; mask++)
        {
            var groups = Enumerable.Range(0, 3).Where(i => (mask & (1 << i)) != 0).ToArray();
            double[] positions = [930.1256 + mask, -730.9876, 530.0001];
            int[] expected = [groups.Length * 10000, (mask & 1) * 10000, ((mask >> 1) & 1) * 10000,
                ((mask >> 2) & 1) * 10000, 9301256 + mask * 10000, -7309876, 5300001];

            api.Reset();
            await service.PublishDistortion(groups, positions, timeout.Token);
            Require(api.Raw.SequenceEqual(expected), $"bad raw values, group mask {mask}: {string.Join(",", api.Raw)}");
            for (int i = 0; i < Ids.Length; i++)
            {
                var sample = plc.GetCachedValue(Ids[i]);
                Require(api.ReadAfterWrite[i] && sample is { IsValid: true, Value: double value }
                    && Math.Abs(value - expected[i] / 10000d) < 1e-7, $"missing feedback for {Ids[i]}, group mask {mask}");
            }
        }
        Console.WriteLine("PASS Distortion W80C0..W80CD all 8 group masks, signed fractional Y, raw words and readback");

        api.Reset();
        api.Corrupt = true;
        var rejected = false;
        try { await service.PublishDistortion([0, 2], [930, -730.5, 530], timeout.Token); }
        catch (InvalidOperationException error) when (error.Message.Contains("W80CA", StringComparison.Ordinal))
        {
            rejected = api.Corrupted;
        }
        Require(rejected, "a successful send with incorrect W80CA feedback must fail");
        Require(api.ForeignWrites == 0, "Wapage, handshake or adjacent words were touched");
        Console.WriteLine("PASS Distortion rejects mismatched W80CA feedback and isolates non-Distortion outputs");
        guard.Dispose();
        await VerifySettings(configRoot, manager, api);
    }

    private static async Task VerifySettings(string configRoot, CInterfaceManager manager, MemoryApi api)
    {
        var temp = Directory.CreateTempSubdirectory("dk-settings-");
        try
        {
            temp.CreateSubdirectory("Setting");
            foreach (var name in new[] { "JHMI_SETTING.csv", "Setting/Setting.csv" })
                File.Copy(Path.Combine(configRoot, name), Path.Combine(temp.FullName, name));
            var settings = new CSettingManager(new CSettingFile(temp.FullName), null!, manager);
            var panel = new CMainRunOptionPanel(settings: settings);
            int SavedMask() => CRunOptionSettings.Read(new CSettingFile(temp.FullName).Load(EN_SETTING_TAB.Option)).DistortionGroupMask;
            var before = SavedMask();
            using (CAlignWapageService.Enter())
            {
                api.Reset();
                panel.ToggleDistortionGroupCommand.Execute(1);
                Require(SavedMask() == before && api.Raw.All(word => word == int.MinValue), "busy editor changed settings");
            }

            // Wait for the real command to finish reloading the CSV and updating its retry state.
            async Task Invoke(bool retry)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnChange(object? sender, EventArgs args)
                {
                    if (panel.ToggleDistortionGroupCommand.CanExecute(1)) done.TrySetResult();
                }
                panel.ToggleDistortionGroupCommand.CanExecuteChanged += OnChange;
                try
                {
                    if (retry) panel.RetryDistortionCommand.Execute(null);
                    else panel.ToggleDistortionGroupCommand.Execute(1);
                    await done.Task.WaitAsync(TimeSpan.FromSeconds(12));
                }
                finally { panel.ToggleDistortionGroupCommand.CanExecuteChanged -= OnChange; }
            }

            api.Corrupt = true;
            api.Corrupted = false;
            await Invoke(false);
            var wanted = before ^ 2;
            Require(api.Corrupted && SavedMask() == wanted && panel.RetryDistortionCommand.CanExecute(null), "save/readback warning");
            api.Corrupt = false;
            api.Reset();
            await Invoke(true);
            Require(SavedMask() == wanted && !panel.RetryDistortionCommand.CanExecute(null) &&
                api.ReadAfterWrite.All(ok => ok) && api.Raw[2] == ((wanted >> 1) & 1) * 10000, "retry toggled group or lost Y");
            Console.WriteLine("PASS Main DK1 blocked while busy, saved on feedback failure, retry without second toggle");

            const EN_SETTING_TAB tab = EN_SETTING_TAB.Motor;
            var y = settings.LoadSection(tab).Single(p => p.Key == CAlignKeyGeometry.StagePositionKey(1));
            string newY = y.Value == "-12.3456" ? "12.3456" : "-12.3456";
            var edit = y with { Value = newY };
            Require(!settings.NeedsDistortionTransfer(tab, "OTHER", [y]) &&
                settings.NeedsDistortionTransfer(tab, "ALIGN", [y]) &&
                settings.NeedsDistortionTransfer(tab, "OTHER", [edit]), "save trigger");
            api.Reset();
            var warning = await settings.SaveAlignOptions(tab, [edit], false, true);
            var stored = new CSettingFile(temp.FullName).Load(tab);
            Require(warning is null && CAlignKeyGeometry.ReadStagePositions(stored)[1] == (newY[0] == '-' ? -12.3456 : 12.3456)
                && api.Raw[5] == (newY[0] == '-' ? -123456 : 123456) && api.ReadAfterWrite.All(ok => ok)
                && SavedMask() == wanted && api.ForeignWrites == 0, "Motor ALIGN write and readback: " + warning);
            Console.WriteLine("PASS Setting MOTOR ALIGN save, actual CSV reload, signed W80CA, mask preserved");
        }
        finally { temp.Delete(true); }
    }

    // Do not run CInterfaceDevice's constructor, which discovers real vendor drivers.
    private static void RegisterTestDevice(CInterfaceManager manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var data = new ST_INTERFACE_DATA(EN_INTERFACE_TYPE.MelsecNet, EN_EQP_MODULE.Melsec, 0,
            "TEST", "TEST", true, false, ["1", "1", "1", "1000", "0"]);
        var device = (CInterfaceDevice)RuntimeHelpers.GetUninitializedObject(typeof(CInterfaceDevice));
        typeof(CInterfaceDevice).GetField("<Data>k__BackingField", flags)!.SetValue(device, data);
        typeof(CInterfaceDevice).GetField("<ConnectOption>k__BackingField", flags)!.SetValue(device,
            new ST_INTERFACE_CONNECT_OPTION("TEST", "", "", 0, 1000, 0, "", 0, "", 0, "", ""));
        typeof(CInterfaceDevice).GetField("_externalCommunication", flags)!.SetValue(device, true);
        var devices = (ConcurrentDictionary<string, CInterfaceDevice>)typeof(CInterfaceManager)
            .GetField("_devices", flags)!.GetValue(manager)!;
        Require(devices.TryAdd($"{data.Device}:{data.Number}", device), "duplicate test device");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Distortion: " + message);
    }

    private sealed class MemoryApi : CMelsecNetApi
    {
        public readonly int[] Raw = new int[Ids.Length];
        public readonly bool[] ReadAfterWrite = new bool[Ids.Length];
        public bool Corrupt, Corrupted;
        public int ForeignWrites;

        public void Reset()
        {
            Array.Fill(Raw, int.MinValue);
            Array.Clear(ReadAfterWrite);
        }

        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;

        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            if (deviceType != 24 || deviceNo < First || deviceNo > 0x80CC || (deviceNo & 1) != 0 || size != 4 || data.Length != 2)
            {
                ForeignWrites++;
                throw new InvalidOperationException($"Unexpected write at W{deviceNo:X}, {size} bytes");
            }
            int index = (deviceNo - First) / 2;
            Raw[index] = (ushort)data[0] | (data[1] << 16);
            ReadAfterWrite[index] = false;
            return 0;
        }

        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            Array.Clear(data);
            if (deviceNo < First || deviceNo > 0x80CC) return 0; // Control polling and initial connection probe.
            Require(deviceType == 24 && (deviceNo & 1) == 0 && size == 4, "invalid feedback frame");
            int index = (deviceNo - First) / 2;
            int raw = Raw[index];
            if (Corrupt && deviceNo == 0x80CA)
            {
                raw += 10000;
                Corrupted = true;
            }
            data[0] = unchecked((short)raw);
            data[1] = unchecked((short)(raw >> 16));
            ReadAfterWrite[index] = true;
            return 0;
        }
    }
}
