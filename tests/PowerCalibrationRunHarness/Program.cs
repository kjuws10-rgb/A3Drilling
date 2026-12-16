using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.PowerTable;

var passed = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task ExpectFailure(Func<Task> action)
{
    try { await action(); } catch { return; }
    throw new Exception("Expected a synthetic failure.");
}
async Task Case(string name, Func<Task> action) { await action(); passed++; Console.WriteLine("PASS " + name); }
ST_POWER_MEASURE_TARGET[] Targets() => [new(1, 0, 1, new("FINE", 0, 1, 0) { CoolingTimeMs = 0, MaximumAttempts = 2 })];
CPowerMeasureRun Create(CManager manager, List<ST_POWER_MEASURE_REPORT> reports, bool automatic = false,
    Action<ST_POWER_MEASURE_REPORT>? intercept = null) => new(manager, new("synthetic-recipe"), Targets(), automatic,
        (_, _) => new Table(), report => { intercept?.Invoke(report); CPowerTableFile.SaveReport(manager.ConfigRoot, report); reports.Add(report); });
string[] Events(IEnumerable<ST_POWER_MEASURE_REPORT> reports) => reports.SelectMany(report => report.Lifecycle).Select(entry => entry.Event).ToArray();

await Case("manual success emits heads once and durable save/release lifecycle", async () =>
{
    var manager = new CManager(); var reports = new List<ST_POWER_MEASURE_REPORT>(); var run = Create(manager, reports);
    await run.Execute(default); await run.DisposeAsync();
    Check(reports.Count(report => report.IncludeHeadResults) == 1, "Heads duplicated.");
    Check(reports.All(report => report.ExecutionMode == "MANUAL" && report.Trigger == "MANUAL_POWER_PANEL"), "Manual context lost.");
    Check(new[] { "PREPARED", "REPORT_SAVED", "MEASURED", "RECIPE_SAVE_REQUEST", "SAVED", "RELEASED" }.All(Events(reports).Contains), "Lifecycle missing.");
    Check(reports.SelectMany(report => report.Lifecycle).Select(entry => entry.Sequence).Distinct().Count() == Events(reports).Length, "Lifecycle duplicated.");
    Check(manager.Scenario.OffAttempts == 1 && manager.Scenario.Saves == 1, "Dispose/save repeated.");
});
await Case("AUTO sequence uses same journal with explicit trigger", async () =>
{
    var reports = new List<ST_POWER_MEASURE_REPORT>(); await Create(new(), reports, true).Execute(default);
    Check(reports.All(report => report.ExecutionMode == "AUTO" && report.Trigger == "STAGE_TPM"), "AUTO sequence mislabeled.");
});
await Case("prepare failure still releases before lifecycle append", async () =>
{
    var manager = new CManager(); manager.Scenario.FailPrepare = true; var reports = new List<ST_POWER_MEASURE_REPORT>();
    await ExpectFailure(() => Create(manager, reports, intercept: _ => Check(manager.Scenario.OffAttempts == 1, "Log preceded cleanup attempt.")).Execute(default));
    Check(Events(reports).Contains("PREPARE_FAILED") && Events(reports).Contains("RELEASED"), "Preparation failure lost.");
    Check(reports.All(report => !report.IncludeHeadResults && report.Snapshot.Heads.Count == 0 && report.Snapshot.RunId.Length > 0), "Invented head result.");
});
await Case("measurement cancellation keeps stopped head and skips recipe", async () =>
{
    using var cancellation = new CancellationTokenSource();
    var manager = new CManager(); manager.Scenario.OnRead = cancellation.Cancel; var reports = new List<ST_POWER_MEASURE_REPORT>();
    await ExpectFailure(() => Create(manager, reports).Execute(cancellation.Token));
    Check(reports.Single(report => report.IncludeHeadResults).Snapshot.Heads.Single().State == "STOPPED", "Stopped head lost.");
    Check(manager.Scenario.Saves == 0 && manager.Scenario.OffAttempts == 1, "Cancel saved or skipped cleanup.");
});
foreach (var cancel in new[] { false, true }) await Case("recipe " + (cancel ? "cancellation" : "failure") + " is distinct from measurement OK", async () =>
{
    var manager = new CManager(); manager.Scenario.FailSave = !cancel; manager.Scenario.CancelSave = cancel;
    var reports = new List<ST_POWER_MEASURE_REPORT>(); await ExpectFailure(() => Create(manager, reports).Execute(default));
    Check(Events(reports).Contains(cancel ? "RECIPE_SAVE_STOPPED" : "RECIPE_SAVE_FAILED"), "Recipe outcome missing.");
    Check(!Events(reports).Contains("SAVED") && Events(reports).Contains("RELEASED"), "False recipe success.");
});
await Case("report transient failure retries heads exactly once after device cleanup", async () =>
{
    var manager = new CManager(); var reports = new List<ST_POWER_MEASURE_REPORT>(); var calls = 0;
    await ExpectFailure(() => Create(manager, reports, intercept: _ => { if (++calls == 1) throw new IOException("synthetic write failure before append"); }).Execute(default));
    Check(reports.Count(report => report.IncludeHeadResults) == 1 && manager.Scenario.Saves == 0, "Retry duplicated heads or saved recipe.");
    Check(Events(reports).Contains("REPORT_SAVE_FAILED") && Events(reports).Contains("RELEASED"), "Retry outcome lost.");
});
await Case("rollback failure stops automatic retry while still attempting OFF", async () =>
{
    var manager = new CManager(); var reports = new List<ST_POWER_MEASURE_REPORT>(); var calls = 0;
    await ExpectFailure(() => Create(manager, reports, intercept: _ => { calls++; var error = new IOException("synthetic rollback failure"); error.Data["PowerLogRollbackFailed"] = true; throw error; }).Execute(default));
    Check(calls == 1 && manager.Scenario.OffAttempts == 1 && manager.Scenario.Saves == 0, "Unsafe rollback retry/cleanup.");
});
await Case("post-save log failure must not claim recipe save failed", async () =>
{
    var manager = new CManager(); var reports = new List<ST_POWER_MEASURE_REPORT>(); var failed = false;
    await ExpectFailure(() => Create(manager, reports, intercept: report =>
    { if (!failed && report.Lifecycle.Any(entry => entry.Event == "SAVED")) { failed = true; throw new IOException("synthetic post-save append failure"); } }).Execute(default));
    Check(manager.Scenario.Saves == 1 && Events(reports).Contains("SAVED") && !Events(reports).Contains("RECIPE_SAVE_FAILED"), "Saved recipe mislabeled.");
});
await Case("release failure retained in final lifecycle", async () =>
{
    var manager = new CManager(); manager.Scenario.FailRelease = true; var reports = new List<ST_POWER_MEASURE_REPORT>();
    await ExpectFailure(() => Create(manager, reports).Execute(default));
    Check(Events(reports).Contains("RELEASE_FAILED") && !Events(reports).Contains("RELEASED"), "Release failure mislabeled.");
});
await Case("operation cleanup and log failures retain all three original errors", async () =>
{
    var manager = new CManager(); manager.Scenario.FailPrepare = true; manager.Scenario.FailRelease = true;
    var reports = new List<ST_POWER_MEASURE_REPORT>(); Exception? captured = null;
    try { await Create(manager, reports, intercept: _ => throw new IOException("synthetic log failure")).Execute(default); }
    catch (Exception error) { captured = error; }
    var errors = (captured as AggregateException)?.Flatten().InnerExceptions.Select(error => error.Message).ToArray() ?? [];
    Check(new[] { "synthetic preparation failure", "synthetic release failure", "synthetic log failure" }.All(errors.Contains), "An earlier operation error was masked by finally.");
    Check(manager.Scenario.OffAttempts == 1, "Cleanup not attempted before log failure.");
});
await Case("Head OK followed by Stage failure is not a successful saved run", async () =>
{
    var manager = new CManager(); manager.Scenario.StageFaultAfterHeadOk = true;
    var reports = new List<ST_POWER_MEASURE_REPORT>();
    await ExpectFailure(() => Create(manager, reports).Execute(default));
    Check(reports.Single(report => report.IncludeHeadResults).Snapshot.Heads.All(head => head.State == "OK"), "Fixture did not reach Head OK before Stage failure.");
    Check(Events(reports).Contains("FAILED") && Events(reports).Contains("RELEASED"), "Run failure or cleanup outcome lost.");
    Check(manager.Scenario.Saves == 0 && !Events(reports).Contains("SAVED"), "Head OK was mistaken for recipe save success.");
    var text = File.ReadAllText(CPowerUnifiedLogFile.GetPath(manager.ConfigRoot));
    Check(text.Contains("Stage feedback failure after Head OK") && text.Contains("FAILED") && text.Contains("RELEASED 정리 완료"), "Compact output hid Stage failure behind Head OK/cleanup.");
    Check(!text.Contains("Recipe SAVED"), "Compact output invented recipe save success.");
});
await Case("actual transaction service and writer persist one readable full-run log", async () =>
{
    var manager = new CManager(); var reports = new List<ST_POWER_MEASURE_REPORT>();
    await Create(manager, reports).Execute(default);
    var path = CPowerUnifiedLogFile.GetPath(manager.ConfigRoot);
    var rows = File.ReadAllLines(path).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
    Check(path.EndsWith("PowerCorrection.log") && rows.Count(row => row.Contains("[결과]") && row.Contains("[H01]")) == 1, "Persisted head duplicated or absent.");
    Check(rows.Any(row => row.Contains("Recipe SAVED")) && rows.Any(row => row.Contains("RELEASED 정리 완료")), "Persisted final lifecycle missing.");
    var runId = reports[0].Snapshot.RunId;
    var tag = "[#" + CPowerUnifiedLogFile.GetRunTag(runId) + "]";
    Check(rows.All(row => row.Contains(tag)) && rows.Count(row => row.Contains(runId)) == 1, "Compact tag/full ID mapping absent or repeated.");
    Check(rows.All(row => row.Length <= CPowerUnifiedLogFile.MaxLineLength) && rows.All(row => !row.Contains("Readings_W=") && !row.Contains("SchemaVersion=")), "Verbose fields or overlong lines remain.");
    Check(Directory.GetFiles(Path.GetDirectoryName(manager.ConfigRoot)!, "*.log", SearchOption.AllDirectories).Length == 1, "More than one result log.");
    Check(Directory.GetFiles(Path.GetDirectoryName(manager.ConfigRoot)!, "*.csv", SearchOption.AllDirectories).Length == 0, "A result CSV was generated.");
    Check(rows.Any(row => row.Contains("측정")), "Readable Korean measurement summary absent.");
});
Console.WriteLine($"PASS {passed}/{passed} exact transaction scenarios; managed device/recipe stand-ins; no equipment execution.");

sealed class Table : IPowerMeasureTable
{
    public ST_POWER_MEASURE_START FindStart(int headNo, double targetPower, CancellationToken token) => new(null, "synthetic current angle");
    public void SaveMeasurement(int headNo, double angle, double measuredPower, CancellationToken token) { }
}
