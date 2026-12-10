using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Drilling.Common.Interface;
using Drilling.File.PowerTable;

internal static partial class Program
{
    // This is deliberately independent of the production formatter: fixed text
    // header, one physical CRLF record, strict NVP grammar, JSON string decoder.
    private static string[] ReadLogLines(string path)
    {
        var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
        Check(text.EndsWith("\r\n", StringComparison.Ordinal), "Text log must end with a complete CRLF record");
        Check(!text.Replace("\r\n", "").Contains('\n') && !text.Replace("\r\n", "").Contains('\r'), "Raw line-break injection or non-CRLF output");
        var lines = text.Split("\r\n", StringSplitOptions.None)[..^1];
        Check(lines.Length > 0 && lines[0] == CPowerUnifiedLogFile.FormatHeader && lines.Count(line => line == CPowerUnifiedLogFile.FormatHeader) == 1, "Text format header missing or duplicated");
        return lines;
    }
    private static Dictionary<string, string> ParseLogRecord(string line)
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidDataException(message); }
        var delimiter = line.IndexOf(" | ", StringComparison.Ordinal); Require(delimiter > 0, "Readable prefix/NVP delimiter missing");
        var prefix = line[..delimiter];
        Require(Regex.IsMatch(prefix, @"^\[[^\]]+\] \[(수동|자동시퀀스|Monitor|실행)\](?: \[Recipe=[^\]]*\])? \[(H\d{2}|RUN)\] \[[^\]]*[가-힣][^\]]*\] .+$"), "Readable timestamp/mode/head/Korean event prefix malformed");
        Require(!prefix.Any(char.IsControl), "Unescaped control in readable prefix");
        var body = line[(delimiter + 3)..]; var offset = 0; var previous = -1;
        var values = CPowerUnifiedLogFile.FieldNames.ToDictionary(name => name, _ => "", StringComparer.Ordinal);
        var present = new HashSet<string>(StringComparer.Ordinal);
        while (offset < body.Length)
        {
            var keyStart = offset;
            while (offset < body.Length && (char.IsAsciiLetterOrDigit(body[offset]) || body[offset] == '_')) offset++;
            var key = body[keyStart..offset]; Require(key.Length > 0 && offset < body.Length && body[offset++] == '=', "Invalid NVP key/equal separator");
            Require(offset < body.Length && body[offset] == '"', "NVP value must be a JSON string");
            var stringStart = offset++; var closed = false;
            while (offset < body.Length)
            {
                if (body[offset] == '\\') { offset += 2; continue; }
                if (body[offset++] == '"') { closed = true; break; }
            }
            Require(closed && offset <= body.Length, "Unterminated NVP JSON string");
            string value;
            try { value = JsonSerializer.Deserialize<string>(body[stringStart..offset]) ?? throw new InvalidDataException("Null NVP value"); }
            catch (JsonException error) { throw new InvalidDataException("Invalid NVP JSON string", error); }
            Require(values.ContainsKey(key) && present.Add(key), "Unknown or duplicate NVP key: " + key);
            var position = CPowerUnifiedLogFile.FieldNames.ToList().IndexOf(key); Require(position > previous, "NVP field order changed"); previous = position;
            Require(value.Length > 0, "Empty NVP fields must be omitted"); values[key] = value;
            if (offset < body.Length) Require(body[offset++] == ' ' && offset < body.Length && body[offset] != ' ', "NVP separation must be one space");
        }
        Require(values["RunId"].Length > 0 && values["RecordKind"].Length > 0 && values["Event"].Length > 0, "Required NVP identity missing");
        return values;
    }
    private static List<Dictionary<string, string>> ReadUnified(string path) => ReadLogLines(path).Skip(1).Select(ParseLogRecord).ToList();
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
            var config = FixtureConfig("one-file"); var expected = Path.Combine(Path.GetDirectoryName(config)!, "Log", "PowerMeasure", "PowerCorrection.log");
            for (var index = 0; index < 4; index++)
            {
                var report = LogReport("SHARED-" + index, "SYNTHETIC_RECIPE_" + index, index % 2 == 0 ? "MANUAL" : "AUTO", index % 2 == 0 ? "MANUAL_BUTTON" : "SEQUENCE",
                    new DateTimeOffset(2025 + index, 1, 1, 0, 0, 0, TimeSpan.Zero), simulation: index % 2 == 0);
                Check(CPowerTableFile.SaveReport(config, report) == expected && CPowerUnifiedLogFile.GetPath(config) == expected, "Recipe/date/mode changed canonical path");
            }
            var records = ReadLogLines(expected); var rows = ReadUnified(expected);
            Check(records.Length == 13 && rows.Count == 12 && rows.Count(row => row["RecordKind"] == "RESULT") == 4, "Append lost rows or repeated header");
            Check(rows.Where(row => row["RecordKind"] == "LIFECYCLE").All(row => row["Simulation"] == ""), "Lifecycle simulation must remain unspecified");
            Check(rows.Select(row => row["Recipe"]).Distinct().Count() == 4 && rows.Select(row => row["ExecutionMode"]).Distinct().Count() == 2, "Recipe/mode metadata crossed");
            Check(!Directory.Exists(Path.Combine(Path.GetDirectoryName(config)!, "Data", "PowerMeasure")), "Legacy per-run report folder was created");
            Check(Directory.EnumerateFiles(Path.GetDirectoryName(expected)!, "*.log", SearchOption.AllDirectories).SequenceEqual([expected])
                && !Directory.EnumerateFiles(Path.GetDirectoryName(expected)!, "*.csv", SearchOption.AllDirectories).Any(), "Extra log or CSV log created");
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
        await Run("text JSON quoting preserves controls Unicode and forged events as one record", () => Sync(() =>
        {
            var config = FixtureConfig("escaping"); const string text = "가상, detail \"quoted\"\r\n[FAKE] [Monitor] [H08] [성공] injected\n | RunId=\"FORGED\" Event=\"HEAD_OK\"\ttab\\path";
            var report = LogReport("ESCAPING", recipe: "가상레시피,\"RECIPE\"\r\nline | name", detail: text);
            var rows = ReadUnified(CPowerUnifiedLogFile.Append(config, report));
            Check(rows.Count == 3 && rows.All(row => row["Recipe"] == report.RecipeId && row["RunId"] == "ESCAPING"), "Quoted metadata/event injection changed records");
            Check(rows.Where(row => row["RecordKind"] is "EVIDENCE" or "LIFECYCLE").All(row => row["Detail"] == text), "JSON-string escaping changed detail");
            var physical = File.ReadAllText(CPowerUnifiedLogFile.GetPath(config)); Check(physical.Contains("가상레시피") && physical.Contains("\\r\\n") && physical.Contains("\\t"), "UTF8 Korean or visible control escaping absent");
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
        await Run("independent NVP decoder rejects duplicate unknown and malformed JSON values", () => Sync(() =>
        {
            var config = FixtureConfig("parser-rejection"); var path = CPowerUnifiedLogFile.Append(config, LogReport("PARSE")); var line = ReadLogLines(path)[1];
            Check(ParseLogRecord(line)["RunId"] == "PARSE", "Valid NVP fixture failed");
            Throws<InvalidDataException>(() => ParseLogRecord(line + " RunId=\"FORGED\""));
            Throws<InvalidDataException>(() => ParseLogRecord(line + " Unknown=\"x\""));
            Throws<InvalidDataException>(() => ParseLogRecord(line.Replace("RunId=\"PARSE\"", "RunId=\"\\q\"", StringComparison.Ordinal)));
            Throws<InvalidDataException>(() => ParseLogRecord(line[..^1]));
        }));
        await Run("existing historical CSV remains untouched while new writes use text log only", () => Sync(() =>
        {
            var config = FixtureConfig("legacy-preserved"); var path = CPowerUnifiedLogFile.GetPath(config); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var legacy = Path.ChangeExtension(path, ".csv"); var before = Encoding.UTF8.GetBytes("LEGACY_SYNTHETIC,DO_NOT_CHANGE\r\n1,2\r\n"); File.WriteAllBytes(legacy, before);
            CPowerUnifiedLogFile.Append(config, LogReport("NEW_TEXT"));
            Check(Path.GetExtension(path) == ".log" && File.ReadAllBytes(legacy).SequenceEqual(before) && ReadUnified(path).Count == 3, "New text write converted/deleted old CSV");
        }));
        await Run("interrupted non-newline text tail is rejected without changing original bytes", () => Sync(() =>
        {
            var config = FixtureConfig("interrupted-tail"); var path = CPowerUnifiedLogFile.GetPath(config); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, CPowerUnifiedLogFile.FormatHeader + "\r\ninterrupted record", new UTF8Encoding(false)); var before = File.ReadAllBytes(path);
            Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(config, LogReport("NO_REPAIR")));
            Check(File.ReadAllBytes(path).SequenceEqual(before), "Interrupted log was repaired/appended silently");
        }));
        await Run("readable correction summaries expose one-degree evidence and next angle before NVP", () => Sync(() =>
        {
            var path = CPowerUnifiedLogFile.GetPath(SharedLogConfig!);
            var lines = ReadLogLines(path).Skip(1).Select(line => (Line: line, Fields: ParseLogRecord(line))).Where(item => item.Fields["Event"] == "CORRECTION_DECISION").ToArray();
            Check(lines.Any(item => item.Fields["Method"] == "SECANT") && lines.Any(item => item.Fields["Method"] == "PROBE"), "Readable correction fixtures missing");
            foreach (var item in lines)
            {
                var summary = item.Line[..item.Line.IndexOf(" | ", StringComparison.Ordinal)];
                Check(summary.Contains("근거1") && summary.Contains("1°당") && summary.Contains("목표") && summary.Contains("선택각") && summary.Contains("요구회전"), "Readable correction arithmetic appears only in machine fields");
                Check(summary.Contains(item.Fields["Next_ATT_deg"] + "°", StringComparison.Ordinal), "Readable next angle differs from exact NVP");
                if (item.Fields["Method"] == "PROBE") Check(summary.Contains("계산하지 않음", StringComparison.Ordinal), "Probe observation presented as slope-derived angle");
            }
        }));
    }
}
