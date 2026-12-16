using Drilling.Common.Recipe;
using Drilling.Common.Station;
using ManualShiftOffset.Tests;

internal static partial class Program
{
    private static void CompleteSyntheticMain(RootFinishProjection root)
    {
        var run = root.PreparedRun ?? throw new InvalidOperationException("No frozen request reached preparation.");
        var station = new StationShiftProjection(); station.Record(Model(run)); root.Proof = station.Proof;
    }
    private static async Task MainBoundaryCases()
    {
        await Case("actual_main_transaction_ABS_repeats_fixed_total_and_REL_advances_per_completion", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { ShiftOffsetX = ".25", ShiftOffsetY = "-.5" };
            root.OnStart = _ => CompleteSyntheticMain(root);
            for (var i = 0; i < 3; i++) { await root.Start(); Assert(s.GetTotal("A") == (.25, -.5) && !s.IsPending); }
            root.Relative = true;
            for (var i = 1; i <= 3; i++) { await root.Start(); Near(s.GetTotal("A").X, .25 * (i + 1)); Near(s.GetTotal("A").Y, -.5 * (i + 1)); }
            Assert(root.Starts == 6);
        });
        await Case("actual_main_transaction_confirmation_cancel_does_not_consume_or_dispatch", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1", ShiftOffsetY = "2" };
            root.Confirm = (_, _) => false;
            for (var i = 0; i < 3; i++) { await root.Start(); Assert(!s.IsPending && s.GetTotal("A") == (0, 0)); }
            Assert(root.Starts == 0 && root.PreparedRun is null);
        });
        await Case("actual_main_transaction_confirmation_and_preparation_share_one_frozen_snapshot", async () =>
        {
            var s = Seed(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = ".25", ShiftOffsetY = ".5" }; string prompt = "";
            root.Confirm = (_, text) => { prompt = text; root.ShiftOffsetX = "99"; root.ShiftOffsetY = "99"; root.Relative = false; return true; };
            root.OnStart = _ => CompleteSyntheticMain(root); await root.Start();
            Assert(prompt.Contains("REL (add per completed run)") && prompt.Contains("Input X/Y: 0.25 / 0.5 mm"));
            Assert(prompt.Contains("This run total from original X/Y: 1.25 / -1.5 mm"));
            Assert(root.PreparedRun?.IsRelative == true && root.PreparedRun.InputX == .25 && root.PreparedRun.TotalX == 1.25 && root.PreparedRun.TotalY == -1.5);
            Assert(s.GetTotal("A") == (1.25, -1.5));
        });
        await Case("actual_main_transaction_heavy_alarm_arriving_in_confirmation_blocks_dispatch", async () =>
        {
            var s = new CManualShiftOffsetState(); var heavy = true; var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1" };
            root.HeavyAllowed = () => heavy; root.Confirm = (_, _) => { heavy = false; return true; };
            await root.Start(); Assert(root.Starts == 0 && root.PreparedRun is null && !s.IsPending && s.GetTotal("A") == (0, 0));
        });
        await Case("actual_main_transaction_heavy_alarm_after_preparation_blocks_dispatch", async () =>
        {
            var s = new CManualShiftOffsetState(); var heavy = true; var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1" };
            root.HeavyAllowed = () => heavy; root.PrepareHook = _ => { heavy = false; return Task.CompletedTask; };
            await root.Start(); Assert(root.Starts == 0 && root.PreparedRun is not null && !s.IsPending && s.GetTotal("A") == (0, 0));
        });
        await Case("actual_main_transaction_AUTO_and_modal_mode_change_do_not_consume", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1", Manual = false };
            await root.Start(); Assert(root.Starts == 0 && !s.IsPending);
            root.Manual = true; root.Confirm = (_, _) => { root.Manual = false; return true; }; await root.Start();
            Assert(root.Starts == 0 && !s.IsPending && s.GetTotal("A") == (0, 0));
        });
        await Case("actual_main_transaction_motion_owner_change_after_modal_blocks_dispatch", async () =>
        {
            var s = new CManualShiftOffsetState(); var allowed = true; var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1" };
            root.OwnerAllowed = () => allowed; root.Confirm = (_, _) => { allowed = false; return true; }; await root.Start();
            Assert(root.Starts == 0 && !s.IsPending && s.GetTotal("A") == (0, 0));
        });
        await Case("actual_main_transaction_prepare_failure_and_failed_station_result_do_not_consume", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1" };
            root.PrepareHook = _ => Task.FromException(new InvalidOperationException("SYNTHETIC_PREPARE_FAILURE"));
            await root.Start(); Assert(root.Starts == 0 && !s.IsPending && s.GetTotal("A") == (0, 0)); Assert(root.Warnings.Any(m => m.Contains("SYNTHETIC_PREPARE_FAILURE")));
            root.PrepareHook = null; root.Final = new(EN_STATION_STATE.Alarm, EN_STATION_SEQUENCE.Error, "SYNTHETIC_PROCESS_FAILURE");
            await root.Start(); Assert(root.Starts == 1 && !s.IsPending && s.GetTotal("A") == (0, 0));
        });
        await Case("actual_main_transaction_late_STOP_preserves_canonical_success", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1", ShiftOffsetY = "-2" };
            root.OnStart = _ => CompleteSyntheticMain(root); root.BeforeFinal = root.StopToken;
            await root.Start(); Assert(root.Starts == 1 && !s.IsPending && s.GetTotal("A") == (1, -2)); Assert(root.StatusMessage.Contains("canceled"));
        });
        await Case("actual_main_transaction_display_failure_preserves_canonical_success", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1" };
            root.OnStart = _ => CompleteSyntheticMain(root); root.RefreshHook = () => Task.FromException(new InvalidOperationException("SYNTHETIC_REFRESH_FAILURE"));
            await root.Start(); Assert(root.Starts == 1 && !s.IsPending && s.GetTotal("A") == (1, 0)); Assert(root.Warnings.Any(m => m.Contains("SYNTHETIC_REFRESH_FAILURE")));
        });
        await Case("actual_main_transaction_pending_owner_is_not_stolen_or_queued", async () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("OTHER", true, 2, 3); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1" };
            await root.Start(); Assert(root.Starts == 0 && s.IsPending && s.GetTotal("A") == (0, 0)); Assert(s.Cancel(run));
        });
        await Case("actual_main_transaction_simultaneous_second_start_has_one_frozen_request", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = ".5" };
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); root.PrepareHook = _ => gate.Task;
            root.OnStart = _ => CompleteSyntheticMain(root); var first = root.Start(); Assert(!first.IsCompleted && s.IsPending);
            await root.Start(); Assert(root.Starts == 0); gate.SetResult(true); await first;
            Assert(root.Starts == 1 && s.GetTotal("A") == (.5, 0) && !s.IsPending);
        });
        await Case("actual_main_transaction_invalid_total_area_or_input_cancels_before_confirmation", async () =>
        {
            var s = new CManualShiftOffsetState(); var root = new RootFinishProjection(s) { Relative = true, ShiftOffsetX = "1", ValidationIssue = "SYNTHETIC_AREA_REJECTION" };
            var confirmations = 0; root.Confirm = (_, _) => { confirmations++; return true; }; await root.Start();
            Assert(confirmations == 0 && root.Starts == 0 && !s.IsPending && s.GetTotal("A") == (0, 0));
            root.ValidationIssue = null; root.ShiftOffsetX = "NaN"; await root.Start(); Assert(confirmations == 0 && root.Starts == 0 && !s.IsPending);
        });
    }
}
