using System.Collections.Concurrent;
using Drilling.Common.Recipe;
using Drilling.Common.Station;
using System.Text.Json;
using ManualShiftOffset.Tests;

internal static partial class Program
{
    private static Task LedgerCases() => LedgerCasesCore();
    private static async Task LedgerCasesCore()
    {
        await Case("preview_is_read_only_and_has_no_accepted_run_id", () =>
        {
            var s = new CManualShiftOffsetState();
            for (var i = 0; i < 20; i++) { var p = s.Preview("A", true, 1, -2); Assert(p.RunId == Guid.Empty); Near(p.TotalX, 1); Near(p.TotalY, -2); }
            Assert(!s.IsPending && s.GetTotal("A") == (0, 0)); Assert(!s.Commit(s.Preview("A", false, 1, 1))); return Task.CompletedTask;
        });
        await Case("abs_repeats_same_total_and_relative_accumulates_only_completed_runs", () =>
        {
            var s = new CManualShiftOffsetState();
            for (var i = 0; i < 3; i++) { var a = s.Begin("A", false, 2, -3); Near(a.TotalX, 2); Near(a.TotalY, -3); Assert(s.Commit(a)); }
            for (var i = 1; i <= 4; i++)
            { var r = s.Begin("A", true, .125, -.25); Near(r.BaseX, 2 + (i - 1) * .125); Near(r.TotalX, 2 + i * .125); Near(r.TotalY, -3 - i * .25); Assert(s.Commit(r)); }
            Near(s.GetTotal("A").X, 2.5); Near(s.GetTotal("A").Y, -4); return Task.CompletedTask;
        });
        await Case("input_precision_is_preserved_but_committed_total_matches_request_f6", () =>
        {
            var s = new CManualShiftOffsetState(); var a = s.Begin("A", false, 1.23456789, -.0000011);
            Near(a.InputX, 1.23456789, 1e-14); Near(a.InputY, -.0000011, 1e-14); Near(a.TotalX, 1.234568); Near(a.TotalY, -.000001); Assert(s.Commit(a));
            var b = s.Begin("A", true, .0000004, -.0000004); Near(b.BaseX, 1.234568); Near(b.TotalX, 1.234568); Near(b.TotalY, -.000001);
            Assert(F6(b.TotalX) == "1.234568" && F6(b.TotalY) == "-0.000001"); Assert(s.Commit(b)); return Task.CompletedTask;
        });
        await Case("cancelled_or_failed_attempt_does_not_consume_relative_delta", () =>
        {
            var s = new CManualShiftOffsetState(); var initial = s.Begin("A", false, 5, 6); Assert(s.Commit(initial));
            foreach (var reason in new[] { "USER_CANCEL", "PREPARE_FAILED", "STOPPED", "PARTIAL_EXECUTION_FAILED" })
            { var r = s.Begin("A", true, 1, -1); Assert(s.IsPending); Assert(s.Cancel(r), reason); Assert(s.GetTotal("A") == (5, 6)); }
            var retry = s.Begin("A", true, 1, -1); Near(retry.TotalX, 6); Near(retry.TotalY, 5); Assert(s.Commit(retry)); return Task.CompletedTask;
        });
        await Case("commit_and_cancel_are_exactly_once_and_old_tokens_cannot_finish_new_run", () =>
        {
            var s = new CManualShiftOffsetState(); var old = s.Begin("A", true, 1, 2); Assert(s.Commit(old));
            Assert(!s.Commit(old) && !s.Cancel(old)); var next = s.Begin("A", true, 1, 2);
            Assert(!s.Commit(old) && !s.Cancel(old) && s.IsPending); Assert(s.Commit(next)); Assert(s.GetTotal("A") == (2, 4)); return Task.CompletedTask;
        });
        await Case("altered_frozen_payload_cannot_commit_or_cancel_reservation", () =>
        {
            var s = new CManualShiftOffsetState(); var r = s.Begin("A", true, 1, -2);
            var altered = new[] { r with { RunId = Guid.NewGuid() }, r with { RecipeId = "a" }, r with { IsRelative = false }, r with { InputX = 7 }, r with { InputY = 7 }, r with { BaseX = 7 }, r with { BaseY = 7 }, r with { TotalX = 7 }, r with { TotalY = 7 } };
            foreach (var fake in altered) Assert(!s.Commit(fake) && !s.Cancel(fake) && s.IsPending);
            Assert(!s.Commit(null!) && !s.Cancel(null!)); Assert(s.GetTotal("A") == (0, 0)); Assert(s.Cancel(r)); return Task.CompletedTask;
        });
        await Case("signed_zero_payload_is_not_silently_interchanged", () =>
        {
            var s = new CManualShiftOffsetState(); var r = s.Begin("A", false, -0.0, 0);
            Assert(!s.Commit(r with { InputX = +0.0 })); Assert(s.IsPending); Assert(s.Commit(r)); return Task.CompletedTask;
        });
        await Case("one_global_pending_run_blocks_other_recipe_and_preview_does_not_consume", () =>
        {
            var s = new CManualShiftOffsetState(); var a = s.Begin("A", true, 1, 2); Reject(() => s.Begin("B", false, 3, 4));
            var p = s.Preview("B", true, 3, 4); Assert(p.TotalX == 3 && s.GetTotal("B") == (0, 0)); Assert(s.Cancel(a));
            var b = s.Begin("B", false, 3, 4); Assert(s.Commit(b)); Assert(s.GetTotal("A") == (0, 0)); return Task.CompletedTask;
        });
        await Case("recipe_keys_are_trimmed_case_insensitive_but_each_basis_is_separate", () =>
        {
            var s = new CManualShiftOffsetState(); var a = s.Begin(" Recipe-A ", false, 2, 3); Assert(a.RecipeId == "Recipe-A" && s.Commit(a));
            Assert(s.GetTotal("recipe-a") == (2, 3)); Assert(s.GetTotal("Recipe-B") == (0, 0));
            var b = s.Begin("Recipe-B", true, 7, 8); Assert(s.Commit(b)); Assert(s.GetTotal("RECIPE-A") == (2, 3));
            var p = s.Preview("recipe-a", true, 1, 1); Assert(p.TotalX == 3 && p.TotalY == 4); return Task.CompletedTask;
        });
        await Case("new_application_state_starts_from_zero_without_importing_recipe_offsets", () =>
        {
            var old = new CManualShiftOffsetState(); Assert(old.Commit(old.Begin("A", false, 5, 6)));
            var fresh = new CManualShiftOffsetState(); Assert(fresh.GetTotal("A") == (0, 0)); Assert(fresh.Preview("A", true, 1, 2).TotalX == 1); return Task.CompletedTask;
        });
        await Case("invalid_recipe_or_nonfinite_input_and_overflow_do_not_reserve_or_mutate", () =>
        {
            var s = new CManualShiftOffsetState();
            foreach (var id in new[] { "", " ", null! }) { Reject(() => s.Begin(id, false, 1, 2)); Assert(!s.IsPending); }
            foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            { Reject(() => s.Begin("A", false, value, 0)); Reject(() => s.Begin("A", true, 0, value)); Assert(!s.IsPending && s.GetTotal("A") == (0, 0)); }
            Reject(() => s.Begin("A", false, double.MaxValue, 0)); Assert(!s.IsPending);
            Assert(s.Commit(s.Begin("A", false, 1e308, 0))); Reject(() => s.Begin("A", true, 1e308, 0));
            Assert(!s.IsPending && s.GetTotal("A").X == 1e308); return Task.CompletedTask;
        });
        await Case("simultaneous_begin_has_exactly_one_owner_without_queue", async () =>
        {
            var s = new CManualShiftOffsetState(); var accepted = new ConcurrentBag<ST_MANUAL_SHIFT_OFFSET_RUN>(); var rejected = 0;
            await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
            { try { accepted.Add(s.Begin("R" + i, true, 1, 2)); } catch (InvalidOperationException) { Interlocked.Increment(ref rejected); } })));
            Assert(accepted.Count == 1 && rejected == 23 && s.IsPending); Assert(s.Commit(accepted.Single())); Assert(!s.IsPending);
        });
        await Case("concurrent_commit_has_one_success_and_no_duplicate_relative_addition", async () =>
        {
            var s = new CManualShiftOffsetState(); Assert(s.Commit(s.Begin("A", false, 3, 4))); var r = s.Begin("A", true, 2, -1); var committed = 0;
            await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => { if (s.Commit(r)) Interlocked.Increment(ref committed); })));
            Assert(committed == 1 && s.GetTotal("A") == (5, 3));
        });
        await Case("actual_completion_record_reads_old_three_field_json_without_inventing_run_proof", () =>
        {
            var old = JsonSerializer.Deserialize<ST_MANUAL_MOF_COMPLETION>("{\"CompletedAt\":\"2026-12-01T09:00:00+09:00\",\"ShiftOffsetX\":1.25,\"ShiftOffsetY\":-2.5}")!;
            Assert(old.CompletedAt.Year == 2026); Near(old.ShiftOffsetX, 1.25); Near(old.ShiftOffsetY, -2.5);
            Assert(old.ShiftRunId == Guid.Empty && old.RecipeId == "" && old.ProcessId == ""); return Task.CompletedTask;
        });
        await Case("actual_completion_record_roundtrip_preserves_frozen_run_identity_and_total", () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, .12, -.34);
            var proof = new ST_MANUAL_MOF_COMPLETION(DateTimeOffset.UtcNow, run.TotalX, run.TotalY) { ShiftRunId = run.RunId, RecipeId = run.RecipeId, ProcessId = "SYNTHETIC" };
            Assert(JsonSerializer.Deserialize<ST_MANUAL_MOF_COMPLETION>(JsonSerializer.Serialize(proof)) == proof); Assert(s.Cancel(run)); return Task.CompletedTask;
        });
        await Case("actual_root_finish_projection_requires_canonical_proof_not_ui_success_flag", () =>
        {
            foreach (var reportedCompleted in new[] { true, false })
            {
                var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, 1, -2); var root = new RootFinishProjection(s);
                root.Finish(run, reportedCompleted); Assert(!s.IsPending && s.GetTotal("A") == (0, 0));
            }
            return Task.CompletedTask;
        });
        await Case("actual_root_finish_projection_commits_canonical_success_even_after_late_stop", () =>
        {
            foreach (var reportedCompleted in new[] { true, false })
            {
                var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, 1, -2); var root = new RootFinishProjection(s)
                { Proof = new(DateTimeOffset.UtcNow, run.TotalX, run.TotalY) { ShiftRunId = run.RunId, RecipeId = "a", ProcessId = "SYNTHETIC" } };
                root.Finish(run, reportedCompleted); Assert(!s.IsPending && s.GetTotal("A") == (1, -2));
                root.Finish(run, false); Assert(s.GetTotal("A") == (1, -2));
            }
            return Task.CompletedTask;
        });
        await Case("actual_root_finish_projection_rejects_wrong_run_recipe_or_total", () =>
        {
            for (var field = 0; field < 4; field++)
            {
                var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, 1, 2);
                var proof = new ST_MANUAL_MOF_COMPLETION(DateTimeOffset.UtcNow, run.TotalX, run.TotalY) { ShiftRunId = run.RunId, RecipeId = "A" };
                proof = field switch { 0 => proof with { ShiftRunId = Guid.NewGuid() }, 1 => proof with { RecipeId = "OTHER" }, 2 => proof with { ShiftOffsetX = 99 }, _ => proof with { ShiftOffsetY = 99 } };
                new RootFinishProjection(s) { Proof = proof }.Finish(run, true); Assert(!s.IsPending && s.GetTotal("A") == (0, 0));
            }
            return Task.CompletedTask;
        });
        await Case("actual_root_finish_projection_preserves_success_before_notification_exception", () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, 1, 2);
            var root = new RootFinishProjection(s)
            { Proof = new(DateTimeOffset.UtcNow, 1, 2) { ShiftRunId = run.RunId, RecipeId = "A" }, Notify = () => throw new InvalidOperationException("SYNTHETIC_DISPLAY_FAILURE") };
            Reject(() => root.Finish(run, false)); Assert(!s.IsPending && s.GetTotal("A") == (1, 2)); return Task.CompletedTask;
        });
    }
}
