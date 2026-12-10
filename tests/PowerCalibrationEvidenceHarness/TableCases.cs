using System.Security.Cryptography;
using Drilling.Common.Interface;
using Drilling.File.Parser;
using Drilling.File.PowerTable;

internal static partial class Program
{
    private static string FixtureConfig(string caseName)
    {
        var root = Path.Combine(Artifacts, "synthetic-fixtures", caseName + "-" + Guid.NewGuid().ToString("N"), "Config"); Directory.CreateDirectory(root); return root;
    }
    private static void Seed(CPowerTableFile table, int head, params (double Angle, double Power)[] points)
    { foreach (var point in points) table.SaveMeasurement(head, point.Angle, point.Power, CancellationToken.None); }
    private static async Task TableCases()
    {
        await Run("real table resolves exact and increasing interpolation without extrapolation", () => Sync(() =>
        {
            var table = new CPowerTableFile(FixtureConfig("increasing-table")); Seed(table, 1, (0, 0), (100, 1), (200, 2));
            Near(table.ResolveAttenuatorAngle(1, 1), 100, "Exact table point"); Near(table.ResolveAttenuatorAngle(1, 1.5), 150, "Increasing interpolation");
            Throws<InvalidDataException>(() => table.ResolveAttenuatorAngle(1, 3)); Check(table.FindStart(1, 3, default).Angle is null, "Out-of-range start extrapolated");
        }));
        await Run("decreasing table interpolation preserves angle direction", () => Sync(() =>
        {
            var table = new CPowerTableFile(FixtureConfig("decreasing-table")); Seed(table, 1, (0, 3), (100, 2), (200, 1));
            Near(table.ResolveAttenuatorAngle(1, 1.5), 150, "Decreasing table interpolation"); Near(table.FindStart(1, 2.5, default).Angle!.Value, 50, "Decreasing FindStart");
        }));
        await Run("ambiguous measured curve does not choose an arbitrary start", () => Sync(() =>
        {
            var table = new CPowerTableFile(FixtureConfig("ambiguous-table")); Seed(table, 1, (0, 0), (100, 2), (200, 0));
            Check(table.FindStart(1, 1, default).Angle is null, "Ambiguous pair selected"); Throws<InvalidDataException>(() => table.ResolveAttenuatorAngle(1, 1));
        }));
        await Run("same-angle save replaces actual W and preserves preceding backup", () => Sync(() =>
        {
            var table = new CPowerTableFile(FixtureConfig("table-replace")); Seed(table, 1, (100, 1)); var before = File.ReadAllBytes(table.GetPath(1));
            table.SaveMeasurement(1, 100, 1.01, default); var rows = CCsvParser.Read(table.GetPath(1));
            Check(rows.Count == 1 && CCsvParser.Get(rows[0], "Power_W") == "1.01", "Same-angle replacement incorrect");
            Check(File.ReadAllBytes(table.GetPath(1) + ".bak").SequenceEqual(before), "Preceding calibration backup lost");
        }));
        await Run("cancelled table save preserves original file and creates no temporary residue", () => Sync(() =>
        {
            var table = new CPowerTableFile(FixtureConfig("table-cancel")); Seed(table, 1, (100, 1)); var before = File.ReadAllBytes(table.GetPath(1));
            using var cancel = new CancellationTokenSource(); cancel.Cancel(); Throws<OperationCanceledException>(() => table.SaveMeasurement(1, 110, 1.1, cancel.Token));
            Check(File.ReadAllBytes(table.GetPath(1)).SequenceEqual(before), "Cancelled save changed table");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(table.GetPath(1))!, "*.tmp").Any(), "Temporary save residue");
        }));
        await Run("simulation seed lookup is read-only and simulated measurements stay isolated", () => Sync(() =>
        {
            var config = FixtureConfig("simulation-isolation"); var real = new CPowerTableFile(config); Seed(real, 1, (0, 0), (200, 2));
            var before = SHA256.HashData(File.ReadAllBytes(real.GetPath(1))); var simulation = new CPowerTableFile(config, true);
            Near(simulation.FindStart(1, 1, default).Angle!.Value, 100, "Simulation did not read initial real seed");
            simulation.SaveMeasurement(1, 100, 1.005, default);
            Check(SHA256.HashData(File.ReadAllBytes(real.GetPath(1))).SequenceEqual(before), "Simulated result modified real calibration");
            var rows = CCsvParser.Read(simulation.GetPath(1)); Check(rows.Count == 1 && CCsvParser.Get(rows[0], "Power_W") == "1.005", "Unmeasured real seed was copied into simulation");
            Check(simulation.GetPath(1).Contains(Path.Combine("PowerTable", "Simulation")), "Simulation store routing incorrect");
            Evidence.Add(new { caseName = "simulation-isolation", synthetic = true, config, realSha256Unchanged = Convert.ToHexString(before).ToLowerInvariant(), simulationTable = simulation.GetPath(1) });
        }));
        await Run("actual demonstration session produces isolated table and unified text records", async () =>
        {
            var config = FixtureConfig("actual-simulation-session"); var real = new CPowerTableFile(config); Seed(real, 1, (0, 0), (360, 3.12));
            var before = SHA256.HashData(File.ReadAllBytes(real.GetPath(1))); var simulation = new CPowerTableFile(config, true);
            var started = DateTimeOffset.UtcNow; var snapshot = await Measure("actual-demonstration-session", [Target(watts: 1.56, tolerance: .00001)], new CPowerMeasureSimulationSession(), simulation);
            Check(snapshot.Heads.Single().State == "OK" && snapshot.Heads.Single().TableState == "UPDATED", "Actual demo session failed");
            Near(snapshot.Heads.Single().Samples.Last().Angle, 180, "Demo conversion at Head1 3.12 W full scale");
            Check(SHA256.HashData(File.ReadAllBytes(real.GetPath(1))).SequenceEqual(before), "Demo session changed real table");
            var report = new ST_POWER_MEASURE_REPORT("SYNTHETIC_ONLY", "HARNESS_SIMULATION", started, DateTimeOffset.UtcNow, snapshot, new Dictionary<int, bool> { [1] = true });
            var path = CPowerTableFile.SaveReport(config, report); var rows = ReadUnified(path);
            Check(path == CPowerUnifiedLogFile.GetPath(config), "SaveReport did not delegate to canonical unified path");
            Check(rows.Count(row => row["RecordKind"] == "EVIDENCE" && row["Event"] == "MEASURED") == snapshot.Heads.Single().Samples.Count, "Measured evidence rows missing");
            var last = rows.Single(row => row["RecordKind"] == "RESULT"); Check(last["Simulation"].Equals("True", StringComparison.OrdinalIgnoreCase), "Report not labelled simulation");
            Near(double.Parse(last["Power_W"], System.Globalization.CultureInfo.InvariantCulture), snapshot.Heads.Single().Samples.Last().Power, "Report actual W mismatch");
            Evidence.Add(new { caseName = "actual-demonstration-output", synthetic = true, unifiedLog = path, simulationTable = simulation.GetPath(1), realSha256Unchanged = Convert.ToHexString(before).ToLowerInvariant() });
        });
        await Run("table rejects invalid Head and non-finite stored values", () => Sync(() =>
        {
            var table = new CPowerTableFile(FixtureConfig("invalid-table")); Throws<ArgumentOutOfRangeException>(() => table.GetPath(0));
            Throws<ArgumentException>(() => table.SaveMeasurement(1, double.NaN, 1, default)); Throws<ArgumentException>(() => table.SaveMeasurement(1, 361, 1, default));
            Throws<ArgumentException>(() => table.SaveMeasurement(1, 1, -.1, default));
        }));
    }
}
