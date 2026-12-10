using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Drilling.Common.Interface;
using Drilling.File.PowerTable;

internal static partial class Program
{
    // Independent RFC-style reader: unlike the application's line-oriented table
    // parser, this verifies quoted log fields containing real CR/LF characters.
    private static List<List<string>> ReadCsvRecords(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF');
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (value == '"')
            {
                if (quoted && index + 1 < text.Length && text[index + 1] == '"') { cell.Append('"'); index++; }
                else quoted = !quoted;
            }
            else if (!quoted && value == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (!quoted && value is '\r' or '\n')
            {
                if (value == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = [];
            }
            else cell.Append(value);
        }
        Check(!quoted, "Unified CSV ended in an unterminated quote");
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }
    private static List<Dictionary<string, string>> ReadUnified(string path)
    {
        var records = ReadCsvRecords(path); Check(records.Count > 0 && records[0].SequenceEqual(CPowerUnifiedLogFile.CsvHeaders), "Unified CSV header/order mismatch");
        return records.Skip(1).Select(record =>
        {
            Check(record.Count == records[0].Count, "Unified CSV field count corruption");
            return records[0].Select((name, index) => (name, value: record[index])).ToDictionary(item => item.name, item => item.value, StringComparer.Ordinal);
        }).ToList();
    }
    private static ST_POWER_MEASURE_REPORT LogReport(string runId, string recipe = "SYNTHETIC_RECIPE", string mode = "MANUAL", string trigger = "MANUAL_BUTTON",
        DateTimeOffset? started = null, string detail = "synthetic detail", bool simulation = true)
    {
        var at = started ?? new DateTimeOffset(2026, 1, 1, 1, 2, 3, TimeSpan.Zero); var target = Target(samples: 2);
        var sample = new ST_POWER_MEASURE_SAMPLE(1, 60, 1, 0, "OK") { Readings = Array.AsReadOnly(new[] { .9, 1.1 }), MeasuredAtUtc = at.AddSeconds(1), RequestedAngle = 61, MoveRequested = true };
        var trace = new ST_POWER_MEASURE_TRACE(runId, 1, at.AddSeconds(1), 10, "SYNTHETIC", 1, 0, 1, "MEASURED", 1, target.Options.Tolerance, detail)
            { RequestedAngle = 61, ActualAngle = 60, Measurement = sample };
        var head = new ST_POWER_MEASURE_HEAD(target, "OK", 60, 1, detail, Array.AsReadOnly(new[] { sample })) { Trace = Array.AsReadOnly(new[] { trace }) };
        var snapshot = new ST_POWER_MEASURE_SNAPSHOT(false, Array.AsReadOnly(new[] { head }), "COMPLETE") { RunId = runId, Origin = "SYNTHETIC" };
        return new(recipe, "SYNTHETIC", at, at.AddSeconds(2), snapshot, new Dictionary<int, bool> { [1] = simulation })
        { ExecutionMode = mode, Trigger = trigger, Lifecycle = Array.AsReadOnly(new[] { new ST_POWER_MEASURE_LIFECYCLE(1, at.AddSeconds(2), "RUN_FINISHED", detail) }) };
    }
    private static int AppendWorker(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[3], out var count)) return 2;
        for (var index = 0; index < count; index++) CPowerUnifiedLogFile.Append(args[1], LogReport(args[2] + "-" + index));
        Console.WriteLine("APPENDED " + count); return _nativeLoadAttempts == 0 ? 0 : 3;
    }
    private static async Task UnifiedLogCases()
    {
        await Run("manual AUTO recipes dates and simulation labels share one canonical file/header", () => Sync(() =>
        {
            var config = FixtureConfig("one-file"); var expected = Path.Combine(Path.GetDirectoryName(config)!, "Log", "PowerMeasure", "PowerCorrection.csv");
            for (var index = 0; index < 4; index++)
            {
                var report = LogReport("SHARED-" + index, "SYNTHETIC_RECIPE_" + index, index % 2 == 0 ? "MANUAL" : "AUTO", index % 2 == 0 ? "MANUAL_BUTTON" : "SEQUENCE",
                    new DateTimeOffset(2025 + index, 1, 1, 0, 0, 0, TimeSpan.Zero), simulation: index % 2 == 0);
                Check(CPowerTableFile.SaveReport(config, report) == expected && CPowerUnifiedLogFile.GetPath(config) == expected, "Recipe/date/mode changed canonical path");
            }
            var records = ReadCsvRecords(expected); var rows = ReadUnified(expected);
            Check(records.Count == 13 && rows.Count == 12 && rows.Count(row => row["RecordKind"] == "RESULT") == 4, "Append lost rows or repeated header");
            Check(rows.Where(row => row["RecordKind"] == "LIFECYCLE").All(row => row["Simulation"] == ""), "Lifecycle simulation must remain unspecified");
            Check(rows.Select(row => row["Recipe"]).Distinct().Count() == 4 && rows.Select(row => row["ExecutionMode"]).Distinct().Count() == 2, "Recipe/mode metadata crossed");
            Check(!Directory.Exists(Path.Combine(Path.GetDirectoryName(config)!, "Data", "PowerMeasure")), "Legacy per-run report folder was created");
            Check(Directory.EnumerateFiles(Path.GetDirectoryName(expected)!, "*.csv", SearchOption.AllDirectories).SequenceEqual([expected]), "More than one log file created");
        }));
        await Run("incremental lifecycle appends do not repeat evidence or Head results", () => Sync(() =>
        {
            var config = FixtureConfig("incremental"); var report = LogReport("INCREMENTAL"); var path = CPowerUnifiedLogFile.Append(config, report);
            foreach (var number in new[] { 2, 3 })
                CPowerUnifiedLogFile.Append(config, report with { IncludeHeadResults = false, Simulation = new Dictionary<int, bool>(), Lifecycle = new[] { new ST_POWER_MEASURE_LIFECYCLE(number, report.FinishedAt.AddSeconds(number), number == 2 ? "RELEASED" : "REPORT_SAVED", "synthetic incremental state") } });
            var rows = ReadUnified(path);
            Check(rows.Count(row => row["RecordKind"] == "EVIDENCE") == 1 && rows.Count(row => row["RecordKind"] == "RESULT") == 1 && rows.Count(row => row["RecordKind"] == "LIFECYCLE") == 3, "Incremental lifecycle duplicated Head evidence/results");
            Check(rows.Where(row => row["RecordKind"] == "LIFECYCLE").Select(row => row["Sequence"]).SequenceEqual(["1", "2", "3"]), "Incremental lifecycle order lost");
            var result = rows.Single(row => row["RecordKind"] == "RESULT");
            Check(result["Event"] == "HEAD_RESULT" && result["HeadState"] == "OK" && result["ToleranceMode"] == "FINE", "Head result metadata wrong");
        }));
        await Run("CSV escaping preserves comma quote CRLF and Unicode without row injection", () => Sync(() =>
        {
            var config = FixtureConfig("escaping"); const string text = "가상, detail \"quoted\"\r\nsecond line\nthird line";
            var report = LogReport("ESCAPING", recipe: "SYNTHETIC,\"RECIPE\"\r\nline", detail: text);
            var rows = ReadUnified(CPowerUnifiedLogFile.Append(config, report));
            Check(rows.Count == 3 && rows.All(row => row["Recipe"] == report.RecipeId), "CSV quoted recipe split into records");
            Check(rows.Where(row => row["RecordKind"] is "EVIDENCE" or "LIFECYCLE").All(row => row["Detail"] == text), "CSV detail escaping changed evidence");
        }));
        await Run("blank RunId is rejected before any log creation or append", () => Sync(() =>
        {
            var config = FixtureConfig("blank-runid"); var report = LogReport("VALID"); var bad = report with { Snapshot = report.Snapshot with { RunId = " " } };
            Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(config, bad)); Check(!File.Exists(CPowerUnifiedLogFile.GetPath(config)), "Blank RunId created log file");
            var path = CPowerUnifiedLogFile.Append(config, report); var before = File.ReadAllBytes(path); Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(config, bad));
            Check(File.ReadAllBytes(path).SequenceEqual(before), "Rejected RunId changed existing bytes");
        }));
        await Run("malformed existing header fails clearly and preserves all original bytes", () => Sync(() =>
        {
            var config = FixtureConfig("bad-header"); var path = CPowerUnifiedLogFile.GetPath(config); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "Wrong,Header\r\noriginal,untouched\r\n", new UTF8Encoding(false)); var before = File.ReadAllBytes(path);
            var error = Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(config, LogReport("BAD_HEADER")));
            Check(!string.IsNullOrWhiteSpace(error.Message) && File.ReadAllBytes(path).SequenceEqual(before), "Bad header error unclear or file corrupted");
        }));
        await Run("exclusive file lock fails explicitly and preserves preceding log bytes", () => Sync(() =>
        {
            var config = FixtureConfig("locked"); var path = CPowerUnifiedLogFile.Append(config, LogReport("LOCK_BEFORE")); var before = File.ReadAllBytes(path);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var error = Throws<TimeoutException>(() => CPowerUnifiedLogFile.Append(config, LogReport("LOCK_REJECTED"), TimeSpan.FromMilliseconds(100)));
                Check(!string.IsNullOrWhiteSpace(error.Message), "File lock did not produce clear failure");
            }
            Check(File.ReadAllBytes(path).SequenceEqual(before), "Locked append corrupted original log");
            CPowerUnifiedLogFile.Append(config, LogReport("LOCK_AFTER")); Check(ReadUnified(path).Count == 6, "Writer did not recover after file unlock");
        }));
        await Run("concurrent thread batches append atomically with one header", async () =>
        {
            var config = FixtureConfig("thread-append");
            await Task.WhenAll(Enumerable.Range(0, 6).Select(thread => Task.Run(() =>
            { for (var index = 0; index < 4; index++) CPowerUnifiedLogFile.Append(config, LogReport($"THREAD-{thread}-{index}")); })));
            var rows = ReadUnified(CPowerUnifiedLogFile.GetPath(config)); Check(rows.Count == 72, "Concurrent threads lost or interleaved records");
            Check(rows.GroupBy(row => row["RunId"]).All(group => group.Count() == 3) && rows.Select(row => row["RunId"]).Distinct().Count() == 24, "Concurrent batch identity crossed");
        });
        await Run("independent managed processes append the same log with one header", async () =>
        {
            var config = FixtureConfig("process-append"); var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            Check(File.Exists(dotnet), "Runtime-matched dotnet host missing");
            async Task Worker(int worker)
            {
                var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add(typeof(Program).Assembly.Location); start.ArgumentList.Add("--append-worker"); start.ArgumentList.Add(config); start.ArgumentList.Add("PROCESS-" + worker); start.ArgumentList.Add("6");
                using var child = Process.Start(start) ?? throw new Exception("Could not start owned managed append worker");
                var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
                try { using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)); await child.WaitForExitAsync(limit.Token); }
                catch { if (!child.HasExited) child.Kill(true); throw; }
                Check(child.ExitCode == 0, "Managed append worker failed: " + await output + await error);
            }
            await Task.WhenAll(Worker(0), Worker(1)); var rows = ReadUnified(CPowerUnifiedLogFile.GetPath(config));
            Check(rows.Count == 36 && rows.GroupBy(row => row["RunId"]).All(group => group.Count() == 3), "Cross-process append lost/interleaved records");
        });
        await Run("monitor requested-angle evidence never invents an actual ATT readback", () => Sync(() =>
        {
            var config = FixtureConfig("monitor-basis"); var report = LogReport("MONITOR"); var oldHead = report.Snapshot.Heads.Single();
            var trace = oldHead.Trace.Single() with { ActualAngle = null, ReferenceAngleBasis = "REQUESTED_SETPOINT" };
            var head = oldHead with { Angle = null, Trace = new[] { trace } };
            report = report with { Source = "MONITOR_POWER_TUNE", ExecutionMode = "MANUAL", Trigger = "MONITOR_START", Snapshot = report.Snapshot with { Heads = new[] { head } } };
            var rows = ReadUnified(CPowerUnifiedLogFile.Append(config, report));
            Check(rows.All(row => row["Source"] == "MONITOR_POWER_TUNE" && row["Trigger"] == "MONITOR_START"), "Monitor source/trigger metadata lost");
            Check(rows.Where(row => row["RecordKind"] is "EVIDENCE" or "RESULT").All(row => row["Actual_ATT_deg"] == ""), "Missing real readback replaced with requested angle");
            Check(rows.Single(row => row["RecordKind"] == "EVIDENCE")["ReferenceAngleBasis"] == "REQUESTED_SETPOINT", "Monitor reference basis lost");
        }));
    }
}
