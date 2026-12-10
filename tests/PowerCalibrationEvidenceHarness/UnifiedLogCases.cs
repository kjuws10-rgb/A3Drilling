using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Drilling.Common.Interface;
using Drilling.File.PowerTable;

internal static partial class Program
{
    private sealed record CompactMessage(string Time, string Mode, string Tag, string Head, string Label, string Body, IReadOnlyList<string> Physical);
    private static string IndependentTag(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).ToLowerInvariant()[..16];
    private static string[] PhysicalData(string path, string? allowedHeader = null)
    {
        var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
        Check(text.EndsWith("\r\n", StringComparison.Ordinal), "Complete CRLF tail required");
        Check(!text.Replace("\r\n", "").Contains('\r') && !text.Replace("\r\n", "").Contains('\n'), "Raw CR/LF injection");
        var lines = text.Split("\r\n", StringSplitOptions.None)[..^1];
        Check(lines.Length > 0 && lines[0] == (allowedHeader ?? CPowerUnifiedLogFile.FormatHeader), "Unexpected format header");
        Check(lines.Count(line => line == lines[0]) == 1, "Duplicate header");
        return lines.Skip(1).ToArray();
    }
    private static string UnescapeCompact(string text)
    {
        var result = new StringBuilder();
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\\') { result.Append(text[index]); continue; }
            if (++index >= text.Length) throw new InvalidDataException("Incomplete compact escape");
            switch (text[index])
            {
                case '\\': result.Append('\\'); break;
                case 'r': result.Append('\r'); break;
                case 'n': result.Append('\n'); break;
                case 't': result.Append('\t'); break;
                case 'u':
                    if (index + 4 >= text.Length || !ushort.TryParse(text.AsSpan(index + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) throw new InvalidDataException("Invalid compact Unicode escape");
                    result.Append((char)value); index += 4; break;
                default: throw new InvalidDataException("Unknown compact escape");
            }
        }
        return result.ToString();
    }
    private static List<CompactMessage> ParseCompact(IEnumerable<string> physical)
    {
        var input = physical.ToArray(); var messages = new List<CompactMessage>();
        var grammar = new Regex(@"^(?<time>\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<mode>수동|자동|모니터|실행)\]\[#(?<tag>[0-9a-f]{16})\]\[(?<head>H\d{2}|RUN)\] \[(?<label>[^\]]+)\] (?<body>.*)$");
        for (var index = 0; index < input.Length; index++)
        {
            var line = input[index]; Check(line.Length <= 160 && line.Length <= CPowerUnifiedLogFile.MaxLineLength, "New physical line exceeds160 UTF16 chars");
            Check(!line.Any(char.IsControl) && !line.Contains('\u2028') && !line.Contains('\u2029'), "Unescaped control/separator in physical line");
            var match = grammar.Match(line); Check(match.Success, "Compact prefix/label malformed: " + line);
            var label = match.Groups["label"].Value; var continuation = Regex.Match(label, @"^(?<name>.+) (?<part>\d+)/(?<total>\d+)$");
            var name = continuation.Success ? continuation.Groups["name"].Value : label; var pieces = new List<string> { line }; var body = new StringBuilder(match.Groups["body"].Value);
            if (continuation.Success)
            {
                var total = int.Parse(continuation.Groups["total"].Value, CultureInfo.InvariantCulture); Check(continuation.Groups["part"].Value == "1" && total > 1, "Continuation does not start at1");
                for (var part = 2; part <= total; part++)
                {
                    Check(++index < input.Length, "Continuation truncated"); var nextLine = input[index]; var next = grammar.Match(nextLine);
                    Check(nextLine.Length <= 160 && !nextLine.Any(char.IsControl) && next.Success, "Invalid continuation physical line");
                    Check(next.Groups["time"].Value == match.Groups["time"].Value && next.Groups["mode"].Value == match.Groups["mode"].Value && next.Groups["tag"].Value == match.Groups["tag"].Value && next.Groups["head"].Value == match.Groups["head"].Value && next.Groups["label"].Value == name + " " + part + "/" + total, "Continuation identity/order mismatch");
                    body.Append(next.Groups["body"].Value); pieces.Add(nextLine);
                }
            }
            messages.Add(new(match.Groups["time"].Value, match.Groups["mode"].Value, match.Groups["tag"].Value, match.Groups["head"].Value, name, UnescapeCompact(body.ToString()), pieces));
        }
        return messages;
    }
    private static List<CompactMessage> ReadCompact(string path) => ParseCompact(PhysicalData(path));
    private static ST_POWER_MEASURE_REPORT LogReport(string id, string recipe = "SYNTHETIC_RECIPE", string mode = "MANUAL", string trigger = "MANUAL_BUTTON", DateTimeOffset? started = null)
    {
        var at = started ?? new DateTimeOffset(2026, 1, 1, 1, 2, 3, TimeSpan.Zero); var target = Target(samples: 2);
        var sample = new ST_POWER_MEASURE_SAMPLE(1, 60, 1, 0, "OK") { Readings = Array.AsReadOnly(new[] { .9, 1.1 }), MeasuredAtUtc = at.AddSeconds(1), RequestedAngle = 61, MoveRequested = true };
        var trace = new ST_POWER_MEASURE_TRACE(id, 1, at.AddSeconds(1), 10, "SYNTHETIC", 1, 0, 1, "MEASURED", 1, target.Options.Tolerance, "synthetic") { RequestedAngle = 61, ActualAngle = 60, Measurement = sample };
        var head = new ST_POWER_MEASURE_HEAD(target, "OK", 60, 1, "synthetic final", new[] { sample }) { Trace = new[] { trace }, TableState = "UPDATED" };
        return new(recipe, "SYNTHETIC", at, at.AddSeconds(2), new(false, new[] { head }, "COMPLETE") { RunId = id }, new Dictionary<int, bool> { [1] = true })
        { ExecutionMode = mode, Trigger = trigger };
    }
    private static int AppendWorker(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[3], out var count)) return 2;
        for (var index = 0; index < count; index++) CPowerUnifiedLogFile.Append(args[1], LogReport(args[2] + "-" + index));
        Console.WriteLine("APPENDED " + count); return _nativeLoadAttempts == 0 ? 0 : 3;
    }
    private static async Task UnifiedLogCases()
    {
        await Run("one CompactLog header and path across modes recipes dates", () => Sync(() =>
        {
            var config = FixtureConfig("one-file"); var path = CPowerUnifiedLogFile.GetPath(config);
            for (var index = 0; index < 4; index++) CPowerTableFile.SaveReport(config, LogReport("SHARED-" + index, "SYNTHETIC_" + index, index % 2 == 0 ? "MANUAL" : "AUTO", "SEQUENCE", new DateTimeOffset(2025 + index, 1, 1, 0, 0, 0, TimeSpan.Zero)));
            Check(path == Path.Combine(Path.GetDirectoryName(config)!, "Log", "PowerMeasure", "PowerCorrection.log"), "Canonical path changed");
            var messages = ReadCompact(path); Check(messages.Count(message => message.Label == "ID") == 4 && messages.Select(message => message.Mode).ToHashSet().SetEquals(["수동", "자동"]), "Context/mode count wrong");
            Check(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.log").SequenceEqual([path]) && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.csv").Any(), "Multiple/new CSV logs created");
        }));
        await Run("SHA16 correlation differs for full IDs sharing the same GUID prefix", () => Sync(() =>
        {
            var ids = new[] { "aaaaaaaa-bbbb-cccc-dddd-000000000001", "aaaaaaaa-bbbb-cccc-dddd-000000000002" }; var config = FixtureConfig("tag-map");
            foreach (var id in ids) { Check(CPowerUnifiedLogFile.GetRunTag(id) == IndependentTag(id), "Tag is not full-ID SHA256 first16"); CPowerUnifiedLogFile.Append(config, LogReport(id)); }
            Check(IndependentTag(ids[0]) != IndependentTag(ids[1]), "Specific shared-prefix vectors collide");
            var messages = ReadCompact(CPowerUnifiedLogFile.GetPath(config)); foreach (var id in ids) Check(messages.Single(message => message.Tag == IndependentTag(id) && message.Label == "ID").Body == id, "Full-ID context mapping missing");
        }));
        await Run("context records local year date offset and only one full ID and Recipe", () => Sync(() =>
        {
            var config = FixtureConfig("local-context"); var start = new DateTimeOffset(2026, 1, 1, 23, 30, 0, TimeSpan.Zero); var report = LogReport("LOCAL-ID", "SYNTHETIC_LOCAL_RECIPE", started: start);
            var messages = ReadCompact(CPowerUnifiedLogFile.Append(config, report)); var local = start.ToLocalTime();
            var basis = messages.Single(message => message.Label == "기준").Body;
            Check(basis.Contains(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) && basis.Contains(local.ToString("zzz", CultureInfo.InvariantCulture)), "Context is not PC-local date/year/offset");
            Check(messages.Count(message => message.Label == "ID") == 1 && messages.Count(message => message.Label == "모델" && message.Body == report.RecipeId) == 1, "Full context duplicated");
            var body = string.Join("\n", messages.Select(message => message.Body)); Check(!body.Contains("Readings_W") && !body.Contains("RunId=\"") && !body.Contains("SchemaVersion=\""), "Verbose NVP/raw representation remains");
        }));
        await Run("incremental lifecycle suppresses normal preparation detail and repeats no head/context", () => Sync(() =>
        {
            var config = FixtureConfig("incremental"); var report = LogReport("INCREMENTAL"); var path = CPowerUnifiedLogFile.Append(config, report); var before = ReadCompact(path);
            CPowerUnifiedLogFile.Append(config, report with { IncludeHeadResults = false, Lifecycle = new[] { new ST_POWER_MEASURE_LIFECYCLE(2, report.FinishedAt, "PREPARED", "TECHNICAL_READY_SENTINEL") } });
            CPowerUnifiedLogFile.Append(config, report with { IncludeHeadResults = false, Simulation = new Dictionary<int, bool>(), Lifecycle = new[] { new ST_POWER_MEASURE_LIFECYCLE(3, report.FinishedAt, "SAVED", "RECIPE_SAVED_SENTINEL") } });
            var after = ReadCompact(path); Check(after.Count(message => message.Label == "ID") == 1 && after.Count(message => message.Label == "결과") == before.Count(message => message.Label == "결과"), "Incremental data repeated context/head result");
            Check(!after.Any(message => message.Body.Contains("TECHNICAL_READY_SENTINEL")) && after.Any(message => message.Body.Contains("Recipe SAVED")), "Preparation detail retained or Recipe save lost");
        }));
        await Run("first lifecycle without Head results still writes correlation context", () => Sync(() =>
        {
            var config = FixtureConfig("prerun-context"); var report = LogReport("PRERUN_FAILED") with { IncludeHeadResults = false, Simulation = new Dictionary<int, bool>(),
                Lifecycle = new[] { new ST_POWER_MEASURE_LIFECYCLE(1, DateTimeOffset.UtcNow, "PREPARE_FAILED", "PRERUN_CAUSE_SENTINEL") } };
            var messages = ReadCompact(CPowerUnifiedLogFile.Append(config, report));
            Check(messages.Single(message => message.Label == "ID").Body == "PRERUN_FAILED" && messages.All(message => message.Head == "RUN") && messages.Any(message => message.Body.Contains("PRERUN_CAUSE_SENTINEL")), "First lifecycle lost context or evaluated Head data");
        }));
        await Run("long Recipe error and surrogate/control text wrap safely without fake records", () => Sync(() =>
        {
            var config = FixtureConfig("long-wrap"); var recipe = string.Concat(Enumerable.Repeat("긴제품😀\\\r\n\t", 45)); var error = "FIRST_CAUSE:" + string.Concat(Enumerable.Repeat("원인🧪\u2028\u2029", 55)) + ":LAST_CAUSE";
            var report = LogReport("LONG-WRAP", recipe); var old = report.Snapshot.Heads.Single();
            var trace = old.Trace[0] with { Event = "HEAD_ERROR", Detail = error, Measurement = null };
            report = report with { Snapshot = report.Snapshot with { Heads = new[] { old with { State = "ERROR", Message = error, Trace = new[] { trace } } } } };
            var messages = ReadCompact(CPowerUnifiedLogFile.Append(config, report));
            Check(messages.Single(message => message.Label == "모델").Body == recipe, "Wrapped Recipe did not reconstruct");
            Check(messages.Any(message => message.Body.Contains(error, StringComparison.Ordinal)), "Wrapped complete cause did not reconstruct");
            Check(messages.Count(message => message.Label == "ID") == 1 && messages.All(message => message.Tag == IndependentTag("LONG-WRAP")), "Control text injected a record/tag");
        }));
        await Run("blank RunId and malformed/interrupted existing files fail without corruption", () => Sync(() =>
        {
            var config = FixtureConfig("invalid"); var report = LogReport("VALID"); var bad = report with { Snapshot = report.Snapshot with { RunId = " " } };
            Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(config, bad)); var path = CPowerUnifiedLogFile.Append(config, report); var before = File.ReadAllBytes(path);
            Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(config, bad)); Check(File.ReadAllBytes(path).SequenceEqual(before), "Rejected ID changed bytes");
            Throws<EncoderFallbackException>(() => CPowerUnifiedLogFile.Append(config, report with { RecipeId = "invalid\ud800" })); Check(File.ReadAllBytes(path).SequenceEqual(before), "Malformed UTF16 changed preceding log");
            foreach (var content in new[] { "WrongHeader\r\n", CPowerUnifiedLogFile.FormatHeader + "\r\ninterrupted" })
            { var folder = FixtureConfig("invalid-file"); var target = CPowerUnifiedLogFile.GetPath(folder); Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllText(target, content, new UTF8Encoding(false)); var old = File.ReadAllBytes(target); Throws<InvalidDataException>(() => CPowerUnifiedLogFile.Append(folder, report)); Check(File.ReadAllBytes(target).SequenceEqual(old), "Invalid file repaired or corrupted"); }
        }));
        await Run("old TextLog bytes remain a prefix while new appended lines satisfy compact limits", () => Sync(() =>
        {
            var config = FixtureConfig("legacy-text"); var path = LegacyVerbosePowerLog.Append(config, LogReport("OLD-TEXT")); var old = File.ReadAllBytes(path);
            CPowerUnifiedLogFile.Append(config, LogReport("NEW-COMPACT")); var current = File.ReadAllBytes(path);
            Check(current.AsSpan(0, old.Length).SequenceEqual(old), "Historical TextLog changed");
            var appended = new UTF8Encoding(false, true).GetString(current.AsSpan(old.Length)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Check(appended.All(line => line != CPowerUnifiedLogFile.FormatHeader), "Second format header inserted"); Check(ParseCompact(appended).Any(message => message.Label == "ID" && message.Body == "NEW-COMPACT"), "Compact append missing");
        }));
        await Run("exclusive lock is bounded and preserves original log before recovery", () => Sync(() =>
        {
            var config = FixtureConfig("locked"); var path = CPowerUnifiedLogFile.Append(config, LogReport("BEFORE_LOCK")); var old = File.ReadAllBytes(path);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Throws<TimeoutException>(() => CPowerUnifiedLogFile.Append(config, LogReport("REJECTED"), TimeSpan.FromMilliseconds(100)));
            Check(File.ReadAllBytes(path).SequenceEqual(old), "Locked append changed bytes"); CPowerUnifiedLogFile.Append(config, LogReport("AFTER_LOCK")); Check(ReadCompact(path).Count(message => message.Label == "ID") == 2, "Post-lock recovery failed");
        }));
        await Run("threads and independent processes append complete compact contexts with one header", async () =>
        {
            var config = FixtureConfig("concurrency");
            await Task.WhenAll(Enumerable.Range(0, 6).Select(thread => Task.Run(() => { for (var index = 0; index < 4; index++) CPowerUnifiedLogFile.Append(config, LogReport($"THREAD-{thread}-{index}")); })));
            var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            async Task Worker(int worker)
            {
                var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { typeof(Program).Assembly.Location, "--append-worker", config, "PROCESS-" + worker, "6" }) start.ArgumentList.Add(arg);
                using var child = Process.Start(start) ?? throw new Exception("Managed worker did not start"); var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
                try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); await child.WaitForExitAsync(timeout.Token); } catch { if (!child.HasExited) child.Kill(true); throw; }
                Check(child.ExitCode == 0, "Append worker failed: " + await stdout + await stderr);
            }
            await Task.WhenAll(Worker(0), Worker(1)); var messages = ReadCompact(CPowerUnifiedLogFile.GetPath(config));
            Check(messages.Count(message => message.Label == "ID") == 36 && messages.Where(message => message.Label == "ID").Select(message => message.Tag).Distinct().Count() == 36, "Concurrent contexts lost/interleaved");
        });
        await Run("Head OK followed by Run failure Recipe skip and release is not overall success", () => Sync(() =>
        {
            var report = LogReport("RUN_FAILED_AFTER_HEAD_OK") with { Lifecycle = new[]
            { new ST_POWER_MEASURE_LIFECYCLE(1, DateTimeOffset.UtcNow, "FAILED", "STAGE_RUN_FAILED_SENTINEL"), new ST_POWER_MEASURE_LIFECYCLE(2, DateTimeOffset.UtcNow, "RECIPE_SAVE_STOPPED", "RECIPE_NOT_SAVED_SENTINEL"), new ST_POWER_MEASURE_LIFECYCLE(3, DateTimeOffset.UtcNow, "RELEASED", "CLEANUP_COMPLETE_SENTINEL") } };
            var config = FixtureConfig("semantic-failure"); var text = string.Join("\n", ReadCompact(CPowerUnifiedLogFile.Append(config, report)).Select(message => message.Body));
            Check(text.Contains("OK") && text.Contains("STAGE_RUN_FAILED_SENTINEL") && text.Contains("RECIPE_NOT_SAVED_SENTINEL") && text.Contains("RELEASED 정리 완료"), "Distinct Head/Run/Recipe/release outcomes lost");
            Check(!text.Contains("전체 성공") && !text.Contains("실행 성공"), "Release converted failed Run into overall success");
        }));
        await Run("sensor first failure and later Finish failure both survive memory and compact output", () => Sync(() =>
        {
            var run = ObservedRuns.Single(run => run.Name == "sensor-and-finish-failure"); var head = run.Snapshot.Heads.Single();
            Check(head.Trace.Count(trace => trace.Event == "HEAD_ERROR") >= 2, "Memory lost one failure boundary");
            var messages = ReadCompact(CPowerUnifiedLogFile.GetPath(SharedLogConfig!)).Where(message => message.Tag == IndependentTag(run.Snapshot.RunId)).ToArray();
            Check(messages.Any(message => message.Label == "오류" && message.Body.Contains("SENSOR_FIRST_CAUSE")) && messages.Any(message => message.Label == "오류" && message.Body.Contains("synthetic cleanup failure")), "Compact result hid sensor/OFF cause");
        }));
        await Run("intermediate LOW is not final NG and rounded position keeps request versus observation", () => Sync(() =>
        {
            var path = CPowerUnifiedLogFile.GetPath(SharedLogConfig!); var messages = ReadCompact(path);
            var increasing = ObservedRuns.Single(run => run.Name == "increasing-secant"); var rows = messages.Where(message => message.Tag == IndependentTag(increasing.Snapshot.RunId)).ToArray();
            Check(rows.Any(message => message.Label == "측정" && message.Body.Contains("LOW") && !message.Body.Contains("NG")) && rows.Any(message => message.Label == "결과" && message.Body.StartsWith("OK", StringComparison.Ordinal)), "Intermediate LOW became terminal NG");
            var observed = ObservedRuns.Single(run => run.Name == "readback");
            Check(messages.Any(message => message.Tag == IndependentTag(observed.Snapshot.RunId) && message.Label == "측정" && message.Body.Contains("요청65°") && message.Body.Contains("확인64.75°")), "Requested/observed positions merged");
        }));
        await Run("last measured W is paired with its own angle not a later failed-read position", () => Sync(() =>
        {
            var run = ObservedRuns.Single(run => run.Name == "moved-then-read-failure");
            var result = ReadCompact(CPowerUnifiedLogFile.GetPath(SharedLogConfig!)).Single(message => message.Tag == IndependentTag(run.Snapshot.RunId) && message.Label == "결과");
            Check(result.Body.Contains("평균0.2W") && result.Body.Contains("측정확인10°") && result.Body.Contains("최근확인20°"), "Old W and newer position are presented as one measurement pair");
        }));
        await Run("Recipe failure and cancellation do not rewrite an already updated Head table", () => Sync(() =>
        {
            foreach (var state in new[] { "RECIPE_SAVE_FAILED", "RECIPE_SAVE_STOPPED", "SAVED" })
            {
                var report = LogReport("RECIPE_OUTCOME_" + state) with { Lifecycle = new[] { new ST_POWER_MEASURE_LIFECYCLE(1, DateTimeOffset.UtcNow, state, "RECIPE_OUTCOME_SENTINEL") } };
                var path = SaveShared(report); var messages = ReadCompact(path).Where(message => message.Tag == IndependentTag(report.Snapshot.RunId)).ToArray();
                Check(messages.Single(message => message.Label == "결과").Body.Contains("Table=UPDATED"), "Recipe outcome altered table outcome");
                Check(messages.Any(message => message.Body.Contains(state == "SAVED" ? "Recipe SAVED" : state)), "Recipe state omitted");
            }
            var failedTable = ObservedRuns.Single(run => run.Name == "save-failure"); var tableLines = ReadCompact(CPowerUnifiedLogFile.GetPath(SharedLogConfig!)).Where(message => message.Tag == IndependentTag(failedTable.Snapshot.RunId)).ToArray();
            Check(tableLines.Any(message => message.Label == "결과" && message.Body.Contains("Table=ERROR")) && !tableLines.Any(message => message.Body.Contains("Recipe SAVED")), "Table failure became Recipe success");
        }));
    }
    private static async Task ComparisonCases()
    {
        await Run("same-report previous TextLog versus compact size and line lengths are measured", () => Sync(() =>
        {
            var compactConfig = FixtureConfig("compact-comparison"); var oldConfig = FixtureConfig("verbose-comparison");
            foreach (var report in SharedReports) { CPowerUnifiedLogFile.Append(compactConfig, report); LegacyVerbosePowerLog.Append(oldConfig, report); }
            var path = CPowerUnifiedLogFile.GetPath(compactConfig); var oldPath = LegacyVerbosePowerLog.GetPath(oldConfig);
            var compact = PhysicalData(path); var oldText = File.ReadAllText(oldPath); var old = oldText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            var compactBytes = new FileInfo(path).Length; var oldBytes = new FileInfo(oldPath).Length;
            Check(compactBytes < oldBytes && compact.Average(line => line.Length) < old.Average(line => line.Length) && compact.Max(line => line.Length) < old.Max(line => line.Length), "Compact normal-fixture size/mean/max did not decrease");
            Evidence.Add(new { caseName = "same-report-size-comparison", synthetic = true, reports = SharedReports.Count, compactLog = path, previousLog = oldPath,
                compactBytes, previousBytes = oldBytes, compactLines = compact.Length, previousLines = old.Length, compactMeanUtf16 = compact.Average(line => line.Length), previousMeanUtf16 = old.Average(line => line.Length), compactMaxUtf16 = compact.Max(line => line.Length), previousMaxUtf16 = old.Max(line => line.Length) });
        }));
    }
}
