using System.Text.Json;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;
using Drilling.Common.Station;
using ManualShiftOffset.Tests;

internal static partial class Program
{
    private static ST_SYSTEM_PARAMETER Setting(string key, string value) => new(EN_SETTING_TAB.Option, key, value, "", "SYNTHETIC", Key: key);
    private static ST_PROCESS_MODEL Model(ST_MANUAL_SHIFT_OFFSET_RUN run, IReadOnlyDictionary<string, string>? values = null) =>
        new("SYNTHETIC-PROCESS", run.RecipeId, "SYNTHETIC-GLASS", "SYNTHETIC-LOT", [], values ?? new Dictionary<string, string>
        { ["SHIFT_OFFSET_X"] = F6(run.TotalX), ["SHIFT_OFFSET_Y"] = F6(run.TotalY), [CManualShiftOffsetState.RunIdParameter] = run.RunId.ToString("N") }, DateTimeOffset.UtcNow);
    private static async Task StationBoundaryCases()
    {
        await Case("actual_station_parameter_merge_preserves_frozen_shift_over_option_and_motor", () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, .1234567, -.5); var source = Model(run).Parameters;
            var station = new StationShiftProjection(); station.Settings.Option = [Setting("SHIFT_OFFSET_X", "800"), Setting("SHIFT_OFFSET_Y", "900"), Setting(CManualShiftOffsetState.RunIdParameter, "STALE"), Setting("OTHER", "OPTION")];
            station.Settings.Motor = [Setting("SHIFT_OFFSET_X", "-900"), Setting("OTHER", "MOTOR")]; var merged = false;
            station.MergeReview = (recipe, values, _) =>
            { Assert(recipe == "A" && values["SHIFT_OFFSET_X"] == F6(run.TotalX) && values["SHIFT_OFFSET_Y"] == F6(run.TotalY)); values["CELL1_A1_REVIEW_OFFSET_X"] = "0.001"; merged = true; };
            var result = station.Build("A", source);
            Assert(result["SHIFT_OFFSET_X"] == F6(run.TotalX) && result["SHIFT_OFFSET_Y"] == F6(run.TotalY)); Assert(result[CManualShiftOffsetState.RunIdParameter] == run.RunId.ToString("N"));
            Assert(result["OTHER"] == "MOTOR" && result["CELL1_A1_REVIEW_OFFSET_X"] == "0.001" && merged); Assert(s.Cancel(run)); return Task.CompletedTask;
        });
        await Case("explicit_auto_zero_contract_survives_settings_and_cannot_create_manual_completion", () =>
        {
            var station = new StationShiftProjection(); station.Settings.Option = [Setting("SHIFT_OFFSET_X", "12"), Setting("SHIFT_OFFSET_Y", "34"), Setting(CManualShiftOffsetState.RunIdParameter, Guid.NewGuid().ToString("N"))];
            var source = new Dictionary<string, string> { ["SHIFT_OFFSET_X"] = "0.000000", ["SHIFT_OFFSET_Y"] = "0.000000" };
            var values = station.Build("A", source); Assert(values["SHIFT_OFFSET_X"] == "0.000000" && values["SHIFT_OFFSET_Y"] == "0.000000"); Assert(!values.ContainsKey(CManualShiftOffsetState.RunIdParameter));
            station.Record(new("SYNTHETIC-AUTO", "A", "SYNTHETIC-GLASS", "", [], values, DateTimeOffset.UtcNow)); Assert(station.Proof is null); return Task.CompletedTask;
        });
        await Case("actual_station_completion_helpers_store_and_read_exact_run_identity", () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, .25, -.5);
            var station = new StationShiftProjection { HistoryPath = Path.Combine(_output, "synthetic-history", "LastSuccessfulMof.json") };
            station.Record(Model(run)); var proof = station.Proof!;
            Assert(proof.ShiftRunId == run.RunId && proof.RecipeId == "A" && proof.ProcessId == "SYNTHETIC-PROCESS"); Near(proof.ShiftOffsetX, run.TotalX); Near(proof.ShiftOffsetY, run.TotalY);
            Assert(StationShiftProjection.Load(station.HistoryPath) == proof);
            var before = File.ReadAllBytes(station.HistoryPath); station.Store(proof with { ShiftOffsetX = 99 }); Assert(station.Proof == proof && File.ReadAllBytes(station.HistoryPath).SequenceEqual(before));
            Assert(s.Cancel(run)); return Task.CompletedTask;
        });
        await Case("actual_station_success_proof_survives_history_write_failure_and_late_stop", () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, .25, -.5); var blocker = Path.Combine(_output, "synthetic-history-path-blocker"); File.WriteAllText(blocker, "SYNTHETIC");
            var logs = new List<string>(); var station = new StationShiftProjection { HistoryPath = Path.Combine(blocker, "LastSuccessfulMof.json"), Log = logs.Add };
            station.Record(Model(run)); Assert(station.Proof?.ShiftRunId == run.RunId); Assert(logs.Single().Contains("Shift history save failed"));
            var root = new RootFinishProjection(s) { Proof = station.Proof }; root.Finish(run, false); Assert(s.GetTotal("A") == (.25, -.5) && !s.IsPending);
            return Task.CompletedTask;
        });
        await Case("actual_station_memory_proof_remains_even_when_error_logging_also_throws", () =>
        {
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, 1, 2); var blocker = Path.Combine(_output, "synthetic-second-blocker"); File.WriteAllText(blocker, "SYNTHETIC");
            var station = new StationShiftProjection { HistoryPath = Path.Combine(blocker, "LastSuccessfulMof.json"), Log = _ => throw new InvalidOperationException("SYNTHETIC_LOG_FAILURE") };
            Reject(() => station.Record(Model(run))); Assert(station.Proof?.ShiftRunId == run.RunId);
            new RootFinishProjection(s) { Proof = station.Proof }.Finish(run, false); Assert(s.GetTotal("A") == (1, 2)); return Task.CompletedTask;
        });
        await Case("actual_station_history_reader_accepts_old_json_but_old_proof_cannot_consume_new_run", () =>
        {
            var path = Path.Combine(_output, "synthetic-old-completion.json"); File.WriteAllText(path, "{\"CompletedAt\":\"2026-12-01T09:00:00+09:00\",\"ShiftOffsetX\":1,\"ShiftOffsetY\":2}");
            var proof = StationShiftProjection.Load(path)!; Assert(proof.ShiftRunId == Guid.Empty && proof.RecipeId == "");
            var s = new CManualShiftOffsetState(); var run = s.Begin("A", true, 1, 2); new RootFinishProjection(s) { Proof = proof }.Finish(run, true);
            Assert(!s.IsPending && s.GetTotal("A") == (0, 0)); return Task.CompletedTask;
        });
        await Case("actual_native_backend_known_recipe_mismatch_is_ambiguous_even_without_product", () =>
        {
            var at = DateTimeOffset.UtcNow; var a = new ST_MANUAL_MOF_COMPLETION(at, .25, -.5) { RecipeId = "A" };
            Assert(ManualBackendProjection.Resolve("B", null, null, a) == (null, true));
            Assert(ManualBackendProjection.Resolve("B", "B", at.AddMinutes(-1), a) == (null, true));
            Assert(ManualBackendProjection.Resolve("B", "B", null, a with { ShiftOffsetX = 0, ShiftOffsetY = 0 }) == (null, true));
            return Task.CompletedTask;
        });
        await Case("actual_native_backend_matching_recipe_keeps_case_and_source_trim_compatibility", () =>
        {
            var at = DateTimeOffset.UtcNow; var a = new ST_MANUAL_MOF_COMPLETION(at, .25, -.5) { RecipeId = " A " };
            Assert(ManualBackendProjection.Resolve("a", null, null, a) == (a, false));
            Assert(ManualBackendProjection.Resolve("a", "A", at.AddMinutes(-1), a) == (a, false)); return Task.CompletedTask;
        });
        await Case("actual_native_backend_legacy_unknown_recipe_keeps_old_explicit_product_policy", () =>
        {
            var at = DateTimeOffset.UtcNow; var legacy = new ST_MANUAL_MOF_COMPLETION(at, .25, -.5);
            Assert(ManualBackendProjection.Resolve("B", null, null, legacy) == (legacy, false));
            Assert(ManualBackendProjection.Resolve("B", "B", null, legacy) == (legacy, false));
            Assert(ManualBackendProjection.Resolve("B", "A", null, legacy) == (null, true));
            Assert(ManualBackendProjection.Resolve("B", "A", null, legacy with { ShiftOffsetX = 0, ShiftOffsetY = 0 }) == (null, false)); return Task.CompletedTask;
        });
        await Case("actual_native_backend_null_or_pre_product_history_does_not_invent_current_shift", () =>
        {
            var at = DateTimeOffset.UtcNow; var a = new ST_MANUAL_MOF_COMPLETION(at, .25, -.5) { RecipeId = "A" };
            Assert(ManualBackendProjection.Resolve("A", "A", at, null) == (null, false));
            Assert(ManualBackendProjection.Resolve("A", "A", at.AddSeconds(1), a) == (null, false));
            Assert(ManualBackendProjection.Resolve("A", "A", at, a) == (a, false)); return Task.CompletedTask;
        });
    }
}
