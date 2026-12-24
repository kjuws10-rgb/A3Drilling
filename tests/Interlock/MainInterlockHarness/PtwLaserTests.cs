using System.IO;
using System.Reflection;
using Drilling.Common.Automation;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.Common.Station;
using Drilling.File.Script;

internal static class PtwLaserTests
{
    public static void Run()
    {
        // No ports, controllers or vendor programs are used. Exercise the final serial decision.
        var talon = typeof(CInterfaceManager).Assembly.GetType("Drilling.Common.Interface.CTalonLaser", true)!;
        var check = talon.GetMethod("RequireCommand", BindingFlags.NonPublic | BindingFlags.Static)!;
        var offline = new CInterfaceManager(simulationMode: false);
        using var offlinePlc = offline.Melsec;
        var simulator = new CInterfaceManager(simulationMode: true);
        using var simPlc = simulator.Melsec;
        foreach (var command in new[] { "ON", " on ", "G:1", "SHT:1", "GEXT:1", "G:2", "OFF\rON" })
        {
            Blocked(() => check.Invoke(null, [command, offline.ProtectWindow]), command);
            Blocked(() => check.Invoke(null, [command, null]), command + " unbound");
        }
        foreach (var command in new[] { "OFF", "G:0", "SHT:0", "GEXT:0", "?G", "?D", "?SHT", "?GEXT", "Q:5" })
            check.Invoke(null, [command, offline.ProtectWindow]);
        check.Invoke(null, ["G:1", simulator.ProtectWindow]);
        Blocked(() => offline.ProtectWindow.WatchScriptDispatch(), "unconfirmed hardware");
        Blocked(() => offline.ProtectWindow.WatchScriptDispatch(autoDryRun: true), "unknown AUTO input");

        var recheck = typeof(CProtectWindowPermit).GetMethod("RecheckScriptDispatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ExecutionContext saved;
        using (simulator.ProtectWindow.WatchScriptDispatch())
        {
            saved = ExecutionContext.Capture()!;
            Task.Run(() => recheck.Invoke(simulator.ProtectWindow, null)).GetAwaiter().GetResult();
        }
        ExecutionContext.Run(saved, _ => Blocked(() => recheck.Invoke(simulator.ProtectWindow, null), "late controller dispatch"), null);
        recheck.Invoke(simulator.ProtectWindow, null); // Other non-emission commands do not inherit the closed dispatch.

        var temp = Directory.CreateTempSubdirectory("a3-ptw-laser-");
        try
        {
            var writer = new CAutomation1ScriptFile(temp.FullName);
            var model = MofAuxTests.Model();
            ST_PROCESS_MODEL WithOutput(bool enabled) => model with
            {
                Parameters = new Dictionary<string, string>(model.Parameters)
                {
                    [CSettingManager.AutoRunMofLaserKey] = enabled ? "ON" : "OFF"
                }
            };
            foreach (var folder in new[] { "Standard", "BufferedRun" })
            {
                var on = writer.Build(WithOutput(true), folder).HeadScripts.Single();
                VerifyFile(on, true);
                var activeLines = File.ReadAllLines(on.FilePath);
                VerifyFile(writer.LoadLatest(WithOutput(false), folder).HeadScripts.Single(), false);
                if (!File.ReadAllLines(on.FilePath).SequenceEqual(activeLines))
                    throw new Exception("Dry replay edited original");
                var off = writer.Build(WithOutput(false), folder).HeadScripts.Single();
                VerifyFile(off, false);
                VerifyFile(writer.LoadLatest(WithOutput(false), folder).HeadScripts.Single(), false);
                var restored = writer.LoadLatest(WithOutput(true), folder).HeadScripts.Single();
                VerifyFile(restored, true);
                static bool Power(string line) => line.StartsWith("AnalogOutputSet") || line.StartsWith("GalvoConfigureLaser");
                if (!File.ReadLines(restored.FilePath).Where(Power).SequenceEqual(activeLines.Where(Power)))
                    throw new Exception("Laser setup not preserved");
                var different = WithOutput(true);
                different = different with { Parameters = new Dictionary<string, string>(different.Parameters) { ["LASER_OUTPUT_RATE"] = "2.50" } };
                try { writer.LoadLatest(different, folder); throw new Exception("Unsafe power restore"); }
                catch (InvalidDataException) { }
                var originalDry = File.ReadAllText(off.FilePath);
                foreach (var command in new[] { "LaserOutputSet(GX1, 1)", "GalvoConfigureLaser1PulseWidth(GX1, 5)",
                    "GalvoConfigureLaserMode(GX1, 1)", "GalvoLaserOutput(GX2,GalvoLaser.On)", "AnalogOutputSet(GX1, 0, 5)" })
                {
                    File.WriteAllText(off.FilePath, originalDry + command + Environment.NewLine);
                    try { writer.LoadLatest(WithOutput(false), folder); throw new Exception("Unexpected output command"); }
                    catch (InvalidDataException) { }
                }
                File.WriteAllText(off.FilePath, originalDry.Replace("// MOF suppressed setup", "// missing"));
                try { writer.LoadLatest(WithOutput(true), folder); throw new Exception("Missing laser power setup"); }
                catch (InvalidDataException) { }
                File.WriteAllText(off.FilePath, originalDry);
                VerifyFile(writer.Build(WithOutput(false) with { IsAutoRun = false }, "ManualMOF/" + folder).HeadScripts.Single(), true);
                var station = new CStationProcess(offline, null!, null!, null!, writer, null!, dataDirectory: temp.FullName);
                var permit = typeof(CStationProcess).GetMethod("RequireScriptPermit", BindingFlags.Instance | BindingFlags.NonPublic)!;
                permit.Invoke(station, [new[] { off }, false]);
                Blocked(() => permit.Invoke(station, [new[] { off }, true]), "AUTO requires valid PTW signals");
                Blocked(() => permit.Invoke(station, [new[] { off, on }, false]), "mixed heads MANUAL");
                Blocked(() => permit.Invoke(station, [new[] { off, on }, true]), "mixed heads AUTO");
                if (folder == "Standard")
                    CheckMainStartFailure(simulator, temp.FullName, model, on with { MofTiming = null });
            }
        }
        finally { temp.Delete(true); }
        Console.WriteLine("PASS PTW Talon, closed dispatch, AUTO vs MANUAL and MOF ON/OFF replay");
    }

    private sealed class RejectedRun(CInterfaceManager devices) : CAutomationManager(devices)
    {
        internal readonly List<string> Events = [];
        public override Task<string> RunScript(string scriptFileName, int taskIndex, int number, CancellationToken cancellationToken)
        {
            Events.Add("RUN");
            return Task.FromResult("ERROR:AUTOMATION1:PTW:denied");
        }
        public override Task<string> StopTask(int taskIndex, int number, CancellationToken cancellationToken)
        {
            Events.Add("STOP");
            return Task.FromResult($"OK:TASK:{taskIndex}:Stopped::");
        }
        public override Task<string> ReadTaskStatus(int taskIndex, int number, CancellationToken cancellationToken) =>
            Task.FromResult($"OK:TASK:{taskIndex}:Idle::");
        public override Task<string> SetGalvoLaserOutput(string galvoAxis, bool isOn, int taskIndex, int number, CancellationToken cancellationToken)
        {
            Events.Add($"{galvoAxis} {(isOn ? "ON" : "OFF")}");
            return Task.FromResult("OK");
        }
    }

    private static void CheckMainStartFailure(CInterfaceManager sim, string path, ST_PROCESS_MODEL model, ST_HEAD_SCRIPT_RESULT head)
    {
        var fake = new RejectedRun(sim);
        using var snapshots = fake.StatusSnapshots;
        var station = new CStationProcess(sim, null!, null!, null!, null!, fake, dataDirectory: path);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var build = new ST_SCRIPT_BUILD_RESULT("test", "", head.TotalShots, DateTimeOffset.UtcNow, [head]);
        typeof(CStationProcess).GetField("_lastScript", flags)!.SetValue(station, build);
        var run = typeof(CStationProcess).GetMethod("RunScannerProcess", flags)!;
        Blocked(() => run.Invoke(station, [model with { IsAutoRun = false }, CancellationToken.None]), "MAIN START return error");
        if (!fake.Events.SequenceEqual(new[] { "RUN", "STOP", "GX1 OFF" }))
            throw new Exception("Expected STOP and Galvo OFF after denial. Observed " + string.Join(",", fake.Events));
    }

    private static void VerifyFile(ST_HEAD_SCRIPT_RESULT result, bool expected)
    {
        var lines = File.ReadAllLines(result.FilePath);
        var actual = lines.Any(line => line.Contains("GalvoLaser.On)", StringComparison.Ordinal));
        if (lines.Length != result.TotalLines) throw new Exception("Script line count mismatch");
        if (!expected)
        {
            var move = Array.FindIndex(lines, line => line.StartsWith("MoveRapid("));
            var off = Array.FindIndex(lines, line => line == "GalvoLaserOutput(GX1,GalvoLaser.Off)");
            if (off < 0 || off >= move || !lines.Contains("AnalogOutputSet(GX1, 0, 0)") ||
                lines.Any(line => (line.StartsWith("GalvoConfigureLaserOutputPeriod(") ||
                    line.StartsWith("GalvoConfigureLaser1PulseWidth(")) && !line.EndsWith(", 0)")))
                throw new Exception($"Live output setup in dry file {result.FileName}");
        }
        if (expected != actual || result.HasLaserExposure != actual || result.IsAutoLaserOff == expected)
            throw new Exception($"PTW exposure classification {result.FileName}, expected={expected}, actual={actual}");
    }

    private static void Blocked(Action act, string label)
    {
        try { act(); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { return; }
        catch (InvalidOperationException) { return; }
        throw new Exception("Expected PTW block · " + label);
    }
}
