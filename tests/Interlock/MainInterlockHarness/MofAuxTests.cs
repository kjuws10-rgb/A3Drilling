using System.Globalization;
using System.IO;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;
using Drilling.Common.Station;
using Drilling.File.JHMI;
using Drilling.File.Script;

internal static class MofAuxTests
{
    public static void Run(string config)
    {
        var root = Directory.CreateTempSubdirectory("a3-mof-aux-");
        try
        {
            CheckConfig(config, root);
            var writer = new CAutomation1ScriptFile(root.FullName);
            foreach (var automatic in new[] { true, false })
            foreach (var buffered in new[] { false, true })
            {
                var folder = automatic ? (buffered ? "BufferedRun" : "Standard")
                    : (buffered ? "ManualMOF/Buffered" : "ManualMOF/Standard");
                string[] Generate(ST_PROCESS_MODEL model)
                {
                    var file = writer.Build(model, folder).HeadScripts.Single();
                    var lines = File.ReadAllLines(file.FilePath);
                    Require(!lines.Contains("CommandQueueStop()") && lines.Contains("program") != buffered, folder);
                    Require(lines[^1] == (buffered ? "WaitForMotionDone([GX1,GY1])" : "end"), $"{folder} termination");
                    return lines;
                }

                var positive = Model(automatic);
                var negative = Model(automatic, headFlip: "OFF");
                var head = positive.HeadPlans.Single();
                Require(head.Shots.Select(s => s.EncoderWaitPosition).SequenceEqual(new double[] { -30000, -90000 })
                    && head.Shots.SequenceEqual(negative.HeadPlans.Single().Shots), "FLIP changed the coordinate plan.");
                var on = Generate(positive);
                var off = Generate(negative);
                CheckWaits(on, true);
                CheckWaits(off, false);
                CheckWaits(Generate(Model(automatic, headFlip: null)), true);
                CheckWaits(Generate(Model(automatic, headFlip: null, commonFlip: "OFF")), false);
                CheckWaits(Generate(Model(automatic, commonFlip: "OFF")), true);
                Require(on.Where(IsMove).SequenceEqual(off.Where(IsMove)), "FLIP changed the scanner path.");

                // Legacy settings may still include a shared scale. Only the head controls MOF.
                Require(on.Contains(ScaleCommand("GX1", 1000)), "head-only scale lost");
                var mixed = Model(automatic, legacyScale: "16000");
                Require(mixed.HeadPlans.Single().Shots.SequenceEqual(head.Shots), $"{folder} legacy scale changed shots");
                var legacy = Generate(mixed);
                Require(legacy.Contains(ScaleCommand("GX1", 1000)), $"{folder} legacy scale overrode H01");
                CheckWaits(legacy, true);
                Require(on.Where(IsMove).SequenceEqual(legacy.Where(IsMove)), $"{folder} legacy scale changed scanner path");
                if (automatic)
                {
                    Require(writer.LoadLatest(positive, folder).MofReadyRunId > 0, "retiring shared key invalidated replay");
                    try
                    {
                        writer.LoadLatest(Model(automatic, headScale: "12000"), folder);
                        throw new Exception("stale head scale replayed");
                    }
                    catch (InvalidDataException ex) when (ex.Message.Contains("H01_ENCODER_SCALE") && ex.Message.Contains("DoReady")) { }
                }

                var fallback = Generate(Model(automatic, headScale: null, legacyScale: "1000"));
                Require(fallback.Contains(ScaleCommand("GX1", 16000)), $"{folder} missing head scale");
                CheckWaits(fallback, true, 16000);
                var changed = Generate(Model(automatic, headFlip: "OFF", headScale: "-12000"));
                Require(changed.Contains(ScaleCommand("GX1", -12000)), $"{folder} lost signed H01 scale");
                CheckWaits(changed, false, 12000);
                Require(off.Where(IsMove).SequenceEqual(changed.Where(IsMove)), $"{folder} scale changed scanner path");

                var origin = head.Shots[0] with { EncoderWaitPosition = 0, ScannerGy = 0 };
                var zero = Generate(positive with { HeadPlans = [head with { Shots = [origin] }] });
                Require(!zero.Any(IsAux), "Zero must not produce an AUX wait.");
                var sim = Generate(Model(automatic, simulator: true));
                Require(!sim.Any(IsAux) && sim.Count(line => line == "wait(false, 5)") == 2, "Simulator waits changed.");
            }
            Console.WriteLine("PASS MOF AUX config, AUTO/manual standard/buffered, startup/transition/shots, FLIP precedence, zero and simulator");
            Console.WriteLine("PASS MOF per-head scale, ignored legacy scale, signed factor, fallback, AUX waits and unchanged scanner path");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckConfig(string config, DirectoryInfo root)
    {
        File.Copy(Path.Combine(config, "JHMI_SETTING.csv"), Path.Combine(root.FullName, "JHMI_SETTING.csv"));
        var path = Path.Combine(root.CreateSubdirectory("Setting").FullName, "Setting.csv");
        File.Copy(Path.Combine(config, "Setting", "Setting.csv"), path);
        var saved = File.ReadAllLines(path);
        var options = new CSettingFile(root.FullName).Load(EN_SETTING_TAB.Option);
        Require(options.Single(p => p.Key == "STAGE_SCAN_DIRECTION_Y").Value == "-1", "Expected negative Stage Y.");
        foreach (var prefix in Enumerable.Range(1, 8).Select(n => $"H{n:00}").Prepend("SCAN"))
        {
            var key = $"{prefix}_ENCODER_FEEDBACK_FLIP";
            var item = options.Single(p => p.Key == key);
            // The common fallback can be OFF. Explicit H01..H08 settings take precedence.
            var expected = prefix == "SCAN" ? "OFF" : "ON";
            Require(item.Use && item.Value == expected && item.DefaultValue == "ON" && saved.Contains($"OPTION,{key},{expected}"), key);
        }

        Require(!options.Any(p => p.Key == "SCAN_ENCODER_SCALE"), "Retired scale exposed in settings.");
        var single = Model();
        var parameters = new Dictionary<string, string>(single.Parameters, StringComparer.OrdinalIgnoreCase);
        foreach (var item in options.Where(p => p.Use)) parameters[item.Key] = item.Value;
        parameters["AUTOMATION1_SIMULATOR_USE"] = "OFF";
        parameters["HEAD_COUNT"] = "8";
        var plans = Enumerable.Range(1, 8).Select(n =>
        {
            var scale = options.Single(p => p.Key == $"H{n:00}_ENCODER_SCALE" && p.Use).Value;
            var head = Model(headScale: scale).HeadPlans.Single();
            return head with
            {
                HeadNo = n, AutomationNo = (n - 1) / 4, TaskNo = (n - 1) % 4 + 1, ScriptFileName = $"PROCESS_H{n:00}.ascript",
                Shots = head.Shots.Select(shot => shot with { HeadNo = n }).ToArray()
            };
        }).ToArray();
        var model = single with { HeadPlans = plans, Parameters = parameters };
        var files = new CAutomation1ScriptFile(Path.Combine(root.FullName, "EightHeads"));
        var built = files.Build(model, "BufferedRun");
        var loaded = files.LoadLatest(model, "BufferedRun");
        Require(loaded.HeadScripts.Count == 8 && loaded.MofReadyRunId == built.MofReadyRunId, "8 head replay");
        foreach (var script in loaded.HeadScripts)
        {
            var lines = File.ReadAllLines(script.FilePath);
            var waits = lines.Where(IsAux).ToArray();
            var axis = parameters[$"H{script.HeadNo:00}_ENCODER_AXIS"];
            var countsPerMm = double.Parse(parameters[$"H{script.HeadNo:00}_ENCODER_SCALE"], CultureInfo.InvariantCulture);
            Require(lines.Contains(ScaleCommand(axis, countsPerMm)), $"Scale {axis}");
            var lastWait = (90 * Math.Abs(countsPerMm)).ToString("0.######", CultureInfo.InvariantCulture);
            Require(waits.Length >= 2 && waits.All(line => line.StartsWith($"wait(StatusGetAxisItem({axis}, AxisStatusItem.AuxiliaryFeedback) >= ", StringComparison.Ordinal))
                && waits[^1].EndsWith($">= {lastWait})", StringComparison.Ordinal), $"AUX {axis}");
        }
        Console.WriteLine("PASS H01-H08 configured axes and buffered replay");
    }

    // Two one-shot cells. With 10 mm jumps, 30 and 90 mm yield two leading waits,
    // both shot waits and five intermediate waits across a gap larger than 110/2 mm.
    internal static ST_PROCESS_MODEL Model(bool automatic = true, string? headFlip = "ON",
        string commonFlip = "ON", bool simulator = false, string? headScale = "1000", string? legacyScale = null)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HEAD_COUNT"] = "1", ["H01_USE"] = "ON", ["MAX_CELL_NUMBER"] = "2",
            ["GLASS_SIZE_X"] = "200", ["GLASS_SIZE_Y"] = "200", ["PIXEL_SIZE"] = "0.1",
            ["AK_MARGIN_X"] = "0", ["AK_MARGIN_Y"] = "0", ["H01_AK_POSITION_X"] = "10",
            ["MODEL1_NUM_OF_PIXEL_X"] = "1", ["MODEL1_NUM_OF_PIXEL_Y"] = "1", ["MODEL1_PITCH"] = "1",
            ["SPLITED_BEAM_COUNT"] = "1", ["CELL1_ALIGN_TO_1ST_PIXEL_X"] = "10", ["CELL2_ALIGN_TO_1ST_PIXEL_X"] = "10",
            ["CELL1_ALIGN_TO_1ST_PIXEL_Y"] = "30", ["CELL2_ALIGN_TO_1ST_PIXEL_Y"] = "90",
            ["H01_X_AXIS"] = "GX1", ["H01_Y_AXIS"] = "GY1", ["H01_ENCODER_AXIS"] = "GX1",
            ["H01_SCAN_FIELD_WIDTH_X"] = "110",
            ["STAGE_SCAN_DIRECTION_Y"] = "-1", ["SCAN_START_JUMP_STEP"] = "10",
            ["SCAN_ENCODER_FEEDBACK_FLIP"] = commonFlip, ["AUTOMATION1_SIMULATOR_USE"] = simulator ? "ON" : "OFF"
        };
        if (headFlip != null) settings["H01_ENCODER_FEEDBACK_FLIP"] = headFlip;
        if (headScale != null) settings["H01_ENCODER_SCALE"] = headScale;
        if (legacyScale != null) settings["SCAN_ENCODER_SCALE"] = legacyScale;
        var plan = automatic ? CShotCoordinatePlanBuilder.Build(settings) : CShotCoordinatePlanBuilder.BuildManualMof(settings);
        var head = new ST_HEAD_PROCESS_PLAN(1, 1, 200, 1, 900, 1500, 100, 100, 100, 10, 100, 0, plan.Shots);
        return new ST_PROCESS_MODEL("P", "R", "G", "L", [head], settings, DateTimeOffset.UtcNow) { IsAutoRun = automatic };
    }

    private static bool IsAux(string line) => line.Contains("AxisStatusItem.AuxiliaryFeedback", StringComparison.Ordinal);
    private static bool IsMove(string line) => line.StartsWith("MoveRapid(", StringComparison.Ordinal);

    private static string ScaleCommand(string axis, double countsPerMm) =>
        FormattableString.Invariant($"GalvoEncoderScaleFactorSet({axis}, ParameterGetAxisValue({axis}, AxisParameter.CountsPerUnit) / {countsPerMm:0.######})");

    private static void CheckWaits(string[] script, bool positive, int countsPerMm = 1000)
    {
        string comparison = positive ? ">= " : "<= -";
        var expected = Enumerable.Range(1, 9).Select(i =>
            $"wait(StatusGetAxisItem(GX1, AxisStatusItem.AuxiliaryFeedback) {comparison}{i * 10 * countsPerMm})");
        Require(script.Where(IsAux).SequenceEqual(expected), $"Wrong AUX wait sequence ({comparison}): {string.Join(", ", script.Where(IsAux))}");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
