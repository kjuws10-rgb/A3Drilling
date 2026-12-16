using Drilling.Common.Interface;
using Drilling.Common.Motion;

internal static partial class Program
{
    private static async Task PanelCases()
    {
        await Case("default_unchecked_common_inputs_and_online_hold_disabled", async () =>
        {
            using var f = new Fixture(); Assert(!f.Panel.IsStepJogEnabled); Assert(f.Panel.JogStepDistance == "0.100");
            Assert(f.Panel.JogStepSpeed == "5.000"); Assert(!f.Panel.CanJog); await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0);
        });
        foreach (var (direction, axis, sign) in new[] { ("Y+", EN_MANUAL_STAGE_AXIS.StageY, 1), ("Y-", EN_MANUAL_STAGE_AXIS.StageY, -1),
                     ("X+", EN_MANUAL_STAGE_AXIS.ReviewX, 1), ("X-", EN_MANUAL_STAGE_AXIS.ReviewX, -1) })
            await Case("one_relative_request_" + direction, async () =>
            {
                using var f = new Fixture(); f.Step("0.125", "7.5"); await f.Panel.StepJogAsync(direction);
                Assert(f.Driver.Calls.Count == 1); var call = f.Driver.Calls.Single(); Assert(call.Axis == axis); Assert(call.Relative);
                Near(call.Distance, sign * .125); Near(call.Speed, 7.5); Assert(!call.Token.IsCancellationRequested); Assert(f.Confirmations == 0);
            });
        foreach (var field in new[] { "distance", "speed" })
            foreach (var bad in new[] { "0", "-1", "NaN", "Infinity", "-Infinity", "1e309", "bad", "" })
                await Case("invalid_" + field + "_" + (bad.Length == 0 ? "empty" : bad), async () =>
                {
                    using var f = new Fixture(); f.Step(field == "distance" ? bad : ".1", field == "speed" ? bad : "5");
                    await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0); Assert(f.Warnings.Count == 1); Assert(f.Panel.CanMove && f.Panel.CanEdit);
                });
        await Case("finite_positive_invariant_input_and_unknown_directions", async () =>
        {
            using var f = new Fixture(); f.Step(" 1e-3 ", "+2.5"); await f.Panel.StepJogAsync("X-"); Near(f.Driver.Calls.Single().Distance, -.001);
            foreach (var invalid in new[] { "", "UP", "y+" }) await f.Panel.StepJogAsync(invalid);
            Assert(f.Driver.Calls.Count == 1); Assert(f.Warnings.Count == 3);
        });
        await Case("offline_and_online_without_motion_boundary_do_not_move", async () =>
        {
            using var offline = new Fixture(state: EN_COMM_STATE.Offline); offline.Step(); await offline.Panel.StepJogAsync("Y+"); Assert(offline.Driver.Calls.Count == 0);
            using var noDriver = new Fixture(false); noDriver.Step(); Assert(!noDriver.Panel.CanJog); await noDriver.Panel.StepJogAsync("X+");
            Assert(noDriver.Simulation.GetSnapshot().All(s => !s.IsMoving));
        });
        await Case("host_alarm_guard_false_blocks_step_and_hold", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Panel.MoveAllowed = () => false; await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0);
            using var sim = new Fixture(false, EN_COMM_STATE.Simulation); sim.Panel.MoveAllowed = () => false; Assert(!sim.Panel.StartJog("Y+"));
            sim.Advance(1); Assert(sim.Simulation.GetSnapshot().All(s => s.Position == 0));
        });
        await Case("inactive_measurement_and_reserved_simulation_gates", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Panel.SetActive(false); await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0);
            f.Panel.SetActive(true); f.Panel.SetMeasurementRunning(true); await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0);
            using var sim = new Fixture(false, EN_COMM_STATE.Simulation); sim.Step(); using var lease = sim.Simulation.AcquireExclusiveMotion();
            sim.Panel.Refresh(); Assert(!sim.Panel.CanMove && !sim.Panel.CanEdit); await sim.Panel.StepJogAsync("Y+"); Assert(sim.Simulation.GetSnapshot().All(s => !s.IsMoving));
        });
        await Case("shared_owner_busy_blocks_step", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.ExternalBusy = true; f.Panel.Refresh();
            Assert(!f.Panel.CanJog); await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0);
        });
        await Case("simultaneous_second_direction_rejected_without_queue", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; var accepted = f.Panel.StepJogAsync("Y+");
            Assert(f.Driver.Calls.Count == 1 && !accepted.IsCompleted); await f.Panel.StepJogAsync("X-");
            Assert(f.Driver.Calls.Count == 1); Assert(!f.Panel.CanJog && !f.Panel.CanMove && !f.Panel.CanEdit);
            f.Driver.Complete.TrySetResult(true); await Finish(accepted); Assert(f.Panel.CanJog); Assert(f.Driver.Calls.Count == 1);
        });
        await Case("accepted_step_freezes_common_inputs_and_mode", async () =>
        {
            using var f = new Fixture(); f.Step(".2", "3"); f.Driver.Hold = true; var accepted = f.Panel.StepJogAsync("X+");
            f.Panel.IsStepJogEnabled = false; f.Panel.JogStepDistance = "99"; f.Panel.JogStepSpeed = "88";
            Assert(f.Panel.IsStepJogEnabled); Assert(f.Panel.JogStepDistance == ".2" && f.Panel.JogStepSpeed == "3");
            Near(f.Driver.Calls.Single().Distance, .2); Near(f.Driver.Calls.Single().Speed, 3);
            f.Driver.Complete.TrySetResult(true); await Finish(accepted); f.Panel.IsStepJogEnabled = false; Assert(!f.Panel.IsStepJogEnabled);
        });
        await Case("stop_waits_for_cleanup_before_accepting_another_click", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = f.Driver.DelayCleanup = true; var accepted = f.Panel.StepJogAsync("Y+");
            f.Panel.Stop(); await Until(() => f.Driver.Cancelled == 1); Assert(f.Driver.Calls.Single().Token.IsCancellationRequested);
            Assert(!accepted.IsCompleted && !f.Panel.CanJog && !f.Panel.CanEdit); await f.Panel.StepJogAsync("X+"); Assert(f.Driver.Calls.Count == 1);
            f.Driver.Cleanup.TrySetResult(true); await Finish(accepted); Assert(f.Panel.CanEdit);
            f.Driver.Hold = false; await f.Panel.StepJogAsync("X+"); Assert(f.Driver.Calls.Count == 2);
        });
        await Case("stop_command_requests_shared_cleanup_but_release_does_not", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; var accepted = f.Panel.StepJogAsync("Y+");
            f.Panel.StopHoldJog(); Assert(!f.Driver.Calls.Single().Token.IsCancellationRequested); Assert(f.Driver.SharedStops == 0);
            f.Panel.StopCommand.Execute(null); await Finish(accepted); Assert(f.Driver.SharedStops == 1); Assert(f.Driver.Cancelled == 1);
        });
        await Case("host_modal_guard_rechecks_connection_before_acceptance", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Panel.MoveAllowed = () => { f.State = EN_COMM_STATE.Offline; return true; };
            await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0); Assert(f.Panel.Mode == "MELSEC OFFLINE");
        });
        await Case("host_guard_stop_then_true_does_not_dispatch_step", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Panel.MoveAllowed = () => { f.Panel.Stop(); return true; };
            await f.Panel.StepJogAsync("Y+"); Assert(f.Driver.Calls.Count == 0); Assert(f.Panel.CanEdit && f.Panel.CanJog);
        });
        await Case("synchronous_property_changed_stop_before_dispatch_is_honored", async () =>
        {
            using var f = new Fixture(); f.Step(); var stopped = false;
            f.Panel.PropertyChanged += (_, e) =>
            {
                if (!stopped && e.PropertyName == nameof(f.Panel.CanMove) && !f.Panel.CanMove)
                { stopped = true; f.Panel.Stop(); }
            };
            await f.Panel.StepJogAsync("X+"); Assert(stopped); Assert(f.Driver.Calls.Count == 0); Assert(f.Panel.CanEdit && f.Panel.CanJog);
        });
        foreach (var stopOnStart in new[] { 1, 2 })
            await Case("common_owner_start_notification_stop_" + stopOnStart + "_prevents_driver_dispatch", async () =>
            {
                using var f = new Fixture(); f.Step(); var starts = 0; var stopped = false;
                f.Operation!.Changed += () =>
                {
                    if (!f.Operation.IsRunning || f.Operation.IsStopping || stopped) return;
                    if (++starts == stopOnStart) { stopped = true; f.Operation.Stop(); }
                };
                for (var i = 0; i < stopOnStart; i++) await f.Panel.StepJogAsync("Y+");
                Assert(stopped && starts == stopOnStart); Assert(f.Driver.Calls.Count == stopOnStart - 1);
                Assert(!f.Operation.IsRunning && f.Panel.CanEdit && f.Panel.CanJog);
            });
        await Case("driver_failure_releases_latch_and_preserves_warning", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Failure = new InvalidOperationException("SYNTHETIC_DENIED");
            await f.Panel.StepJogAsync("Y+"); Assert(f.Warnings.Single() == "SYNTHETIC_DENIED"); Assert(f.Panel.CanJog && f.Panel.CanEdit);
            f.Driver.Failure = null; await f.Panel.StepJogAsync("X+"); Assert(f.Driver.Calls.Count == 2);
        });
        await Case("view_lifetime_and_hold_release_preserve_accepted_step", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; var accepted = f.Panel.StepJogAsync("Y+");
            f.Panel.StopHoldJog(); f.Panel.SetActive(false); Assert(!f.Driver.Calls.Single().Token.IsCancellationRequested);
            f.Driver.Complete.TrySetResult(true); await Finish(accepted); Assert(f.Driver.Cancelled == 0);
        });
        await Case("measurement_start_cancels_accepted_move", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; var accepted = f.Panel.StepJogAsync("Y+");
            f.Panel.SetMeasurementRunning(true); await Finish(accepted); Assert(f.Driver.Cancelled == 1); Assert(!f.Panel.CanMove);
            f.Panel.SetMeasurementRunning(false); Assert(f.Panel.CanMove);
        });
        await Case("connection_mode_change_cancels_accepted_move", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; var accepted = f.Panel.StepJogAsync("Y+");
            f.State = EN_COMM_STATE.Simulation; f.Panel.Refresh(); await Finish(accepted);
            Assert(f.Driver.Cancelled == 1); Assert(f.Panel.IsSimulation);
        });
        await Case("fallback_sim_target_is_busy_and_hold_release_does_not_stop_target", async () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); f.Step(".1", "2"); var accepted = f.Panel.StepJogAsync("Y+");
            Assert(!accepted.IsCompleted && !f.Panel.CanJog); await f.Panel.StepJogAsync("X+");
            f.Advance(.01); Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).Position, .02);
            f.Panel.StopHoldJog(); Assert(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).IsMoving);
            f.Panel.SetActive(false); f.Advance(1); await Finish(accepted);
            Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).Position, .1);
            Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.ReviewX).Position, 0);
        });
        await Case("fallback_stop_stops_before_target_and_releases_latch", async () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); f.Step("1", "2"); var accepted = f.Panel.StepJogAsync("X-");
            f.Advance(.1); f.Panel.Stop(); await Finish(accepted); f.Advance(10);
            Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.ReviewX).Position, -.2); Assert(f.Panel.CanEdit);
        });
        await Case("unchecked_hold_speed_remains_five_and_check_transition_stops_hold", async () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); Assert(f.Panel.CanJog && f.Panel.StartJog("Y+"));
            f.Advance(.2); Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).Position, 1);
            Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).Speed, 5);
            f.Panel.IsStepJogEnabled = true; Assert(f.Simulation.GetSnapshot().All(s => s.Speed == 0)); Assert(!f.Panel.StartJog("Y+"));
        });
        await Case("stop_hold_preserves_existing_fixed_simulation_target", async () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); var axis = f.Panel.Axes[0]; axis.Relative = "1"; axis.RelativeSpeed = "2";
            await f.Panel.Move(axis, true); Assert(f.Confirmations == 1); f.Panel.StopHoldJog();
            Assert(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).IsMoving); f.Advance(1);
            Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).Position, 1);
        });
        await Case("abs_rel_confirmation_and_signed_inputs_unchanged", async () =>
        {
            using var f = new Fixture(); var axis = f.Panel.Axes[1]; axis.Absolute = "-3"; axis.AbsoluteSpeed = "4";
            await f.Panel.Move(axis, false); axis.Relative = "-2"; axis.RelativeSpeed = "6"; await f.Panel.Move(axis, true);
            Assert(f.Confirmations == 2 && f.Driver.Calls.Count == 2); Assert(!f.Driver.Calls[0].Relative); Near(f.Driver.Calls[0].Distance, -3);
            Assert(f.Driver.Calls[1].Relative); Near(f.Driver.Calls[1].Distance, -2); Near(f.Driver.Calls[1].Speed, 6);
        });
        await Case("hidden_sibling_does_not_deactivate_shared_visible_panel", () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); var first = new object(); var second = new object();
            f.Panel.SetViewActive(first, true); f.Panel.SetViewActive(second, true); f.Panel.SetViewActive(first, false); Assert(f.Panel.CanJog);
            f.Panel.SetViewActive(second, false); Assert(!f.Panel.CanMove); return Task.CompletedTask;
        });
    }
}
