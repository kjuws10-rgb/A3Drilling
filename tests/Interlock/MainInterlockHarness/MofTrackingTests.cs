using System.IO;
using Drilling.Common.Managers;
using Drilling.Common.Station;
using Drilling.Common.Recipe;
using Drilling.File.Script;

internal static class MofTrackingTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("mof-tracking-");
        try
        {
            foreach (var automatic in new[] { true, false })
            foreach (var buffered in new[] { false, true })
            {
                var mode = automatic ? (buffered ? "BufferedRun" : "Standard")
                    : (buffered ? "ManualMOF/Buffered" : "ManualMOF/Standard");
                var files = new CAutomation1ScriptFile(root.FullName);
                var seed = MofAuxTests.Model(automatic);
                var model = seed with
                {
                    Parameters = new Dictionary<string, string>(seed.Parameters)
                    {
                        ["STAGE_SPEED"] = "100", ["H01_SCAN_FIELD_HEIGHT_Y"] = "0.3",
                        ["SCAN_MOTION_UPDATE_RATE"] = "100", [CSettingManager.AutoRunMofLaserKey] = "OFF",
                        ["H01_LASER_ON_DELAY"] = "0.8", ["H01_LASER_OFF_DELAY"] = "0.2"
                    }
                };

                // 1.01 ms advances Stage by 0.101 mm. Each isolated shot fits the 0.15 mm budget.
                var built = files.Build(model, mode);
                var path = built.HeadScripts.Single().FilePath;
                var script = File.ReadAllLines(path);
                Require(script.Any(line => line.Contains("GalvoLaser.On)")) == !automatic, "unexpected laser mode");
                Require(script.Contains("MoveDelay([GX1], 0.8)") && script.Contains("MoveDelay([GX1], 0.2)")
                    && script.Contains("MoveDelay([GX1,GY1], 0.01)"), "missing laser or shot delay");
                var reset = Array.IndexOf(script, "GalvoEncoderScaleFactorSet(GX1, 0)");
                Require(reset >= 0 && reset < Array.FindIndex(script, line => line.StartsWith("MoveRapid(")),
                    "stale encoder scale must be reset before centering");
                if (automatic)
                {
                    Require(files.LoadLatest(model, mode).MofReadyRunId == built.MofReadyRunId, "valid replay");
                    ExpectLag(() => files.LoadLatest(Set(model, "STAGE_SPEED", "200"), mode));
                    ExpectInvalid(() => files.LoadLatest(Set(model, "H01_ENCODER_SCALE", "2000"), mode));
                    File.WriteAllLines(path, script.Where((_, i) => i != reset));
                    ExpectInvalid(() => files.LoadLatest(model, mode));
                    File.WriteAllLines(path, script);
                    Require(files.LoadLatest(model, mode).MofReadyRunId == built.MofReadyRunId, "restored replay");
                }

                var head = model.HeadPlans.Single();
                var first = head.Shots[0];
                // Use the observed pitch and transverse span without copying the field file.
                // At 100 mm/s the Stage moves 1.536 mm every 15.36 ms. The scanner cannot
                // traverse the line and return in that interval even when emission is suppressed.
                var rows = new List<ST_HEAD_SHOT_POINT>();
                for (var n = 0; n < 3; n++)
                for (var j = 0; j < 61; j++)
                {
                    var distance = 30 + n * 1.536;
                    rows.Add(first with { SequenceNo = rows.Count + 1, ScannerGx = -distance,
                        ScannerGy = -37 + j * 1.53, EncoderWaitPosition = -distance * 1000 });
                }
                var sample = Set(Set(model, "H01_SCANNER_XY_FLIP", "ON"), "H01_SCAN_FIELD_HEIGHT_Y", "55")
                    with { HeadPlans = [head with { Shots = rows.ToArray() }] };
                ExpectLag(() => files.Build(sample, mode));
                if (automatic)
                {
                    var slow = Set(sample, "STAGE_SPEED", "1");
                    files.Build(slow, mode);
                    files.LoadLatest(slow, mode);
                    ExpectLag(() => files.LoadLatest(sample, mode));
                    try
                    {
                        files.LoadLatest(Set(slow, "H01_SCAN_FIELD_WIDTH_X", "100"), mode);
                        throw new InvalidOperationException("Replayed an out-of-field file.");
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("GY 목표")) { }
                }
                Console.WriteLine($"PASS {mode} three 61-point rows, 1.536 mm pitch, 100 mm/s overrun");

                // Two co-located shots overflow even with the AUTO laser suppressed. A 75-count
                // gap absorbs part of the first delay so the second shot fits again.
                ST_PROCESS_MODEL Pair(double gapCounts, double jumpMm) => model with
                {
                    HeadPlans = [head with { Shots = [first, first with
                    {
                        SequenceNo = first.SequenceNo + 1, ScannerGx = first.ScannerGx + jumpMm,
                        EncoderWaitPosition = first.EncoderWaitPosition - gapCounts
                    }] }]
                };
                ExpectLag(() => files.Build(Pair(0, 0), mode));
                var zero = first with { EncoderWaitPosition = 0, ScannerGx = 0, ScannerGy = 0 };
                var atOrigin = model with { HeadPlans = [head with { Shots = [zero, zero with { SequenceNo = 2 }] }] };
                ExpectLag(() => files.Build(atOrigin, mode));
                ExpectInvalid(() => files.Build(Set(model, "STAGE_SPEED", "0"), mode));
                foreach (var flip in new[] { false, true })
                {
                    var narrow = Set(Set(model, "H01_SCANNER_XY_FLIP", flip ? "ON" : "OFF"), "STAGE_SPEED", "0.5");
                    ST_PROCESS_MODEL Edge(double mm) => narrow with { HeadPlans = [head with { Shots =
                        [first with { ScannerGx = flip ? -30 : mm, ScannerGy = flip ? mm : 30 }] }] };
                    files.Build(Edge(55), mode);
                    files.Build(Edge(-55), mode);
                    foreach (var value in new[] { 55.042, -55.003 })
                    {
                        try { files.Build(Edge(value), mode); }
                        catch (InvalidOperationException ex) when (ex.Message.Contains(flip ? "GY 목표" : "GX 목표")
                            && ex.Message.Contains("할당 폭")) { continue; }
                        throw new InvalidOperationException("Corrected transverse point outside the scan field was accepted.");
                    }
                }
                files.Build(Pair(75, 0), mode);
                Console.WriteLine($"PASS {mode} origin, invalid Stage speed, XY swap, ±55 boundary and out-of-field targets");

                // Isolate the 6 mm rapid at 1500 mm/s. Its 4 ms cost contributes 0.08 mm
                // at 20 mm/s and 0.40 mm at 100 mm/s, independently of the laser delays.
                var jump = Set(Set(Pair(0, 6), "H01_LASER_ON_DELAY", "0"), "H01_LASER_OFF_DELAY", "0");
                files.Build(Set(jump, "STAGE_SPEED", "20"), mode);
                ExpectLag(() => files.Build(jump, mode));
                Console.WriteLine($"PASS {mode} MOF tracking budget, shot delays, gap absorption and rapid travel"
                    + (automatic ? ", suppressed laser and stored script validation" : ""));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static ST_PROCESS_MODEL Set(ST_PROCESS_MODEL model, string key, string value) =>
        model with { Parameters = new Dictionary<string, string>(model.Parameters) { [key] = value } };

    private static void ExpectLag(Action action)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("H01") && ex.Message.Contains("추종 지연")) { return; }
        throw new InvalidOperationException("MOF tracking overrun was accepted");
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message.Contains("H01") && ex.Message.Contains("DoReady")) { return; }
        throw new InvalidOperationException("Incompatible saved MOF script was accepted");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException("MOF tracking: " + detail);
    }
}
