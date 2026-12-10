using Drilling.Common.Interface;

internal static partial class Program
{
    private static async Task ServiceCases()
    {
        await Run("increasing response uses measured positive W-per-degree secant", async () =>
        {
            var session = new SyntheticSession((head, angle) => angle * .01); var table = new RecordingTable();
            var head = (await Measure("increasing-secant", [Target()], session, table)).Heads.Single();
            Check(head.State == "OK" && head.Samples.Count == 3, "Increasing curve did not converge");
            var a = head.Samples[0]; var b = head.Samples[1]; Near(b.Angle - a.Angle, 10, "First no-slope probe must be 10 degrees");
            var slope = (b.Power - a.Power) / (b.Angle - a.Angle); Near(slope, .01, "Positive signed W/deg");
            Near(head.Samples[2].Angle, b.Angle + (1 - b.Power) / slope, "Measured secant candidate");
            Check(session.Moves.Count == 2 && table.Saved.Count == 1, "No-table first sample must not issue an ATT move");
        });
        await Run("decreasing response retains negative signed W-per-degree", async () =>
        {
            var session = new SyntheticSession((head, angle) => 3 - angle * .01, 150);
            var head = (await Measure("decreasing-secant", [Target(watts: 2)], session)).Heads.Single();
            Check(head.State == "OK" && head.Samples.Count == 3, "Decreasing response did not converge");
            var a = head.Samples[0]; var b = head.Samples[1]; var slope = (b.Power - a.Power) / (b.Angle - a.Angle);
            Near(slope, -.01, "Negative signed W/deg"); Near(head.Samples[2].Angle, b.Angle + (2 - b.Power) / slope, "Negative-slope secant");
        });
        await Run("bracket selection interpolates between measured low and high W", async () =>
        {
            var session = new SyntheticSession((head, angle) => Math.Pow(angle / 100, 2), 95);
            var head = (await Measure("bracket", [Target(tolerance: .003)], session)).Heads.Single();
            Check(head.State == "OK" && head.Samples.Count == 3, "Bracket fixture did not complete");
            var below = head.Samples[0]; var above = head.Samples[1]; Check(below.Power < 1 && above.Power > 1, "Fixture does not bracket target");
            var expected = below.Angle + (1 - below.Power) * (above.Angle - below.Angle) / (above.Power - below.Power);
            Near(head.Samples[2].Angle, expected, "Bracket candidate must use both measured points");
        });
        await Run("upper candidate clamp reaches 360 without exceeding software range", async () =>
        {
            var session = new SyntheticSession((head, angle) => angle * .005, 340);
            var head = (await Measure("upper-clamp", [Target(watts: 2, attempts: 3)], session)).Heads.Single();
            Check(head.State == "NG", "Unreachable target unexpectedly passed"); Near(head.Samples[2].Angle, 360, "Upper clamp");
            Check(session.Moves.All(move => move.Requested is >= 0 and <= 360), "Move outside 0..360");
        });
        await Run("lower candidate clamp reaches zero on negative slope", async () =>
        {
            var session = new SyntheticSession((head, angle) => 2 - angle * .01, 20);
            var head = (await Measure("lower-clamp", [Target(watts: 3, attempts: 3)], session)).Heads.Single();
            Check(head.State == "NG", "Unreachable target unexpectedly passed"); Near(head.Samples[2].Angle, 0, "Lower clamp");
        });
        await Run("zero-degree starting position remains a valid measured point", async () =>
        {
            var session = new SyntheticSession((head, angle) => angle * .01, 0);
            var head = (await Measure("zero-boundary", [Target(watts: .1)], session)).Heads.Single();
            Check(head.State == "OK", "Zero-boundary measurement failed"); Near(head.InitialAngle!.Value, 0, "Zero initial angle discarded");
            Near(head.Samples[0].Angle, 0, "First point must retain zero"); Near(session.Moves.First().Requested, 10, "Zero should probe 10 degrees");
        });
        await Run("flat response probes new finite angles and ends NG without table update", async () =>
        {
            var session = new SyntheticSession((head, angle) => .5); var table = new RecordingTable();
            var head = (await Measure("flat", [Target(attempts: 6)], session, table)).Heads.Single();
            Check(head.State == "NG" && head.Samples.Count == 6 && table.Saved.IsEmpty, "Flat response status/store wrong");
            Check(head.Samples.Select(sample => sample.Angle).Distinct().Count() == 6 && head.Samples.All(sample => double.IsFinite(sample.Angle) && sample.Angle is >= 0 and <= 360), "Flat fallback repeats or leaves range");
        });
        await Run("actual readback rather than requested angle drives calculation and save", async () =>
        {
            var session = new SyntheticSession((head, angle) => angle * .01) { Readback = (head, requested) => requested - .25 };
            var table = new RecordingTable(); var head = (await Measure("readback", [Target(tolerance: .003)], session, table)).Heads.Single();
            Check(head.State == "OK", "Readback fixture did not converge");
            var moves = session.Moves.ToArray(); Near(head.Samples[1].Angle, moves[0].Readback, "Measured angle should be actual readback");
            Check(Math.Abs(moves[0].Requested - head.Samples[1].Angle) > .1, "Fixture readback does not differ");
            Near(table.Saved.Single().Angle, head.Samples.Last().Angle, "Stored angle must be measured readback");
            Near(table.Saved.Single().Power, head.Samples.Last().Power, "Stored W must be measured W");
        });
        await Run("multiple sensor reads are averaged and final actual W is saved", async () =>
        {
            var values = new Queue<double>([.600, .605, .610]);
            var session = new SyntheticSession((head, angle) => 0) { ReadOverride = (target, token) => Task.FromResult(values.Dequeue()) };
            var table = new RecordingTable(80); var head = (await Measure("average", [Target(watts: .6, tolerance: .01, samples: 3)], session, table)).Heads.Single();
            Check(head.State == "OK", "Average fixture failed"); Near(head.Samples.Single().Power, .605, "Sample mean");
            Near(head.Samples.Single().Error, .005, "Measured minus requested W"); Near(table.Saved.Single().Power, .605, "Save must not substitute requested .6 W");
            Near(session.Moves.Single().Requested, 80, "Table seed should issue move before measuring");
        });
        await Run("read failure ends measurement and finishes without saving", async () =>
        {
            var session = new SyntheticSession((head, angle) => 0) { ReadOverride = (target, token) => throw new IOException("synthetic sensor read failure") };
            var table = new RecordingTable(); var head = (await Measure("read-failure", [Target()], session, table)).Heads.Single();
            Check(head.State == "ERROR" && head.Message.Contains("sensor read failure") && table.Saved.IsEmpty, "Read error lost or saved");
            Check(session.Begins[1] == 1 && session.Ends[1] == 1 && session.Finishes[1] == 1, "Read failure cleanup missing");
        });
        await Run("prepare failure still finishes the head and does not save", async () =>
        {
            var session = new SyntheticSession((head, angle) => 1) { FailPrepare = true }; var table = new RecordingTable();
            var head = (await Measure("prepare-failure", [Target()], session, table)).Heads.Single();
            Check(head.State == "ERROR" && session.Begins.IsEmpty && session.Finishes[1] == 1 && table.Saved.IsEmpty, "Prepare failure did not isolate/finish head");
        });
        await Run("invalid initial ATT readback fails before measurement or store", async () =>
        {
            var session = new SyntheticSession((head, angle) => 1, -1); var table = new RecordingTable();
            var head = (await Measure("invalid-initial-readback", [Target()], session, table)).Heads.Single();
            Check(head.State == "ERROR" && session.Begins.IsEmpty && session.Finishes[1] == 1 && table.Saved.IsEmpty, "Invalid initial angle reached measurement");
        });
        await Run("cancellation during sampling finishes without saving", async () =>
        {
            using var cancel = new CancellationTokenSource();
            var session = new SyntheticSession((head, angle) => 0) { ReadOverride = (target, token) => { cancel.Cancel(); return Task.FromCanceled<double>(token); } };
            var table = new RecordingTable(); var head = (await Measure("cancelled", [Target()], session, table, cancel.Token)).Heads.Single();
            Check(head.State == "STOPPED" && table.Saved.IsEmpty && session.Ends[1] == 1 && session.Finishes[1] == 1, "Cancelled run saved or missed cleanup");
        });
        await Run("cleanup failure prevents success table write", async () =>
        {
            var session = new SyntheticSession((head, angle) => 1) { FailFinish = true }; var table = new RecordingTable();
            var head = (await Measure("cleanup-failure", [Target()], session, table)).Heads.Single();
            Check(head.State == "ERROR" && table.Saved.IsEmpty && head.Message.Contains("종료"), "Cleanup failure still saved/passed");
        });
        await Run("actual service retains distinct sensor and later Finish error traces", async () =>
        {
            var session = new SyntheticSession((head, angle) => 0) { FailFinish = true, ReadOverride = (target, token) => throw new IOException("SENSOR_FIRST_CAUSE") };
            var table = new RecordingTable(); var head = (await Measure("sensor-and-finish-failure", [Target()], session, table)).Heads.Single();
            var causes = head.Trace.Where(trace => trace.Event == "HEAD_ERROR").Select(trace => trace.Detail).ToArray();
            Check(head.State == "ERROR" && table.Saved.IsEmpty && causes.Any(cause => cause.Contains("SENSOR_FIRST_CAUSE")) && causes.Any(cause => cause.Contains("synthetic cleanup failure")), "Service lost distinct error boundary evidence");
        });
        await Run("actual service separates last measured angle from later position before read failure", async () =>
        {
            var reads = 0; var session = new SyntheticSession((head, angle) => angle * .02, 10)
            { ReadOverride = (target, token) => ++reads == 1 ? Task.FromResult(.2) : throw new IOException("SECOND_SENSOR_READ_FAILED") };
            var table = new RecordingTable(); var head = (await Measure("moved-then-read-failure", [Target()], session, table)).Heads.Single();
            Check(head.State == "ERROR" && head.Samples.Count == 1 && table.Saved.IsEmpty, "Read-after-move failure fixture wrong");
            Near(head.Samples[0].Angle, 10, "Last measured angle"); Near(head.Samples[0].Power, .2, "Last measured W"); Near(head.Angle!.Value, 20, "Latest position after failed next read");
        });
        await Run("table write failure is separate from target reach", async () =>
        {
            var session = new SyntheticSession((head, angle) => 1); var table = new RecordingTable() { FailSave = true };
            var head = (await Measure("save-failure", [Target()], session, table)).Heads.Single();
            Check(head.State == "ERROR" && head.TableState == "ERROR" && head.Samples.Single().Result == "OK", "Save failure confused with measurement outcome");
        });
        await Run("stage precondition failure stops before all head sessions", async () =>
        {
            var session = new SyntheticSession((head, angle) => 1) { FailStage = true }; var table = new RecordingTable();
            var snapshot = await Measure("stage-failure", [Target(), Target(2)], session, table);
            Check(snapshot.StageState == "ERROR" && snapshot.Heads.All(head => head.State == "ERROR") && session.Begins.IsEmpty && table.Saved.IsEmpty, "Stage failure reached measurement");
        });
        await Run("separate Heads keep independent samples positions and saved values", async () =>
        {
            var session = new SyntheticSession((head, angle) => head == 1 ? angle * .01 : 3 - angle * .01); var table = new RecordingTable();
            var snapshot = await Measure("two-heads", [Target(), Target(2, watts: 2)], session, table);
            Check(snapshot.Heads.All(head => head.State == "OK") && table.Saved.Count == 2, "Independent heads failed");
            foreach (var head in snapshot.Heads) { Near(head.Samples.Last().Angle, 100, "Head-specific convergence"); Check(session.Finishes[head.Target.HeadNo] == 1, "Head cleanup missing"); }
            Check(table.Saved.Select(row => row.Head).Order().SequenceEqual([1, 2]), "Head table identity crossed");
        });
        await Run("duplicate Head or shared sensor is rejected before execution", () => Sync(() =>
        {
            Throws<ArgumentException>(() => CPowerMeasureService.ValidateTargets([Target(), Target()]));
            Throws<ArgumentException>(() => CPowerMeasureService.ValidateTargets([Target(), Target(2) with { PowerMeterNo = 0 }]));
        }));
    }
}
