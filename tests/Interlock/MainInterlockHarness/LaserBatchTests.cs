using System.IO;
using Drilling.Common.Interface;
using Drilling.UI.Menu.Menus;

public static class LaserBatchTests
{
    private static readonly int[] Targets = [7, 0, 3];
    private static readonly ST_DEVICE_COMMAND_RESULT Ok = new(true, "OK");

    public static async Task Run()
    {
        foreach (var invalid in new int[][] { [], [-1, 0], [0, 8], [3, 0, 3], [0, 1, 2, 3, 4, 5, 6, 7, 8] })
        {
            await Reject(invalid, "LASERON");
            await Reject(invalid, "LASEROFF");
        }
        foreach (var key in new[] { "", "RESET", "LASERON_EXTRA", "SETPOWER" })
            await Reject(Targets, key);

        for (int count = 1; count <= 8; count++)
        {
            var expected = Enumerable.Range(0, count).ToArray();
            var sent = new List<int>();
            var result = await CMonitorLaserBatch.RunAsync(expected.Reverse().ToArray(), "LASERON", _ => null, n =>
            {
                sent.Add(n);
                return Task.FromResult(Ok);
            });
            Require(result.IsSuccess && sent.SequenceEqual(expected) && result.Message.Contains("H01"), $"order/count {count}");
        }

        foreach (var key in new[] { "LASERON", "GATEON", "SHUTTEROPEN", "EXTGATEENABLE", "EXTGATEDISABLE",
            "SETQSW", "SETEPRF", "SETSHG", "SETQMODE" })
        {
            await VerifyChecks(key);
            await VerifyFailure(key, continueAfterFailure: false);
        }
        foreach (var key in new[] { "LASEROFF", "GATEOFF", "SHUTTERCLOSE" })
            await VerifyFailure(key, continueAfterFailure: true);

        await VerifySimulation();
        Console.WriteLine("PASS Monitor LASER 1..8 targets, 12 commands, preflight, live checks, ordered sends, stop/continue and Hnn errors");
    }

    private static async Task VerifySimulation()
    {
        var devices = new CInterfaceManager(simulationMode: true);
        try
        {
            for (var n = 0; n < 8; n++)
            {
                devices.Register(new(EN_INTERFACE_TYPE.Serial, EN_EQP_MODULE.TalonLaser, n, $"SIM_{n}", "LASER",
                    false, true, ["SIM_ONLY", "115200", "NONE", "8", "ONE", "", "NONE"]));
                Require(devices.IsSimul(EN_EQP_MODULE.TalonLaser, n), "simulation required");
            }
            var monitor = new CMenuMonitor(devices, null!, null!, null!, null!, null!, null!,
                () => "test", () => "LASER", _ => { }, _ => { }, () => { }, () => Task.CompletedTask, () => true);
            typeof(CMenuMonitor).GetProperty("SelectedTab")!.SetValue(monitor, "LASER");
            monitor.MultiLaser = true;
            Require(!monitor.ExecuteOperationCommand.CanExecute("LASER ON"), "Multi starts empty");
            monitor.ToggleLaserTargetsCommand.Execute(null);
            Require(monitor.HeadSelectRows.Count(r => r.IsSelected) == 8 && monitor.ExecuteOperationCommand.CanExecute("GATE ON"),
                "select all enabled heads");
            monitor.ToggleLaserTargetsCommand.Execute(null);
            Require(monitor.HeadSelectRows.All(r => !r.IsSelected), "clear all");
            var operation = typeof(CMenuMonitor).GetMethod("ExecuteLaserOperation",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            foreach (var (label, value) in new (string, int)[] { ("LASER ON", 0), ("GATE ON", 0), ("SHUTTER OPEN", 0),
                ("EXT GATE ENABLE", 0), ("SET QSW", 40), ("SET EPRF", 20000), ("SET SHG", 20100), ("SET Q MODE", 2),
                ("SHUTTER CLOSE", 0), ("GATE OFF", 0), ("EXT GATE DISABLE", 0), ("LASER OFF", 0) })
            {
                var key = label.Replace(" ", "");
                var result = await CMonitorLaserBatch.RunAsync(Targets, key, _ => null, async n =>
                {
                    Require(devices.IsSimul(EN_EQP_MODULE.TalonLaser, n), "SIM only");
                    var sent = await (Task<ST_DEVICE_COMMAND_RESULT>)operation.Invoke(monitor, [label, n, value])!;
                    var reply = await devices.ReadTalonCommandFeedbackAsync(n, CMonitorLaserBatch.Query(key));
                    Require(CMonitorLaserBatch.Matches(key, value, reply), $"SIM readback {label}");
                    Require(!CMonitorLaserBatch.Matches(key, value, reply with { LastError = EN_TALON_ERROR.Timeout }), "failed read");
                    return sent;
                });
                Require(result.IsSuccess, result.Message);
                foreach (int n in Enumerable.Range(0, 8).Except(Targets))
                    Require(await devices.ReadTalonCommandFeedbackAsync(n, CMonitorLaserBatch.Query(key)) == ST_TALON_STATUS.Empty,
                        $"unselected H{n + 1:00}");
            }
            monitor.ToggleLaserTargetsCommand.Execute(null);
            monitor.SetPollingActive(false);
            Require(!monitor.MultiLaser && monitor.HeadSelectRows.Count(r => r.IsSelected) == 1, "deactivation clears targets");
            Console.WriteLine("PASS Talon SIM H01/H04/H08 only, Multi/All/Clear, 12 command readbacks and unavailable feedback");
        }
        finally { await devices.Destroy(); }
    }

    private static async Task Reject(int[] targets, string key)
    {
        int sends = 0;
        var result = await CMonitorLaserBatch.RunAsync(targets, key, _ => null, _ =>
        {
            sends++;
            return Task.FromResult(Ok);
        });
        Require(!result.IsSuccess && !string.IsNullOrWhiteSpace(result.Message) && sends == 0, $"invalid {key} [{string.Join(",", targets)}]");
    }

    private static async Task VerifyChecks(string key)
    {
        var trace = new List<string>();
        var result = await CMonitorLaserBatch.RunAsync(Targets, key,
            n => { trace.Add($"V{n}"); return null; },
            n => { trace.Add($"S{n}"); return Task.FromResult(Ok); });
        Require(result.IsSuccess && trace.Take(3).Order().SequenceEqual(["V0", "V3", "V7"]) &&
            trace.Skip(3).SequenceEqual(["V0", "S0", "V3", "S3", "V7", "S7"]), $"{key} checks: {string.Join(",", trace)}");

        // H04 was ready during preflight, but loses readiness while H01 is being sent.
        var sent = new List<int>();
        result = await CMonitorLaserBatch.RunAsync(Targets, key,
            n => n == 3 && sent.Count != 0 ? "changed" : null,
            async n => { await Task.Yield(); sent.Add(n); return Ok; });
        Require(!result.IsSuccess && result.Message.Contains("H04") && sent.SequenceEqual([0]), $"{key} missed readiness change");
    }

    private static async Task VerifyFailure(string key, bool continueAfterFailure)
    {
        foreach (var failure in new[] { "validation", "response", "throw", "faulted task" })
        {
            var sent = new List<int>();
            var result = await CMonitorLaserBatch.RunAsync(Targets, key,
                n => n == 3 && failure == "validation" ? "unavailable" : null,
                n =>
                {
                    sent.Add(n);
                    if (n != 3) return Task.FromResult(Ok);
                    return failure switch
                    {
                        "throw" => throw new InvalidOperationException("mock send"),
                        "faulted task" => Task.FromException<ST_DEVICE_COMMAND_RESULT>(new IOException("mock I/O")),
                        _ => Task.FromResult(new ST_DEVICE_COMMAND_RESULT(false, "rejected"))
                    };
                });
            int[] expected = failure == "validation"
                ? (continueAfterFailure ? [0, 7] : [])
                : (continueAfterFailure ? [0, 3, 7] : [0, 3]);
            Require(!result.IsSuccess && result.Message.Contains("H04") && sent.SequenceEqual(expected),
                $"{key} {failure}: sent [{string.Join(",", sent)}], result {result.Message}");
        }
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException($"Monitor LASER: {detail}");
    }
}
