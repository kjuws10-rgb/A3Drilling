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
                    Require(lines.Contains("CommandQueueStop()") == buffered && lines.Contains("program") != buffered, folder);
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

                var origin = head.Shots[0] with { EncoderWaitPosition = 0, ScannerGy = 0 };
                var zero = Generate(positive with { HeadPlans = [head with { Shots = [origin] }] });
                Require(!zero.Any(IsAux), "Zero must not produce an AUX wait.");
                var sim = Generate(Model(automatic, simulator: true));
                Require(!sim.Any(IsAux) && sim.Count(line => line == "wait(false, 5)") == 2, "Simulator waits changed.");
            }
            Console.WriteLine("PASS MOF AUX config, AUTO/manual standard/buffered, startup/transition/shots, FLIP precedence, zero and simulator");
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
            Require(item.Use && item.Value == "ON" && item.DefaultValue == "ON" && saved.Contains($"OPTION,{key},ON"), key);
        }

        var single = Model();
        var parameters = new Dictionary<string, string>(single.Parameters, StringComparer.OrdinalIgnoreCase);
        foreach (var item in options.Where(p => p.Use)) parameters[item.Key] = item.Value;
        parameters["AUTOMATION1_SIMULATOR_USE"] = "OFF";
        parameters["HEAD_COUNT"] = "8";
        var plans = Enumerable.Range(1, 8).Select(n => single.HeadPlans.Single() with
        {
            HeadNo = n, AutomationNo = (n - 1) / 4, TaskNo = (n - 1) % 4 + 1, ScriptFileName = $"PROCESS_H{n:00}.ascript",
            Shots = single.HeadPlans.Single().Shots.Select(shot => shot with
            {
                HeadNo = n,
                ScannerGx = CScannerAxisTransform.Read(parameters, n).Apply(shot.ScannerGx, shot.ScannerGy).X,
                ScannerGy = CScannerAxisTransform.Read(parameters, n).Apply(shot.ScannerGx, shot.ScannerGy).Y
            }).ToArray()
        }).ToArray();
        var model = single with { HeadPlans = plans, Parameters = parameters };
        var files = new CAutomation1ScriptFile(Path.Combine(root.FullName, "EightHeads"));
        var built = files.Build(model, "BufferedRun");
        var loaded = files.LoadLatest(model, "BufferedRun");
        Require(loaded.HeadScripts.Count == 8 && loaded.MofReadyRunId == built.MofReadyRunId, "8 head replay");
        foreach (var script in loaded.HeadScripts)
        {
            var waits = File.ReadLines(script.FilePath).Where(IsAux).ToArray();
            var axis = parameters[$"H{script.HeadNo:00}_ENCODER_AXIS"];
            Require(waits.Length >= 2 && waits.All(line => line.StartsWith($"wait(StatusGetAxisItem({axis}, AxisStatusItem.AuxiliaryFeedback) >= ", StringComparison.Ordinal))
                && waits[^1].EndsWith(">= 90000)", StringComparison.Ordinal), $"AUX {axis}");
        }
        Console.WriteLine("PASS H01-H08 configured axes and buffered replay");
    }

    // Two one-shot cells. With 10 mm jumps, 30 and 90 mm yield two leading waits,
    // both shot waits and five intermediate waits across a gap larger than 110/2 mm.
    internal static ST_PROCESS_MODEL Model(bool automatic = true, string? headFlip = "ON",
        string commonFlip = "ON", bool simulator = false)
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
            ["H01_SCAN_FIELD_WIDTH_X"] = "110", ["H01_ENCODER_SCALE"] = "1000",
            ["STAGE_SPEED"] = "100", ["H01_SCAN_FIELD_HEIGHT_Y"] = "55",
            ["STAGE_SCAN_DIRECTION_Y"] = "-1", ["SCAN_START_JUMP_STEP"] = "10",
            ["SCAN_ENCODER_FEEDBACK_FLIP"] = commonFlip, ["AUTOMATION1_SIMULATOR_USE"] = simulator ? "ON" : "OFF"
        };
        if (headFlip != null) settings["H01_ENCODER_FEEDBACK_FLIP"] = headFlip;
        var plan = automatic ? CShotCoordinatePlanBuilder.Build(settings) : CShotCoordinatePlanBuilder.BuildManualMof(settings);
        var head = new ST_HEAD_PROCESS_PLAN(1, 1, 200, 1, 900, 1500, 100, 100, 100, 10, 100, 0, plan.Shots);
        return new ST_PROCESS_MODEL("P", "R", "G", "L", [head], settings, DateTimeOffset.UtcNow) { IsAutoRun = automatic };
    }

    private static bool IsAux(string line) => line.Contains("AxisStatusItem.AuxiliaryFeedback", StringComparison.Ordinal);
    private static bool IsMove(string line) => line.StartsWith("MoveRapid(", StringComparison.Ordinal);

    private static void CheckWaits(string[] script, bool positive)
    {
        string comparison = positive ? ">= " : "<= -";
        var expected = Enumerable.Range(1, 9).Select(i =>
            $"wait(StatusGetAxisItem(GX1, AxisStatusItem.AuxiliaryFeedback) {comparison}{i * 10000})");
        Require(script.Where(IsAux).SequenceEqual(expected), $"Wrong AUX wait sequence ({comparison}): {string.Join(", ", script.Where(IsAux))}");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
