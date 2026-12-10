using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Drilling.Common.Interface;
using Drilling.File.PowerTable;
using Drilling.UI.Menu.Menus;

internal static partial class Program
{
    private static async Task MonitorCases()
    {
        await Run("actual Monitor observer logs initial position without inventing a measured slope", () => Sync(() =>
        {
            var log = new CMenuMonitor.SyntheticMonitorLog(initial: 80); Near(log.SelectAndLog(1, []), 80, "Monitor initial selection");
            var report = log.Finish("STOPPED"); var initial = report.Snapshot.Heads.Single().Trace.Single(trace => trace.Event == "INITIAL_POSITION");
            Near(initial.RequestedAngle!.Value, 80, "Initial requested evidence"); Check(initial.ActualAngle is null && initial.Decision is null && initial.ReferenceAngleBasis == "REQUESTED_SETPOINT", "Initial request became a measured position/slope");
        }));
        await Run("actual Monitor boundary bisection is distinct from common secant calculation", () => Sync(() =>
        {
            var log = new CMenuMonitor.SyntheticMonitorLog(); Near(log.SelectAndLog(2, new[] { new ST_POWER_METER_TUNE_SAMPLE(1, 55, .55, -.45, "LOW") }), 207.5, "Monitor boundary midpoint");
            var report = log.Finish("WARN"); var decision = report.Snapshot.Heads.Single().Trace.Single(trace => trace.Decision is not null).Decision!;
            Check(decision.Method == "MONITOR_BOUNDARY_BISECTION", "Monitor algorithm mislabeled"); Near(decision.RawNextAngle, 207.5, "Boundary raw midpoint");
            CPowerUnifiedLogFile.Append(SharedLogConfig!, report);
        }));
        await Run("actual Monitor direction uses signed requested-angle observations", () => Sync(() =>
        {
            var log = new CMenuMonitor.SyntheticMonitorLog(target: 2);
            var chosen = log.SelectAndLog(3, new[] { new ST_POWER_METER_TUNE_SAMPLE(1, 150, 1.5, -.5, "LOW"), new ST_POWER_METER_TUNE_SAMPLE(2, 160, 1.4, -.6, "LOW") });
            Near(chosen, 75, "Negative slope chooses lower boundary midpoint");
            var report = log.Finish("NG"); var decision = report.Snapshot.Heads.Single().Trace.Single(trace => trace.Decision is not null).Decision!;
            Near(decision.SlopeWPerDegree!.Value, -.01, "Monitor negative W/degree"); Check(decision.SlopeRole == "REQUESTED_ANGLE_DIRECTION", "Requested-angle slope role lost");
            CPowerUnifiedLogFile.Append(SharedLogConfig!, report);
        }));
        await Run("actual Monitor guarded bracket evidence matches existing guard and rounding", () => Sync(() =>
        {
            var log = new CMenuMonitor.SyntheticMonitorLog();
            Near(log.SelectAndLog(3, new[] { new ST_POWER_METER_TUNE_SAMPLE(1, 0, .9999, -.0001, "LOW"), new ST_POWER_METER_TUNE_SAMPLE(2, 100, 2, 1, "HIGH") }), 10, "Existing 10 percent bracket guard");
            var report = log.Finish("NG", "Synthetic decision-only fixture; target arrival not evaluated"); var decision = report.Snapshot.Heads.Single().Trace.Single(trace => trace.Decision is not null).Decision!;
            Check(decision.Method == "MONITOR_GUARDED_BRACKET" && decision.SlopeRole == "REQUESTED_ANGLE_ESTIMATE", "Monitor guarded estimate role lost"); Near(decision.RawNextAngle, 10, "Raw Monitor candidate is after existing bracket guard");
            CPowerUnifiedLogFile.Append(SharedLogConfig!, report);
        }));
        await Run("actual Monitor visited midpoint fallback is reflected in readable summary", () => Sync(() =>
        {
            var log = new CMenuMonitor.SyntheticMonitorLog();
            var chosen = log.SelectAndLog(4, new[]
            {
                new ST_POWER_METER_TUNE_SAMPLE(1, 45, .4, -.6, "LOW"),
                new ST_POWER_METER_TUNE_SAMPLE(2, 90, .5, -.5, "LOW"),
                new ST_POWER_METER_TUNE_SAMPLE(3, 225, .2, -.8, "LOW")
            });
            Near(chosen, 157.5, "Existing Monitor largest-gap fallback after visited midpoint");
            var report = log.Finish("NG", "Synthetic visited-midpoint fixture; target arrival not evaluated");
            var decision = report.Snapshot.Heads.Single().Trace.Single(trace => trace.Decision is not null).Decision!;
            Near(decision.RawNextAngle, 225, "Monitor raw boundary midpoint"); Near(decision.NextAngle, 157.5, "Selected fallback angle");
            var path = CPowerUnifiedLogFile.Append(SharedLogConfig!, report);
            var line = ReadLogLines(path).Skip(1).Single(value => { var fields = ParseLogRecord(value); return fields["RunId"] == report.Snapshot.RunId && fields["Event"] == "CORRECTION_DECISION"; });
            var summary = line[..line.IndexOf(" | ", StringComparison.Ordinal)];
            Check(summary.Contains("정규화") && summary.Contains("기방문") && summary.Contains("대체") && summary.Contains("157.5"), "Readable midpoint description omitted normalization/visited replacement");
        }));
        await Run("actual Monitor keeps raw W requested reference and fresh cached actual separate", () => Sync(() =>
        {
            var log = new CMenuMonitor.SyntheticMonitorLog(head: 3, sensor: 7);
            log.Record(1, 61, .605, Array.AsReadOnly(new[] { .6, .61 }), CMenuMonitor.SyntheticSnapshot(60));
            var report = log.Finish("NG"); var head = report.Snapshot.Heads.Single(); var trace = head.Trace.Single(entry => entry.Event == "MEASURED");
            Near(trace.RequestedAngle!.Value, 61, "Monitor requested angle"); Near(trace.ActualAngle!.Value, 60, "Cached actual observation");
            Near(trace.Measurement!.Angle, 61, "Monitor correction references use requested setpoint"); Near(trace.Measurement.Power, .605, "Raw Monitor W"); Near(trace.Measurement.Error, -.395, "Monitor signed error");
            Check(trace.Measurement.Readings.SequenceEqual([.6, .61]) && trace.HeadNo == 3 && trace.PowerMeterNo == 7, "Monitor raw samples/sensor/head crossed");
            Check(report.Source == "MONITOR_POWER_TUNE" && report.ExecutionMode == "MANUAL" && report.Trigger == "MONITOR_START" && head.TableState == "NOT_APPLICABLE", "Monitor report provenance/storage policy wrong");
        }));
        await Run("actual Monitor invalid stale and non-arrived snapshots leave Actual null", () => Sync(() =>
        {
            foreach (var position in new[] { CMenuMonitor.SyntheticSnapshot(valid: false), CMenuMonitor.SyntheticSnapshot(fresh: false), CMenuMonitor.SyntheticSnapshot(inPosition: false) })
            {
                var log = new CMenuMonitor.SyntheticMonitorLog(); log.Record(1, 61, 1, new[] { 1d, 1d }, position);
                var head = log.Finish("STOPPED").Snapshot.Heads.Single(); Check(head.Angle is null && head.Trace.Single(trace => trace.Event == "MEASURED").ActualAngle is null, "Cached position acceptance invented an arrival/readback");
            }
        }));
        await Run("actual Monitor cancel NG and error records join common log without head/sensor mixup", () => Sync(() =>
        {
            var config = SharedLogConfig ?? throw new Exception("Shared actual service log fixture missing"); var path = CPowerUnifiedLogFile.Append(config, LogReport("COMMON_WITH_MONITOR"));
            var states = new[] { "STOPPED", "WARN", "ERROR" }; var runIds = new HashSet<string>();
            for (var index = 0; index < states.Length; index++)
            {
                var log = new CMenuMonitor.SyntheticMonitorLog(head: index + 2, sensor: 7 - index);
                log.SelectAndLog(1, []); log.Record(1, 55, .6, new[] { .5, .7 }, CMenuMonitor.SyntheticSnapshot(inPosition: false));
                var report = log.Finish(states[index]); runIds.Add(report.Snapshot.RunId);
                Check(CPowerTableFile.SaveReport(config, report) == path, "Monitor selected separate file");
            }
            var rows = ReadUnified(path); var results = rows.Where(row => row["RecordKind"] == "RESULT" && row["Source"] == "MONITOR_POWER_TUNE" && runIds.Contains(row["RunId"])).ToArray();
            Check(results.Length == 3 && results.Select(row => row["HeadState"]).ToHashSet().SetEquals(["STOPPED", "NG", "ERROR"]), "Monitor terminal outcomes omitted/misclassified");
            foreach (var row in results) { Check(row["Actual_ATT_deg"] == "" && row["Requested_ATT_deg"] == "55", "Monitor requested value filled missing actual"); Check(int.Parse(row["Head"], CultureInfo.InvariantCulture) + int.Parse(row["Sensor"], CultureInfo.InvariantCulture) == 9, "Monitor Head/sensor identities crossed"); }
            Evidence.Add(new { caseName = "actual-monitor-shared-output", synthetic = true, unifiedLog = path });
        }));
        await Run("Monitor observer next candidates equal projected control on 128 histories", () => Sync(() =>
        {
            var random = new Random(1291);
            for (var seed = 0; seed < 128; seed++)
            {
                var history = Enumerable.Range(1, 1 + seed % 6).Select(attempt => { var power = .1 + random.NextDouble() * 2; return new ST_POWER_METER_TUNE_SAMPLE(attempt, random.NextDouble() * 360, power, power - 1, power < 1 ? "LOW" : "HIGH"); }).ToArray();
                var log = new CMenuMonitor.SyntheticMonitorLog(); var selected = log.SelectAndLog(history.Length + 1, history);
                var trace = log.Finish("NG").Snapshot.Heads.Single().Trace.Single(entry => entry.Decision is not null);
                Near(trace.Decision!.NextAngle, selected, "Observer changed actual Monitor selected candidate");
                Check(trace.ReferenceAngleBasis == "REQUESTED_SETPOINT", "Monitor histories mislabeled as measured-angle basis");
            }
        }));
        await Run("Monitor pure projection is exact normalized baseline text with intact source SHA", () => Sync(() =>
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryPath(), "monitor-projection.json"))); var audit = document.RootElement;
            Check(audit.GetProperty("calculationIdenticalToBaseline").GetBoolean() && audit.GetProperty("calculationNormalizedSha256").GetString() == audit.GetProperty("baselineCalculationNormalizedSha256").GetString(), "Monitor control projection changed from baseline");
            var root = Path.GetFullPath(Path.Combine(DirectoryPath(), "../.."));
            foreach (var file in audit.GetProperty("sourceFiles").EnumerateArray()) Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file.GetProperty("path").GetString()!)))).ToLowerInvariant() == file.GetProperty("sha256").GetString(), "Monitor projection source drift after extraction");
            Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(DirectoryPath(), "MonitorPureProjection.g.cs")))).ToLowerInvariant() == audit.GetProperty("projectionSha256").GetString(), "Monitor generated projection changed");
        }));
    }
}
