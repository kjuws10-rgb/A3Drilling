using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Drilling.Common.Interface;
using Drilling.File.Parser;
using Drilling.File.PowerTable;

internal static partial class Program
{
    private static void AuditDecision(ST_POWER_CORRECTION_DECISION decision, List<ST_POWER_MEASURE_SAMPLE> samples, double target)
    {
        Near(decision.NextAngle, LegacyPowerCorrection.NextAngle(samples, target), "c8 pure correction parity", 1e-9);
        Near(decision.CurrentAngle, samples.Last().Angle, "Decision current angle");
        Near(decision.RequestedDeltaAngle, decision.NextAngle - decision.CurrentAngle, "Requested angular delta");
        Near(decision.NextAngle, Math.Clamp(decision.RawNextAngle, 0, 360), "Raw/clamped candidate relation");
        Check(decision.WasClamped == (decision.RawNextAngle != decision.NextAngle), "Clamped flag mismatch");
        var a = decision.Reference1; var b = decision.Reference2;
        foreach (var reference in b is null ? new[] { a } : new[] { a, b })
            Check(samples.Any(sample => sample.Attempt == reference.Attempt && sample.Angle == reference.Angle && sample.Power == reference.Power), "Decision reference not an actual measured sample");
        if (b is not null && a.Angle != b.Angle)
            Near(decision.SlopeWPerDegree!.Value, (b.Power - a.Power) / (b.Angle - a.Angle), "Signed measured W/degree");
        else Check(decision.SlopeWPerDegree is null, "Slope invented without two distinct angular points");
        if (decision.Method is "BRACKET" or "SECANT")
        {
            Check(b is not null && b.Power != a.Power, "Linear decision lacks distinct measured powers");
            Near(decision.RawNextAngle, a.Angle + (target - a.Power) * (b!.Angle - a.Angle) / (b.Power - a.Power), "Raw linear candidate");
        }
        else if (decision.Method == "PROBE") Near(decision.RawNextAngle, a.Angle + decision.ProbeStep!.Value, "Raw probe step");
        else Check(decision.Method == "NO_NEW_ANGLE", "Unknown correction method " + decision.Method);
    }
    private static async Task TraceCases()
    {
        await Run("trace callback failure cannot alter measurement cleanup or table success", async () =>
        {
            var table = new RecordingTable(); var session = new SyntheticSession((head, angle) => 1);
            var snapshot = await Measure("throwing-live-log", [Target()], session, table, throwFromSink: true);
            Check(snapshot.Heads.Single().State == "OK" && table.Saved.Count == 1 && session.Finishes[1] == 1, "Optional logging failure changed controller result");
            Check(snapshot.Heads.Single().Trace.Any(trace => trace.Event == "TABLE_SAVED"), "Snapshot evidence lost when sink failed");
        });
        await Run("new correction decisions equal exact c8 projection on 131 histories", () => Sync(() =>
        {
            var method = typeof(CPowerMeasureService).GetMethod("NextDecision", BindingFlags.NonPublic | BindingFlags.Static) ?? throw new Exception("Production NextDecision missing");
            var random = new Random(1271);
            for (var seed = 0; seed < 128; seed++)
            {
                var target = .1 + random.NextDouble() * 3; var points = new List<ST_POWER_MEASURE_SAMPLE>();
                for (var attempt = 1; attempt <= 1 + seed % 8; attempt++)
                {
                    var angle = random.Next(0, 361); var power = seed % 7 == 0 ? .5 : random.NextDouble() * 4;
                    points.Add(new(attempt, angle, power, power - target, power < target ? "LOW" : "HIGH"));
                }
                AuditDecision((ST_POWER_CORRECTION_DECISION)method.Invoke(null, [points, target])!, points, target);
            }
            var saturated = new[] { 180d, 190, 170, 200, 160, 220, 140, 260, 100, 340, 20, 360, 0 }
                .Select((angle, index) => new ST_POWER_MEASURE_SAMPLE(index + 1, angle, .5, -.5, "LOW")).ToList();
            var decision = (ST_POWER_CORRECTION_DECISION)method.Invoke(null, [saturated, 1d])!;
            Check(decision.Method == "NO_NEW_ANGLE", "Saturated probe fixture did not reach terminal decision"); AuditDecision(decision, saturated, 1);
            var duplicateAngle = new List<ST_POWER_MEASURE_SAMPLE> { new(1, 100, .5, -.5, "LOW"), new(2, 100, 1.5, .5, "HIGH") };
            AuditDecision((ST_POWER_CORRECTION_DECISION)method.Invoke(null, [duplicateAngle, 1d])!, duplicateAngle, 1);
            var visitedClamp = new List<ST_POWER_MEASURE_SAMPLE> { new(1, 350, 1.75, -.25, "LOW"), new(2, 360, 1.8, -.2, "LOW") };
            var probe = (ST_POWER_CORRECTION_DECISION)method.Invoke(null, [visitedClamp, 2d])!;
            Check(probe.Method == "PROBE" && probe.SlopeRole == "OBSERVATION_ONLY", "Visited secant clamp should preserve slope as observation and fall back to probe");
            Near(probe.NextAngle, 340, "Probe after already-visited secant clamp"); AuditDecision(probe, visitedClamp, 2);
        }));
        await Run("last-read UTC precedes cooling and measurement trace publication", async () =>
        {
            DateTimeOffset lastRead = default;
            var session = new SyntheticSession((head, angle) => 1) { ReadOverride = (target, token) => { lastRead = DateTimeOffset.UtcNow; return Task.FromResult(1d); } };
            var target = Target() with { Options = Target().Options with { CoolingTimeMs = 80 } };
            var head = (await Measure("last-read-time", [target], session)).Heads.Single();
            var measured = head.Samples.Single(); var trace = head.Trace.Single(entry => entry.Event == "MEASURED");
            Check(measured.MeasuredAtUtc >= lastRead && measured.MeasuredAtUtc < trace.AtUtc - TimeSpan.FromMilliseconds(50), "Last-read timestamp was recorded after cooling instead of at read completion");
        });
        await Run("snapshot callback raw averages signed decisions and move identities agree", () => Sync(() =>
        {
            foreach (var run in ObservedRuns)
            {
                Check(!string.IsNullOrWhiteSpace(run.Snapshot.RunId), "Missing run identity");
                var all = run.Snapshot.Heads.SelectMany(head => head.Trace).OrderBy(trace => trace.Sequence).ToArray();
                Check(all.Select(trace => trace.Sequence).SequenceEqual(Enumerable.Range(1, all.Length).Select(n => (long)n)), "Run sequence gap/duplicate");
                Check(all.Select(trace => trace.Sequence).SequenceEqual(run.Callback.OrderBy(trace => trace.Sequence).Select(trace => trace.Sequence)), "Callback/snapshot event mismatch");
                foreach (var head in run.Snapshot.Heads)
                {
                    if (head.Trace.Count > 0) Check(head.Trace is ICollection<ST_POWER_MEASURE_TRACE> list && list.IsReadOnly, "Head trace is mutable");
                    foreach (var trace in head.Trace)
                    {
                        Check(trace.RunId == run.Snapshot.RunId && trace.Origin == "SYNTHETIC_HARNESS" && trace.HeadNo == head.Target.HeadNo && trace.PowerMeterNo == head.Target.PowerMeterNo, "Run/Head/sensor/origin identity crossed");
                        Check(trace.AtUtc.Offset == TimeSpan.Zero && trace.ElapsedMs >= 0, "Trace timestamp not UTC/elapsed");
                        if (trace.Event == "MEASURED")
                        {
                            var sample = trace.Measurement ?? throw new Exception("Measured event lacks sample");
                            Check(sample.Readings.Count == head.Target.Options.MeasureCount, "Raw reading evidence missing");
                            Near(sample.Power, sample.Readings.Average(), "Independent sensor-read mean"); Near(sample.Error, sample.Power - head.Target.TargetPower, "Signed W error");
                            Check(sample.Result == (Math.Abs(sample.Error) <= head.Target.Options.Tolerance ? "OK" : sample.Error < 0 ? "LOW" : "HIGH"), "Power result classification mismatch");
                            Near(trace.ActualAngle!.Value, sample.Angle, "Trace actual measured angle"); Check(trace.RequestedAngle == sample.RequestedAngle && sample.MoveRequested == sample.RequestedAngle.HasValue, "Requested/moved/readback distinction lost");
                            Check(sample.MeasuredAtUtc.HasValue && sample.MeasuredAtUtc.Value <= trace.AtUtc, "Measurement timestamp follows its trace");
                            if (sample.MoveRequested) Check(head.Trace.Any(move => move.Event == "MOVE_CONFIRMED" && move.Attempt == sample.Attempt && move.RequestedAngle == sample.RequestedAngle && move.ActualAngle == sample.Angle), "Measured moved sample lacks actual readback confirmation");
                        }
                        if (trace.Decision is { } decision) AuditDecision(decision, head.Samples.Where(sample => sample.Attempt <= trace.Attempt).ToList(), head.Target.TargetPower);
                    }
                }
            }
            var decreasing = ObservedRuns.Single(run => run.Name == "decreasing-secant");
            Check(decreasing.Snapshot.Heads.Single().Trace.Any(trace => trace.Decision?.SlopeWPerDegree < 0), "Negative slope absent from actual evidence");
            Check(ObservedRuns.Where(run => run.Name is "upper-clamp" or "lower-clamp").All(run => run.Snapshot.Heads.Single().Trace.Any(trace => trace.Decision?.WasClamped == true)), "Clamp evidence missing");
            Check(ObservedRuns.Single(run => run.Name == "flat").Snapshot.Heads.Single().Trace.Any(trace => trace.Decision is { SlopeWPerDegree: 0, SlopeRole: "OBSERVATION_ONLY" }), "Observed flat 0 W/degree was suppressed or used as angle estimate");
        }));
        await Run("actual service outcomes keep compact summaries while full memory evidence stays tested", () => Sync(() =>
        {
            SharedLogConfig = FixtureConfig("all-controller-runs"); var outputs = new List<object>(); var index = 0;
            foreach (var run in ObservedRuns)
            {
                var allTrace = run.Snapshot.Heads.SelectMany(head => head.Trace).ToArray();
                var started = allTrace.Length == 0 ? DateTimeOffset.UtcNow : allTrace.Min(trace => trace.AtUtc).AddMilliseconds(-1);
                var report = new ST_POWER_MEASURE_REPORT("SYNTHETIC_" + run.Name, "HARNESS", started, DateTimeOffset.UtcNow,
                    run.Snapshot, run.Snapshot.Heads.ToDictionary(head => head.Target.HeadNo, _ => true))
                { ExecutionMode = index++ % 2 == 0 ? "MANUAL" : "AUTO", Trigger = "SYNTHETIC_CONTROL" };
                var path = SaveShared(report); var tag = IndependentTag(run.Snapshot.RunId); var lines = ReadCompact(path).Where(line => line.Tag == tag).ToArray();
                Check(lines.Any(line => line.Label == "ID" && line.Body == run.Snapshot.RunId), "Full RunId context missing");
                Check(lines.Any(line => line.Label == "결과" || line.Label == "오류" || line.Label == "상태"), "Terminal head/stage outcome missing");
                outputs.Add(new { caseName = run.Name, runId = run.Snapshot.RunId, tag, physicalLines = lines.Length });
            }
            Evidence.Add(new { caseName = "all-compact-outputs", synthetic = true, compactLog = CPowerUnifiedLogFile.GetPath(SharedLogConfig), outputs });
        }));
        await Run("legacy projection exact original SHA provenance is intact", () => Sync(() =>
        {
            using var audit = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryPath(), "legacy-projection.json")));
            Check(audit.RootElement.GetProperty("sourceCommit").GetString() == "c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9", "Legacy commit drift");
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(DirectoryPath(), "LegacyPowerCorrection.g.cs")))).ToLowerInvariant();
            Check(hash == audit.RootElement.GetProperty("projectionSha256").GetString(), "Legacy pure projection changed after audit");
        }));
    }
}
