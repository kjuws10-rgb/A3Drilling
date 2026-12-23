using System.Globalization;
using System.IO;
using Drilling.Common.Station;
using Drilling.File.Script;

internal static class MofTimingTests
{
    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("mof-timing-");
        try
        {
            foreach (var mode in new[] { "Standard", "BufferedRun" })
            foreach (var automatic in new[] { false, true })
            {
                var files = new CAutomation1ScriptFile(Path.Combine(dir.FullName, mode, automatic.ToString()));
                var folder = automatic ? mode : mode == "Standard" ? "ManualMOF/Standard" : "ManualMOF/Buffered";
                var slow = Model(10, 1500, automatic);
                var fast = Model(80, 1500, automatic);
                var reference = Model(80, 40000, automatic);
                var first = files.Build(slow, folder).HeadScripts.Single();
                var timing = first.MofTiming!;
                timing.RequireRunnable(10);
                Block(() => timing.RequireRunnable(80), "STAGE_SPEED");
                if (automatic)
                {
                    // Same script, changed Stage speed. Re-evaluate the actual saved travel and delays.
                    var replay = files.LoadLatest(fast, mode).HeadScripts.Single().MofTiming!;
                    Block(() => replay.RequireRunnable(80), "추종 시간 부족");
                    try
                    {
                        files.LoadLatest(reference, mode);
                        throw new Exception("Reused a stale low-speed script.");
                    }
                    catch (InvalidDataException ex) when (ex.Message.Contains("Jump")) { }
                }

                var bad = files.Build(fast, folder).HeadScripts.Single();
                if (!File.Exists(bad.FilePath)) throw new Exception("Diagnostic script missing.");
                var check = bad.MofTiming!;
                Block(() => check.RequireRunnable(80), "H02");
                if (Math.Abs(check.AvailableMs - 76.8) > 0.001 || Math.Abs(check.MinRowMs - 156.16) > 0.001
                    || check.LagMm <= 55) throw new Exception(check.Summary);
                var better = files.Build(reference, folder).HeadScripts.Single();
                better.MofTiming!.RequireRunnable(80);
                if (!PathCommands(bad).SequenceEqual(PathCommands(better))) throw new Exception("Motion or gates changed.");
                if (automatic && PathCommands(bad).Any(line => line.Contains("GalvoLaser.On")))
                    throw new Exception("Unexpected gate on.");
                Console.WriteLine($"PASS {folder} · {check.Summary}");
            }
            CheckZeroAndTruncated(dir.FullName);
            var sim = new CAutomation1ScriptFile(dir.FullName).Build(MofAuxTests.Model(simulator: true), "Standard");
            if (sim.HeadScripts.Any(h => h.MofTiming != null)) throw new Exception("Simulator has no AUX.");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static void CheckZeroAndTruncated(string root)
    {
        var files = new CAutomation1ScriptFile(Path.Combine(root, "zero"));
        var model = Model(80, 1500, true);
        var head = model.HeadPlans.Single();
        var p = new Dictionary<string, string>(model.Parameters) { ["H02_LASER_ON_DELAY"] = "750" };
        var shots = head.Shots.Take(2).Select((s, i) => s with
        {
            ScannerGx = i * 10, EncoderWaitPosition = -i * 160000, ScannerGy = 0
        }).ToArray();
        var zero = model with { Parameters = p, HeadPlans = [head with { Shots = shots }] };
        var built = files.Build(zero, "Standard").HeadScripts.Single();
        // The first row has no explicit wait. A later 10 mm gap must not erase its 60 mm overrun.
        var timing = built.MofTiming!;
        if (!timing.ExceedsWindow || timing.AvailableMs != 125) throw new Exception(timing.Summary);
        var text = File.ReadAllText(built.FilePath);
        File.WriteAllText(built.FilePath, text[..text.IndexOf("GalvoEncoderScaleFactorSet(GX2, 0)", StringComparison.Ordinal)]);
        var cut = files.LoadLatest(zero, "Standard").HeadScripts.Single().MofTiming!;
        Block(() => cut.RequireRunnable(80), "해제 명령 누락");
        Console.WriteLine("PASS MOF zero-distance first row, transient overrun and missing scale release");
    }

    private static IEnumerable<string> PathCommands(ST_HEAD_SCRIPT_RESULT script) =>
        File.ReadLines(script.FilePath).Where(s => s.StartsWith("Move") || s.StartsWith("wait(") || s.StartsWith("Galvo"));

    private static ST_PROCESS_MODEL Model(int speed, int jump, bool automatic)
    {
        var model = MofAuxTests.Model(automatic);
        var p = new Dictionary<string, string>(model.Parameters)
        {
            ["HEAD_COUNT"] = "2", ["H02_USE"] = "ON", ["STAGE_SPEED"] = speed.ToString(CultureInfo.InvariantCulture),
            ["H02_X_AXIS"] = "GX2", ["H02_Y_AXIS"] = "GY2", ["H02_ENCODER_AXIS"] = "GX2",
            ["H02_SCANNER_XY_FLIP"] = "ON", ["H02_SCANNER_X_FLIP"] = "OFF",
            ["H02_ENCODER_SCALE"] = "-16000", ["H02_ENCODER_FEEDBACK_FLIP"] = "ON",
            ["H02_SCAN_FIELD_HEIGHT_Y"] = "55", ["H02_SCAN_FIELD_WIDTH_X"] = "110",
            ["H02_LASER_ON_DELAY"] = "0.8", ["H02_LASER_OFF_DELAY"] = "0.2", ["AUTORUN_MOF_LASER_ON_OFF"] = "OFF"
        };
        var original = model.HeadPlans.Single();
        // 105 mm out and back, 16 pulses per row, 6.144 mm of Stage travel between rows.
        var shots = Enumerable.Range(0, 16 * 16).Select(i => original.Shots[0] with
        {
            HeadNo = 2, SequenceNo = i + 1, ScannerGx = 120 + i / 16 * 6.144, ScannerGy = -52.5 + i % 16 * 7,
            EncoderWaitPosition = -(120 * 16000 + i / 16 * 98304)
        }).ToArray();
        var head = original with { HeadNo = 2, TaskNo = 2, ScriptFileName = "PROCESS_H02.ascript",
            JumpSpeed = jump, Shots = shots, ScannerXRampRate = jump == 1500 ? 0 : 17500000,
            ScannerYRampRate = jump == 1500 ? 0 : 17500000 };
        return model with { HeadPlans = [head], Parameters = p };
    }

    private static void Block(Action action, string reason)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error.Message.Contains(reason)) { return; }
        throw new Exception($"Expected rejection: {reason}");
    }
}
