using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Automation;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using Drilling.Common.Station;
using Drilling.File.JHMI;

internal static class PtwDryRunTests
{
    // Use the exchange fixture's memory-only PLC at WF140=0. No serial driver, SDK or controller.
    public static async Task Run(CInterfaceManager manager, string config, CancellationToken token)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var guard = manager.ProtectWindow;
        var settings = new CSettingManager(new CSettingFile(config), null!, manager);
        var options = settings.LoadSection(EN_SETTING_TAB.Option);
        var cache = (Dictionary<EN_SETTING_TAB, IReadOnlyList<ST_SYSTEM_PARAMETER>>)typeof(CSettingManager)
            .GetField("_sectionCache", flags)!.GetValue(settings)!;
        var binding = typeof(CProtectWindowPermit).GetProperty("Settings", flags)!;
        var previous = binding.GetValue(guard);
        binding.SetValue(guard, settings);
        var devices = (ConcurrentDictionary<string, CInterfaceDevice>)typeof(CInterfaceManager)
            .GetField("_devices", flags)!.GetValue(manager)!;
        string Key(int n) => $"{EN_EQP_MODULE.TalonLaser}:{n}";
        void Register(int n, bool configSim = true, bool liveSim = true)
        {
            var data = new ST_INTERFACE_DATA(default, EN_EQP_MODULE.TalonLaser, n, "TEST", "TEST", true, configSim, []);
            var device = (CInterfaceDevice)RuntimeHelpers.GetUninitializedObject(typeof(CInterfaceDevice));
            typeof(CInterfaceDevice).GetField("<Data>k__BackingField", flags)!.SetValue(device, data);
            typeof(CInterfaceDevice).GetField("_simulationMode", flags)!.SetValue(device, liveSim);
            typeof(CInterfaceDevice).GetField("_externalCommunication", flags)!.SetValue(device, !liveSim);
            devices[Key(n)] = device;
        }
        var mode = options.Single(x => x.Key == CSettingManager.AutoRunMofLaserKey);
        var exception = options.Single(x => x.Key == CProtectWindowPermit.OptionKey);
        void SetMode(string value) => cache[EN_SETTING_TAB.Option] =
            [mode with { Value = value }, exception with { Value = "ON" }];
        try
        {
            Require(!manager.IsSimulation && guard.Read() is { Absent: true, CanEnterAuto: true, AutoDryRun: true },
                "actual OFF setting / WF140");
            for (int n = 0; n < 8; n++) Register(n);
            Reject(guard.RequireAutoDryRun, "no source snapshots");
            manager.OpticSnapshots.Start();
            async Task WaitForLaser(bool gate)
            {
                for (int i = 0; i < 200; i++)
                {
                    if (Enumerable.Range(0, 8).All(n => manager.OpticSnapshots.GetLaser(n).Value?.GateOn == (gate && n == 4)))
                        return;
                    await Task.Delay(10, token);
                }
                throw new Exception("TALON simulation snapshot not received");
            }
            await WaitForLaser(false);
            var checks = CInterLockManager.EvaluateOptics(new Dictionary<string, string>(), manager.GetInterfaceList(),
                _ => throw new Exception("normal laser branch"), _ => throw new Exception(), _ => throw new Exception(), manager);
            Require(checks.Count == 24 && checks.All(x => !x.BlocksAutoRun && x.State.StartsWith("SIM")), "8 SIM x 3 closed");
            guard.RequireSourcesClosed();
            guard.RequireAutoDryRun();
            Reject(() => guard.RequireAutoEmission(), "AUTO emission");
            Reject(() => guard.RequireAutoEmission(mof: true), "exposure script");
            Reject(() => guard.WatchScriptDispatch(stageAuto: true), "dispatch exposure");
            var station = new CStationProcess(manager, null!, null!, null!, null!, null!, dataDirectory: config);
            var permit = typeof(CStationProcess).GetMethod("RequireScriptPermit", flags)!;
            ST_HEAD_SCRIPT_RESULT off = new(1, 0, 1, "", "", 1, 1, DateTimeOffset.Now) { HasLaserExposure = false, IsAutoLaserOff = true };
            permit.Invoke(station, [new[] { off }, true]);
            Reject(() => permit.Invoke(station, [new[] { off with { IsAutoLaserOff = false } }, true]),
                "masked ON setup is not a dry script");
            Reject(() => permit.Invoke(station, [new[] { off, off with { HeadNo = 8, HasLaserExposure = true } }, true]),
                "one emitting head in AUTO");
            using (guard.WatchScriptDispatch(autoDryRun: true, stageAuto: true))
            {
                var recheck = typeof(CProtectWindowPermit).GetMethod("RecheckScriptDispatch", flags)!;
                recheck.Invoke(guard, null);
                SetMode("ON");
                Reject(() => recheck.Invoke(guard, null), "late OFF to ON");
                Reject(guard.RequireSourcesClosed, "manual exception cannot authorize SIM with Laser ON");
                SetMode("");
                Reject(guard.RequireAutoDryRun, "empty setting");
                SetMode("OFF");
                recheck.Invoke(guard, null);
            }
            for (int n = 0; n < 8; n++)
            {
                devices.TryRemove(Key(n), out _);
                Reject(guard.RequireAutoDryRun, $"missing H{n + 1}");
                Register(n, configSim: false);
                Reject(guard.RequireAutoDryRun, $"config mismatch H{n + 1}");
                Register(n, liveSim: false);
                Reject(guard.RequireAutoDryRun, $"live mismatch H{n + 1}");
                Register(n, false, false);
                Reject(guard.RequireAutoDryRun, $"mixed H{n + 1}");
                Register(n);
            }
            await WaitForLaser(false);
            guard.RequireAutoDryRun();
            var opened = await manager.ExecuteTalonLaserCommand(4, EN_TALON_COMMAND.SetGateOpenClose, 1, token);
            Require(opened.IsSuccess, "Gate simulation");
            Reject(guard.RequireAutoDryRun, "stale closed sample after SIM write");
            await WaitForLaser(true);
            Reject(guard.RequireAutoDryRun, "open simulated gate");
            Console.WriteLine("PASS PTW WF140=0, TALON SIM 8/8, OFF, 24 interlocks, dispatch and mixed/invalid/ON/Gate rejection");
        }
        finally
        {
            await manager.OpticSnapshots.StopAsync();
            binding.SetValue(guard, previous);
            for (int n = 0; n < 8; n++) devices.TryRemove(Key(n), out _);
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception("PTW dry run: " + message);
    }

    private static void Reject(Action act, string label)
    {
        try { act(); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { return; }
        catch (InvalidOperationException) { return; }
        throw new Exception("Expected PTW rejection: " + label);
    }
}
