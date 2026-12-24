using System.Diagnostics;
using System.Reflection;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Automation;
using Drilling.Common.Managers;
using Sample = Drilling.Common.Automation.ST_AUTOMATION_STATUS_SNAPSHOT<Drilling.Common.Automation.ST_AUTOMATION_AXIS_STATUS>;

internal static class AutoHomeTests
{
    public static async Task Run()
    {
        var settings = new List<ST_SYSTEM_PARAMETER>();
        for (var head = 1; head <= 8; head++)
        {
            Add($"H{head:00}_AUTOMATION_NO", head <= 4 ? "0" : "1");
            Add($"H{head:00}_X_AXIS", $"GX{head}");
            Add($"H{head:00}_Y_AXIS", $"GY{head}");
        }
        Add("H08_USE", "OFF"); // Excluding a head from machining does not waive its HOME check.
        Add("H01_SCANNER_Z_USE", "OFF");
        void Add(string name, string value) => settings.Add(new(EN_SETTING_TAB.Option, name, value, "", ""));

        await CheckSimulation(settings);
        CheckControllerParser(settings);

        var seen = new HashSet<string>();
        var ready = false;
        var gate = new CScannerAutoHome(settings, axis =>
        {
            seen.Add(axis.AxisReference);
            if (!ready && seen.Count == 16) ready = true;
            return ready ? Good(axis) : new(null, "LOADING", "", default);
        });
        await gate.WaitForFreshStatus();
        gate.RequireReady(settings);
        if (seen.Count != 16 || !seen.Contains("GY8")) throw new Exception("Expected all 16 scanner axes.");
        Block(() => gate.RequireReady(settings.ToArray()), "설정");

        foreach (var head in Enumerable.Range(1, 8))
        foreach (var role in new[] { "X", "Y" })
        {
            var name = $"G{role}{head}";
            var failed = new CScannerAutoHome(settings, axis => axis.AxisReference == name
                ? Good(axis, home: false) : Good(axis));
            Block(() => failed.RequireReady(settings), $"H{head:00} {name}");
        }

        var change = false;
        var changed = new CScannerAutoHome(settings, axis =>
            change && axis.AxisReference == "GX2" ? Good(axis, home: false) : Good(axis));
        await changed.WaitForFreshStatus();
        change = true;
        Block(() => changed.RequireReady(settings), "H02 GX2");

        foreach (var state in new[] { "STALE", "ERROR", "OFFLINE", "MODE CHANGED", "STOPPED", "LOADING", "OK" })
            Reject(sample => sample with { State = state, Value = null });
        Reject(sample => sample with { CollectedTimestamp = Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency });
        Reject(sample => sample with { CollectedTimestamp = Stopwatch.GetTimestamp() + Stopwatch.Frequency });
        Reject(sample => sample with { Value = sample.Value! with { AutomationNo = 0 } });
        Reject(sample => sample with { Value = sample.Value! with { AxisName = "GX1" } });
        Reject(sample => sample with { Value = sample.Value! with { HasError = true } });
        Reject(sample => sample with { Value = sample.Value! with { Fault = "" } });
        Reject(sample => sample with { Value = sample.Value! with { Able = false } });
        foreach (var home in new[] { "0", "", "MotionDone", "Not Homed", "Homed, Homing", "WaitDone, MotionDone" })
            Reject(sample => sample with { Value = sample.Value! with { HomeState = home } });

        var old = Stopwatch.GetTimestamp() - 1;
        Sample Cached(ST_SCANNER_AXIS_SETTING axis) => Good(axis) with { CollectedTimestamp = old };
        CheckRows(CScannerAutoHome.EvaluateDisplay(settings, Cached));
        var waiting = new CScannerAutoHome(settings, Cached);
        using var cancel = new CancellationTokenSource(120);
        try { await waiting.WaitForFreshStatus(cancel.Token); throw new Exception("A pre-entry sample was reused."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

        Block(() => new CScannerAutoHome(settings.Where(row => row.Name != "H08_Y_AXIS").ToArray(), axis => Good(axis)), "H08 Y");
        Block(() => new CScannerAutoHome(settings.Where(row => row.Name != "H03_AUTOMATION_NO").ToArray(), axis => Good(axis)), "H03");
        Block(() => new CScannerAutoHome(settings.Select(row => row.Name == "H08_Y_AXIS"
            ? row with { Value = "GY7" } : row).ToArray(), axis => Good(axis)), "H08 GY7");
        var invalid = settings.Where(row => row.Name != "H03_AUTOMATION_NO" && row.Name != "H05_X_AXIS")
            .Select(row => row.Name == "H08_Y_AXIS" ? row with { Value = "gy7" } : row).ToArray();
        CheckRows(CScannerAutoHome.EvaluateDisplay(invalid, axis => axis.HeadNo == 6
            ? throw new InvalidOperationException() : Good(axis)), 3, 5, 6, 7, 8);

        Add("H02_SCANNER_Z_USE", "ON");
        Add("H02_SCANNER_Z_AXIS", "DOEZ2");
        var withZ = new CScannerAutoHome(settings, axis => Good(axis, home: axis.AxisReference != "DOEZ2"));
        Block(() => withZ.RequireReady(settings), "H02 DOEZ2");
        var rows = CScannerAutoHome.EvaluateDisplay(settings, axis => Good(axis, home: axis.AxisReference != "DOEZ2"));
        CheckRows(rows, 2);
        if (!rows[1].Detail.Contains("GX2 OK") || !rows[1].Detail.Contains("GY2 OK")
            || !rows[1].Detail.Contains("DOEZ2 원점 복귀 미완료"))
            throw new Exception("Missing scanner HOME axis detail.");

        void Reject(Func<Sample, Sample> mutate)
        {
            Sample Read(ST_SCANNER_AXIS_SETTING axis) => axis.AxisReference == "GY8" ? mutate(Good(axis)) : Good(axis);
            CheckRows(CScannerAutoHome.EvaluateDisplay(settings, Read), 8);
            var check = new CScannerAutoHome(settings, Read);
            Block(() => check.RequireReady(settings), "H08 GY8");
        }

        Console.WriteLine("PASS AUTO HOME: H01-H08 X/Y, configured Z, status freshness, mapping, fault, disconnect, final recheck.");
    }

    private static void CheckRows(IReadOnlyList<ST_INTERLOCK_ITEM> rows, params int[] failed)
    {
        if (rows.Count != 8) throw new Exception("Expected HOME for eight heads.");
        for (var head = 1; head <= 8; head++)
        {
            var row = rows[head - 1];
            bool blocked = failed.Contains(head);
            if (row.HeadNo != head || row.Group != "HEAD" || row.Signal != $"H{head:00} Scanner Home"
                || row.BlocksAutoRun != blocked || row.State != (blocked ? "NOT OK" : "HOMED")
                || row.Level != (blocked ? EN_INTERLOCK_LEVEL.Error : EN_INTERLOCK_LEVEL.Ok))
                throw new Exception($"Unexpected H{head:00} HOME row: {row}");
        }
    }

    private static async Task CheckSimulation(IReadOnlyList<ST_SYSTEM_PARAMETER> settings)
    {
        var devices = new CInterfaceManager(simulationMode: true);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                devices.Register(new(EN_INTERFACE_TYPE.Automation1Net, EN_EQP_MODULE.Automation1, i,
                    $"SIM_{i}", "AUTOMATION", false, true, ["", "", "", "", ""]));
                if (!devices.IsSimul(EN_EQP_MODULE.Automation1, i)) throw new Exception("Simulation required");
            }
            var manager = new CAutomationManager(devices);
            using var snapshots = manager.StatusSnapshots;
            var gate = new CScannerAutoHome(settings, manager);
            await gate.WaitForFreshStatus();
            gate.RequireReady(settings);
            CheckRows(CScannerAutoHome.EvaluateDisplay(settings, manager));
            if (snapshots.GetAxis("GY8", 1, 0, true).Value?.HomeState != "Homed")
                throw new Exception("Unused H08 did not participate in HOME verification.");
        }
        finally { await devices.Destroy(); }
    }

    private static void CheckControllerParser(IReadOnlyList<ST_SYSTEM_PARAMETER> settings)
    {
        var parse = typeof(CAutomationManager).GetMethod("ParseAxisStatus", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var home in new[] { "1", "0x1", "Homed, MotionDone", "MotionDone", "Homing, Homed", "Not Homed", "0" })
        {
            var response = $"OK:AXIS:GY8:FPOS:0.000000:CPOS:0.000000:DRIVE:1:FAULT:0:HOME:{home}:IN_POSITION:1:MOTION_DONE:1";
            var status = (ST_AUTOMATION_AXIS_STATUS)parse.Invoke(null, [1, "GY8", response])!;
            var check = new CScannerAutoHome(settings, axis => axis.AxisReference == "GY8"
                ? Good(axis) with { Value = status } : Good(axis));
            if (home is "1" or "0x1" or "Homed, MotionDone") check.RequireReady(settings);
            else Block(() => check.RequireReady(settings), "H08 GY8");
        }
    }

    internal static Sample Good(ST_SCANNER_AXIS_SETTING axis, bool home = true) =>
        new(new(axis.AutomationNo, axis.AxisReference, null, 0, 0, 0, 0, 0, 20, true, home, false, "Enabled",
            axis.AxisName == "X" ? "1" : "Homed, MotionDone", "0", "SIM:TEST", DateTimeOffset.Now),
            "OK", "", DateTimeOffset.Now) { CollectedTimestamp = Stopwatch.GetTimestamp() };

    private static void Block(Action action, string expected)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new Exception($"Expected HOME to block: {expected}");
    }
}
