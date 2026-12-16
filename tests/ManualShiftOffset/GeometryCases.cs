using System.Globalization;
using System.Reflection;
using Drilling.Common.Recipe;
using Drilling.Common.Review;
using Drilling.Common.Station;
using Drilling.File.Parser;
using Drilling.File.Script;

internal static partial class Program
{
    private static Dictionary<string, string> Parameters(double x = 0, double y = 0, int direction = -1) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["HEAD_COUNT"] = "1", ["MAX_CELL_NUMBER"] = "1", ["AK_MARGIN_X"] = "15.5", ["AK_MARGIN_Y"] = "15.5",
        ["GLASS_SIZE_X"] = "100", ["GLASS_SIZE_Y"] = "100", ["PIXEL_SIZE"] = "1", ["SPLITED_BEAM_COUNT"] = "1",
        ["CELL_MODEL_TYPE_COUNT"] = "1", ["CELL1_MODEL_TYPE"] = "1", ["MODEL1_NUM_OF_PIXEL_X"] = "2", ["MODEL1_NUM_OF_PIXEL_Y"] = "2",
        ["MODEL1_PITCH"] = "1", ["MODEL1_CHESS"] = "1", ["MODEL1_CHESS_TYPE"] = "0",
        ["CELL1_ALIGN_TO_1ST_PIXEL_X"] = "5", ["CELL1_ALIGN_TO_1ST_PIXEL_Y"] = "10", ["CELL1_ROTATION"] = "0",
        ["STAGE_SCAN_DIRECTION_Y"] = direction.ToString(CultureInfo.InvariantCulture), ["SCAN_ENCODER_SCALE"] = "16000",
        ["H01_AK_POSITION_X"] = "0", ["H01_SCAN_FIELD_WIDTH_X"] = "1000", ["H01_USE"] = "ON",
        ["H01_X_AXIS"] = "GX", ["H01_Y_AXIS"] = "GY", ["H01_LASER_AXIS"] = "L", ["H01_ENCODER_AXIS"] = "GX",
        ["SHIFT_OFFSET_X"] = F6(x), ["SHIFT_OFFSET_Y"] = F6(y), ["SCAN_START_DELAY_LENGTH_Y"] = "5"
    };
    private static ST_REVIEW_PLAN ReviewPlan(int direction) => new("A", 1, .01, .01, EN_VISION_FLIP_TYPE.Normal, DateTimeOffset.UtcNow,
        [new(1, "CELL001_SHOT0001", 1, 1, 1, 2, 2, true, 20, 30, 100, 200, .003, -.004, EN_REVIEW_POINT_STATE.Ok, "OK")])
    {
        StageScanDirectionY = direction,
        CorrectionPlan = new(EN_REVIEW_CORRECTION_RULE.Simple, EN_REVIEW_CORRECTION_SCOPE.Head,
            [new(1, "CELL001_SHOT0001", 1, 1, 1, 2, 2, true, 20, 30, 100, 200, .003, -.004, EN_REVIEW_POINT_STATE.Ok, "OK")])
    };
    private static async Task GeometryCases()
    {
        await Case("actual_builder_converts_frozen_total_for_all_head_flip_and_stage_directions", () =>
        {
            foreach (var direction in new[] { -1, 1 })
            for (var bits = 0; bits < 8; bits++)
            {
                var s = new CManualShiftOffsetState(); Assert(s.Commit(s.Begin("A", false, .125, -.25)));
                var run = s.Begin("A", true, .5, .125); var p = Parameters(run.TotalX, run.TotalY, direction);
                p["H01_SCANNER_XY_FLIP"] = (bits & 1) != 0 ? "ON" : "OFF";
                p["H01_SCANNER_X_FLIP"] = (bits & 2) != 0 ? "ON" : "OFF";
                p["H01_SCANNER_Y_FLIP"] = (bits & 4) != 0 ? "ON" : "OFF";
                var plan = CShotCoordinatePlanBuilder.Build(p); var zero = new Dictionary<string, string>(p) { ["SHIFT_OFFSET_X"] = "0", ["SHIFT_OFFSET_Y"] = "0" };
                var basis = CShotCoordinatePlanBuilder.Build(zero).Shots.ToDictionary(a => a.ShotKey);
                Assert(plan.Shots.Count == 4); var expected = CScannerAxisTransform.DesignOffsetToScanner(p, 1, run.TotalX, run.TotalY);
                foreach (var point in plan.Shots)
                {
                    var original = basis[point.ShotKey]; Assert(point.HeadNo == original.HeadNo); Near(point.DesignX, original.DesignX); Near(point.DesignY, original.DesignY);
                    Near(point.ShiftOffsetX, run.TotalX); Near(point.ShiftOffsetY, run.TotalY);
                    Near(point.ShiftScannerOffsetX, expected.X); Near(point.ShiftScannerOffsetY, expected.Y);
                    Near(point.ScannerGx - original.ScannerGx, expected.X); Near(point.ScannerGy - original.ScannerGy, expected.Y);
                }
                Assert(CShotCoordinatePlanBuilder.Build(p).Shots.SequenceEqual(plan.Shots), "Rebuilding the same frozen parameters must not accumulate again.");
                Assert(s.GetTotal("A") == (.125, -.25)); Assert(s.Cancel(run));
            }
            return Task.CompletedTask;
        });
        await Case("absolute_rebuilds_match_and_relative_script_parameters_advance_once", () =>
        {
            var s = new CManualShiftOffsetState(); ST_SHOT_COORDINATE_PLAN? prior = null;
            for (var i = 0; i < 3; i++)
            {
                var run = s.Begin("A", false, .2, .3); var plan = CShotCoordinatePlanBuilder.Build(Parameters(run.TotalX, run.TotalY));
                if (prior is not null) Assert(prior.Shots.SequenceEqual(plan.Shots)); prior = plan; Assert(s.Commit(run));
            }
            var rel = s.Begin("A", true, .1, -.2); Assert(rel.TotalX == .3 && rel.TotalY == .1);
            var moved = CShotCoordinatePlanBuilder.Build(Parameters(rel.TotalX, rel.TotalY));
            foreach (var p in moved.Shots) { Near(p.ShiftOffsetX, .3); Near(p.ShiftOffsetY, .1); }
            Assert(s.Commit(rel) && !s.Commit(rel)); return Task.CompletedTask;
        });
        await Case("actual_review_shift_replacement_is_idempotent_and_preserves_measurement_errors", () =>
        {
            foreach (var direction in new[] { -1, 1 })
            {
                var original = ReviewPlan(direction); var first = CReviewManager.ApplyShiftOffset(original, .4, -.2);
                var same = CReviewManager.ApplyShiftOffset(first, .4, -.2); var next = CReviewManager.ApplyShiftOffset(same, .7, -.3);
                Assert(first.Points.SequenceEqual(same.Points)); Near(next.Points[0].ReviewTargetX, 100.7); Near(next.Points[0].ReviewTargetY, 200 + direction * -.3);
                Near(next.Points[0].ErrorX, .003); Near(next.Points[0].ErrorY, -.004);
                Assert(next.Points[0].State == EN_REVIEW_POINT_STATE.Ok && next.Points[0].Judge == "OK");
                Assert(next.CorrectionPlan!.SourcePoints.SequenceEqual(next.Points)); Near(next.ShiftOffsetX, .7); Near(next.ShiftOffsetY, -.3);
                Near(original.Points[0].ReviewTargetX, 100); Near(original.ShiftOffsetX, 0);
            }
            return Task.CompletedTask;
        });
        await Case("actual_review_target_formula_uses_design_total_once_in_review_camera_frame", () =>
        {
            var method = typeof(CReviewManager).GetMethod("CalculateReviewTarget", BindingFlags.Static | BindingFlags.NonPublic)!;
            foreach (var direction in new[] { -1, 1 })
            {
                ST_REVIEW_COORDINATE_OFFSET Target(double x, double y) => (ST_REVIEW_COORDINATE_OFFSET)method.Invoke(null, [20.0 + x, 30.0 + y, 100.0, 200.0, 1.0, 2.0, 37.0, (double)direction])!;
                var a = Target(0, 0); var total = Target(.75, -.125); Near(total.X - a.X, .75); Near(total.Y - a.Y, direction * -.125);
            }
            return Task.CompletedTask;
        });
        await Case("review_nonfinite_or_target_overflow_is_rejected_without_mutating_plan", () =>
        {
            var original = ReviewPlan(-1);
            foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity }) Reject(() => CReviewManager.ApplyShiftOffset(original, value, 0));
            var huge = original with { Points = [original.Points[0] with { ReviewTargetX = double.MaxValue }] };
            Reject(() => CReviewManager.ApplyShiftOffset(huge, double.MaxValue, 0)); Near(original.Points[0].ReviewTargetX, 100); return Task.CompletedTask;
        });
        await Case("actual_script_text_manifest_and_csv_keep_design_total_and_scanner_contribution_distinct", () =>
        {
            var s = new CManualShiftOffsetState(); Assert(s.Commit(s.Begin("A", false, .1, .2))); var run = s.Begin("A", true, .1234567, -.05);
            var p = Parameters(run.TotalX, run.TotalY); p["MANUAL_SHIFT_RUN_ID"] = run.RunId.ToString("N"); p["H01_SCANNER_XY_FLIP"] = "ON"; p["H01_SCANNER_X_FLIP"] = "ON";
            var plan = CShotCoordinatePlanBuilder.Build(p); var head = new ST_HEAD_PROCESS_PLAN(1, 10, 100, 1, .1, .5, 100000, 100000, 100000, 1, 100000, 0, plan.Shots);
            var model = new ST_PROCESS_MODEL("SYNTHETIC-SHIFT", "A", "SYNTHETIC-GLASS", "SYNTHETIC-LOT", [head], p, DateTimeOffset.UtcNow);
            var writer = new CAutomation1ScriptFile(Path.Combine(_output, "synthetic-script-text")); var built = writer.Build(model);
            Assert(built.TotalShots == 4 && built.HeadScripts.Count == 1);
            var manifest = File.ReadAllText(built.FilePath); Assert(manifest.Contains("ShiftOffsetX=" + F6(run.TotalX))); Assert(manifest.Contains("ShiftOffsetY=" + F6(run.TotalY)));
            var rows = CCsvParser.Read(Path.Combine(Path.GetDirectoryName(built.FilePath)!, CAutomation1ScriptFile.ProcessShotCoordinateCsvFileName)); Assert(rows.Count == 4);
            var expected = CScannerAxisTransform.DesignOffsetToScanner(p, 1, run.TotalX, run.TotalY);
            foreach (var row in rows)
            {
                Near(double.Parse(row["ShiftOffset X"], CultureInfo.InvariantCulture), expected.X, .00000051);
                Near(double.Parse(row["ShiftOffset Y"], CultureInfo.InvariantCulture), expected.Y, .00000051);
            }
            var body = File.ReadAllText(built.HeadScripts[0].FilePath); Assert(body.Contains("SYNTHETIC-SHIFT")); Assert(rows.All(row => row["GlassId"] == "SYNTHETIC-GLASS"));
            Assert(!s.IsPending || s.GetTotal("A") == (.1, .2)); Assert(s.Cancel(run)); return Task.CompletedTask;
        });
    }
}
