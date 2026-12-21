using System.IO;
using Drilling.Common.Alarm;
using Drilling.Common.Automation;
using Drilling.File.JHMI;
using Drilling.Common.Managers;
using Drilling.Common.Station;
using Drilling.Common.Recipe;
using Drilling.File.Script;

internal static class MofTrackingTests
{
    private const string ScriptTitle = "// Laser Drilling Automation1 head process script";

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("mof-tracking-");
        try
        {
            CheckMultiHead(root);
            CheckEncoderScale(root);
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
                Require(script[0] == ScriptTitle && script[5].StartsWith("// MOF Ready: GlobalInteger[")
                    && !CMofScriptPath.IsHeld(path) && built.MofReadyRunId > 0, "valid script header changed");
                CMofScriptPath.RequireRunnable(path);
                if (buffered)
                    CBufferedCommandFeed.ValidateStageHeader(File.ReadAllBytes(path), built.HeadScripts.Single().TaskNo, built.MofReadyRunId);
                Require(script.Any(line => line.Contains("GalvoLaser.On)")) == !automatic, "unexpected laser mode");
                Require(script.Contains("MoveDelay([GX1], 0.8)") && script.Contains("MoveDelay([GX1], 0.2)")
                    && script.Contains("MoveDelay([GX1,GY1], 0.01)"), "missing laser or shot delay");
                var reset = Array.IndexOf(script, "GalvoEncoderScaleFactorSet(GX1, 0)");
                Require(reset >= 0 && reset < Array.FindIndex(script, line => line.StartsWith("MoveRapid(")),
                    "stale encoder scale must be reset before centering");
                if (automatic)
                {
                    Require(files.LoadLatest(model, mode).MofReadyRunId == built.MofReadyRunId, "valid replay");
                    ExpectReplayHold(files.LoadLatest(Set(model, "STAGE_SPEED", "200"), mode), "추종 지연");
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
                ExpectSavedLag(files.Build(sample, mode));
                if (automatic)
                {
                    var slow = Set(sample, "STAGE_SPEED", "1");
                    files.Build(slow, mode);
                    files.LoadLatest(slow, mode);
                    ExpectReplayHold(files.LoadLatest(sample, mode), "추종 지연");
                    ExpectReplayHold(files.LoadLatest(Set(slow, "H01_SCAN_FIELD_WIDTH_X", "100"), mode), "GY 목표");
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
                ExpectSavedLag(files.Build(Pair(0, 0), mode));
                var zero = first with { EncoderWaitPosition = 0, ScannerGx = 0, ScannerGy = 0 };
                var atOrigin = model with { HeadPlans = [head with { Shots = [zero, zero with { SequenceNo = 2 }] }] };
                ExpectSavedLag(files.Build(atOrigin, mode));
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
                        var edgeScript = files.Build(Edge(value), mode);
                        VerifySavedHold(edgeScript);
                        Require(edgeScript.UploadHold!.Details.Contains(flip ? "GY 목표" : "GX 목표")
                            && edgeScript.UploadHold.Details.Contains("할당 폭"), "missing transverse field hold");
                    }
                }
                files.Build(Pair(75, 0), mode);
                Console.WriteLine($"PASS {mode} origin, invalid Stage speed, XY swap, ±55 boundary and out-of-field targets");

                // Isolate the 6 mm rapid at 1500 mm/s. Its 4 ms cost contributes 0.08 mm
                // at 20 mm/s and 0.40 mm at 100 mm/s, independently of the laser delays.
                var jump = Set(Set(Pair(0, 6), "H01_LASER_ON_DELAY", "0"), "H01_LASER_OFF_DELAY", "0");
                files.Build(Set(jump, "STAGE_SPEED", "20"), mode);
                ExpectSavedLag(files.Build(jump, mode));
                Console.WriteLine($"PASS {mode} MOF tracking budget, shot delays, gap absorption and rapid travel"
                    + (automatic ? ", suppressed laser and stored script validation" : ""));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckEncoderScale(DirectoryInfo root)
    {
        var files = new CAutomation1ScriptFile(Path.Combine(root.FullName, "EncoderScale"));
        var legacy = MofAuxTests.Model();
        var current = MofAuxTests.Model(scanScale: "16000");
        var editedHead = MofAuxTests.Model(scanScale: "16000", headScale: "2000");
        Require(current.HeadPlans.Single().Shots.SequenceEqual(editedHead.HeadPlans.Single().Shots),
            "editing a shadowed head scale changed the scan plan");
        foreach (var mode in new[] { "Standard", "BufferedRun" })
        {
            // A file created with the old effective scale must not be reused by Process-only.
            var old = files.Build(legacy, mode);
            ExpectInvalid(() => files.LoadLatest(current, mode));
            Require(files.LoadLatest(legacy, mode).MofReadyRunId == old.MofReadyRunId, "legacy replay changed");
            var saved = files.Build(current, mode);
            Require(files.LoadLatest(editedHead, mode).MofReadyRunId == saved.MofReadyRunId,
                "head-only edit rejected a file using unchanged Scan Encoder Scale");
            ExpectInvalid(() => files.LoadLatest(MofAuxTests.Model(scanScale: "12000"), mode));
        }
        foreach (var bad in new[] { "", "invalid", "0", "-1000", "0.5", "1000001", "NaN", "Infinity" })
        {
            RejectBadScale(() => MofAuxTests.Model(scanScale: bad));
            RejectBadScale(() => MofAuxTests.Model(automatic: false, scanScale: bad));
            RejectBadScale(() => CAutomation1ScriptFile.PreviewMof(Set(current, "SCAN_ENCODER_SCALE", bad), true, default));
        }
        Console.WriteLine("PASS MOF common scale replay, stale scale rejection, ignored head-only edits and invalid shared values");

        static void RejectBadScale(Action action)
        {
            try { action(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("SCAN_ENCODER_SCALE")) { return; }
            throw new InvalidOperationException("Invalid SCAN_ENCODER_SCALE fell back to H01_ENCODER_SCALE.");
        }
    }

    private static void CheckMultiHead(DirectoryInfo root)
    {
        var seed = MofAuxTests.Model();
        var head = seed.HeadPlans.Single();
        var point = head.Shots[0] with { ScannerGx = 0, ScannerGy = 30 };
        var point2 = point with { HeadNo = 2, CellNo = 8, CellShotNo = 6, ScannerGx = 55.042,
            ReviewOffsetX = 0.042, FinalScannerOffsetX = 0.042 };
        var point3 = point with { HeadNo = 3 };
        var seed3 = seed with
        {
            Parameters = new Dictionary<string, string>(seed.Parameters)
            {
                ["HEAD_COUNT"] = "3", ["H02_USE"] = "ON", ["H03_USE"] = "ON",
                ["H02_SCAN_FIELD_HEIGHT_Y"] = "55", ["H02_SCAN_FIELD_WIDTH_X"] = "110",
                ["H01_SCAN_FIELD_HEIGHT_Y"] = "0.30", ["H03_SCAN_FIELD_HEIGHT_Y"] = "0.25",
                ["H02_ENCODER_SCALE"] = "1000", ["H03_ENCODER_SCALE"] = "1000",
                ["H02_X_AXIS"] = "GX2", ["H02_Y_AXIS"] = "GY2", ["H03_X_AXIS"] = "GX3", ["H03_Y_AXIS"] = "GY3",
            },
            HeadPlans = [
                head with { Shots = [point, point with { SequenceNo = 2 }] },
                head with { HeadNo = 2, TaskNo = 2, ScriptFileName = "H02.ascript", Shots = [point2] },
                head with { HeadNo = 3, TaskNo = 3, ScriptFileName = "H03.ascript", Shots = [point3, point3 with { SequenceNo = 2 }] }
            ]
        };
        var check = CAutomation1ScriptFile.PreviewMof(seed3, true, default);
        Require(check.Heads.Count == 3 && check.Bottleneck?.Head == 3 && check.Field?.Head == 2, "separate head limits");
        Require(check.Field!.ShotDetail.Contains("Cell 8 Shot 6") && check.Field.ShotDetail.Contains("Review +0.042")
            && check.Summary.Contains("42 µm"), "shot diagnostics");
        var bound = check.Bottleneck!.TimingLimit!.Value;
        Require(bound > 0 && bound < 100 && seed3.Parameters["STAGE_SPEED"] == "100", "speed must be read-only");
        CMofPreflight At(double v) => CAutomation1ScriptFile.PreviewMof(
            Set(seed3, "STAGE_SPEED", v.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)), true, default);
        Require(At(bound).Bottleneck == null && At(bound).Field != null && At(bound + 0.001).Bottleneck != null,
            "delays after the first wait must not be absorbed by the gap");
        Require(!root.EnumerateFileSystemInfos().Any(), "unexpected preview file");
        var files = new CAutomation1ScriptFile(root.FullName);
        var list = new CAlarmListFile(root.FullName);
        File.WriteAllText(list.FilePath, "CODE,GROUP,ID,LEVEL,CAUSE,SOLUTION,CIM_ADRESS\n" +
            "1206,DOREADY,SEQ_DOREADY_DOREADY_SCRIPT_BUILD_UPLOAD_NG,HEAVY,upload failure,original,\n");
        var standalone = CAutomation1ScriptFile.ExportMofReview(seed3, false, root.FullName, default);
        Require(standalone.Report.Failed && !Directory.Exists(Path.Combine(root.FullName, "BufferedRun")),
            "export altered AUTO history");
        VerifyReview(standalone.Directory, false);
        // A rejected new run must not fall back to this earlier valid manifest.
        var previous = files.Build(seed, "BufferedRun");
        Directory.SetCreationTimeUtc(Path.GetDirectoryName(previous.FilePath)!, DateTime.UtcNow.AddMinutes(-1));
        var review = files.Build(seed3, "BufferedRun");
        VerifySavedHold(review);
        Require(review.HeadScripts.Count == 3 && review.TotalShots == 5, "missing heads or shots");
        var hold = review.UploadHold!;
        Require(hold.Details.Contains("H01") && hold.Details.Contains("H02") && hold.Details.Contains("H03"),
            "build did not include every head");
        VerifyReview(hold.Directory, true);
        var unchanged = new CAlarmManager();
        unchanged.InitializeDefinitions(list);
        unchanged.SetSequenceFailure(CSequenceFailureException.Action(CSequenceActionIds.BuildUploadScript, new IOException("disk")));
        Require(unchanged.CurAlarm.Single().Message == "upload failure", "generic failure overwritten");
        Require(root.EnumerateFiles("PROCESS.txt", SearchOption.AllDirectories).Single().FullName == previous.FilePath,
            "published rejected build");
        ExpectReplayHold(files.LoadLatest(seed, "BufferedRun"), hold.Directory);
        File.Copy(previous.FilePath, Path.Combine(hold.Directory, "PROCESS.txt"));
        ExpectReplayHold(files.LoadLatest(seed, "BufferedRun"), hold.Directory);
        var legacyFolder = Directory.CreateDirectory(Path.Combine(hold.Directory, "MOF_REVIEW"));
        File.WriteAllText(Path.Combine(legacyFolder.FullName, "MOF_CHECK.txt"), "legacy");
        ExpectReplayHold(files.LoadLatest(seed, "BufferedRun"), hold.Directory);
        var next = files.Build(seed, "BufferedRun");
        Require(files.LoadLatest(seed, "BufferedRun").MofReadyRunId == next.MofReadyRunId, "new valid build blocked");
        // Older generators prepended a non-command token to the first line. Never reissue a run ID for it.
        var oldPath = next.HeadScripts.Single().FilePath;
        File.WriteAllText(oldPath, "[UPLOAD_HOLD] :: DO NOT RUN " + File.ReadAllText(oldPath));
        Require(CMofScriptPath.IsHeld(oldPath), "lost old hold marker");
        RejectReview(() => CMofScriptPath.RequireRunnable(oldPath));
        var oldBytes = File.ReadAllBytes(oldPath);
        RejectReview(() => CBufferedCommandFeed.ValidateStageHeader(oldBytes, 1, next.MofReadyRunId));
        RejectReview(() => { using var feed = new CBufferedCommandFeed(oldBytes, 5); });
        ExpectReplayHold(files.LoadLatest(seed, "BufferedRun"), Path.GetDirectoryName(oldPath)!);

        // A width failure on H02 must prevent copying H01 even when the laser mode changes.
        var wide = Set(Set(Set(seed3, "STAGE_SPEED", "1"), "H02_SCAN_FIELD_WIDTH_X", "120"),
            CSettingManager.AutoRunMofLaserKey, "ON");
        var saved = files.Build(wide, "BufferedRun");
        Require(saved.UploadHold == null && saved.MofReadyRunId > 0, "expected valid multi-head set");
        var laserOff = Set(wide, CSettingManager.AutoRunMofLaserKey, "OFF");
        var narrow = Set(laserOff, "H02_SCAN_FIELD_WIDTH_X", "110");
        ExpectReplayHold(files.LoadLatest(narrow, "BufferedRun"), "H02");
        var replay = Path.Combine(Path.GetDirectoryName(saved.FilePath)!, "ReplayLaserOff");
        Require(!Directory.Exists(replay), "partial replay copy on hold");
        var accepted = files.LoadLatest(laserOff, "BufferedRun");
        Require(accepted.UploadHold == null && accepted.MofReadyRunId == saved.MofReadyRunId
            && accepted.HeadScripts.Count == 3 && Directory.Exists(replay), "valid laser-off replay lost");
        Console.WriteLine("PASS held .ascript set, no review report or fallback, copy/queue blocked, valid rebuild and replay accepted");

        void VerifyReview(string folder, bool buffered)
        {
            Require(Directory.GetFiles(folder, "*.ascript").Length == 3 &&
                Directory.GetFileSystemEntries(folder).Length == 3 &&
                !Path.GetFileName(folder).StartsWith("MOF_REVIEW", StringComparison.OrdinalIgnoreCase),
                "expected only head scripts, without a review directory or report");
            foreach (var plan in seed3.HeadPlans)
            {
                var path = Path.Combine(folder, plan.ScriptFileName);
                var lines = File.ReadAllLines(path);
                VerifyHeldHeader(lines);
                Require(lines.Any(l => l.StartsWith("// MoveRapid("))
                    && lines.Contains($"// Head=H{plan.HeadNo:00}")
                    && lines.Contains(buffered ? "// CommandQueueStop()" : "// end"), "missing script commands");
                RejectReview(() => CMofScriptPath.RequireRunnable(path));
                var copy = Path.Combine(root.FullName, "copied.ascript");
                File.WriteAllText(copy, "\r\n // copied\r\n   \uFEFF " + File.ReadAllText(path));
                Require(CMofScriptPath.IsHeld(copy), "copy lost its hold marker");
                RejectReview(() => CMofScriptPath.RequireRunnable(copy));
                var bytes = File.ReadAllBytes(copy);
                RejectReview(() => CBufferedCommandFeed.ValidateStageHeader(bytes, plan.TaskNo, 1));
                RejectReview(() => { using var feed = new CBufferedCommandFeed(bytes, 5); });
                File.Delete(copy);
            }
            Require(!Directory.GetFiles(folder, "*.building").Any() && !File.Exists(Path.Combine(folder, "PROCESS.txt")),
                "partial files or runnable manifest");
        }

        static void RejectReview(Action attempt)
        {
            try { attempt(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("검토")) { return; }
            throw new Exception("review upload allowed");
        }
    }

    private static void VerifyHeldHeader(string[] lines)
    {
        Require(lines.All(line => line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)),
            "offline copy contains an active command");
        Require(lines[0] == ScriptTitle && lines[5].StartsWith(CMofScriptPath.UploadHoldMarker, StringComparison.Ordinal)
            && lines[5].StartsWith("// ") && lines[5].Contains("DO NOT RUN") && lines[5].Contains("DoReady")
            && lines[5].All(c => c >= ' ' && c <= '~')
            && lines.Count(line => line.StartsWith(CMofScriptPath.UploadHoldMarker, StringComparison.Ordinal)) == 1
            && !lines.Any(line => line.Contains("[UPLOAD_HOLD]") || line.StartsWith("// MOF Ready:")),
            "invalid review header or runnable readiness marker");
    }

    private static void VerifySavedHold(ST_SCRIPT_BUILD_RESULT result)
    {
        Require(result.UploadHold is not null && result.MofReadyRunId == 0 && File.Exists(result.FilePath)
            && result.HeadScripts.Count != 0, "local script set missing or ready for transfer");
        foreach (var head in result.HeadScripts)
        {
            var lines = File.ReadAllLines(head.FilePath);
            Require(head.FilePath.EndsWith(".ascript") && lines.Length == head.TotalLines
                && CMofScriptPath.IsHeld(head.FilePath), "script path, line count or marker changed");
            VerifyHeldHeader(lines);
        }
    }

    private static void ExpectSavedLag(ST_SCRIPT_BUILD_RESULT result)
    {
        VerifySavedHold(result);
        Require(result.UploadHold!.Details.Contains("H01") && result.UploadHold.Details.Contains("추종 지연"),
            "MOF tracking overrun was accepted");
    }

    private static ST_PROCESS_MODEL Set(ST_PROCESS_MODEL model, string key, string value) =>
        model with { Parameters = new Dictionary<string, string>(model.Parameters) { [key] = value } };

    private static void ExpectReplayHold(ST_SCRIPT_BUILD_RESULT result, string expected)
    {
        Require(result.MofReadyRunId == 0 && result.HeadScripts.Count == 0 && result.UploadHold is { } hold
            && (hold.Directory == expected || hold.Details.Contains(expected)), "unsafe replay or missing hold: " + expected);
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
