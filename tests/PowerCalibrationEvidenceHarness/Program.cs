using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Drilling.Common.Interface;
using Drilling.File.PowerTable;

internal static partial class Program
{
    private static readonly List<object> Results = [];
    private static readonly List<object> Evidence = [];
    private static readonly List<object> CompiledSources = [];
    private static readonly List<(string Name, ST_POWER_MEASURE_SNAPSHOT Snapshot, ST_POWER_MEASURE_TRACE[] Callback)> ObservedRuns = [];
    private static int _assertions;
    private static int _nativeLoadAttempts;
    private static string? SharedLogConfig;
    private static readonly List<ST_POWER_MEASURE_REPORT> SharedReports = [];
    private static string SaveShared(ST_POWER_MEASURE_REPORT report)
    {
        SharedReports.Add(report); return CPowerTableFile.SaveReport(SharedLogConfig ?? throw new Exception("Shared fixture missing"), report);
    }
    internal static string DirectoryPath([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
    internal static string Artifacts => Path.Combine(DirectoryPath(), "artifacts");
    internal static void Check(bool value, string message) { Interlocked.Increment(ref _assertions); if (!value) throw new Exception(message); }
    internal static void Near(double actual, double expected, string message, double tolerance = 1e-8) => Check(double.IsFinite(actual) && Math.Abs(actual - expected) <= tolerance, message + $"; actual={actual:R}, expected={expected:R}");
    internal static T Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T error) { return error; } throw new Exception("Expected " + typeof(T).Name); }
    private static async Task Run(string name, Func<Task> test)
    {
        try { await test(); Results.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception error) { Results.Add(new { name, passed = false, exception = error.GetType().Name, error = error.Message }); Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
    internal static Task Sync(Action action) { action(); return Task.CompletedTask; }
    internal static ST_POWER_MEASURE_TARGET Target(int head = 1, double watts = 1, int attempts = 8, double tolerance = .00001, int samples = 1) =>
        new(head, head - 1, watts, new("FINE", 0, samples, 0) { ToleranceW = tolerance, MaximumAttempts = attempts, CoolingTimeMs = 0 });
    internal static async Task<ST_POWER_MEASURE_SNAPSHOT> Measure(string name, IReadOnlyList<ST_POWER_MEASURE_TARGET> targets,
        IPowerMeasureSession session, IPowerMeasureTable? table = null, CancellationToken token = default, bool throwFromSink = false,
        Action<ST_POWER_MEASURE_TRACE>? liveSink = null)
    {
        await using var service = new CPowerMeasureService();
        var received = new ConcurrentQueue<ST_POWER_MEASURE_TRACE>();
        await service.Start(targets, session, table, token, "SYNTHETIC_HARNESS", trace: entry =>
        { received.Enqueue(entry); liveSink?.Invoke(entry); if (throwFromSink) throw new IOException("synthetic evidence sink failure"); });
        var snapshot = service.GetSnapshot(); Check(!snapshot.IsRunning, "Completion left service running");
        Evidence.Add(new { caseName = name, synthetic = true, snapshot });
        ObservedRuns.Add((name, snapshot, received.ToArray()));
        return snapshot;
    }
    public static async Task<int> Main(string[] args)
    {
        Directory.CreateDirectory(Artifacts);
        NativeLibrary.SetDllImportResolver(typeof(CPowerMeasureService).Assembly, (name, assembly, path) =>
        { Interlocked.Increment(ref _nativeLoadAttempts); throw new InvalidOperationException("Native loading is forbidden in synthetic power tests: " + name); });
        if (args.Length > 0 && args[0] == "--append-worker") return AppendWorker(args);
        await ServiceCases();
        await TableCases();
        await WriterCases();
        await TraceCases();
        await UnifiedLogCases();
        await MonitorCases();
        await ComparisonCases();
        await Run("compiler PDB matches linked production source SHA256", () => Sync(() =>
        {
            var expected = new HashSet<string>(["CPowerMeasureService.cs", "CPowerMeasureEvidence.cs", "CPowerMeasureReport.cs", "CPowerTableFile.cs", "CPowerUnifiedLogFile.cs", "CCsvParser.cs", "LegacyPowerCorrection.g.cs", "CMenuMonitor.PowerLogging.cs", "MonitorPureProjection.g.cs", "LegacyVerboseWriter.g.cs"]);
            using var stream = File.OpenRead(Path.ChangeExtension(typeof(Program).Assembly.Location, ".pdb"));
            using var provider = MetadataReaderProvider.FromPortablePdbStream(stream); var reader = provider.GetMetadataReader();
            foreach (var handle in reader.Documents)
            {
                var document = reader.GetDocument(handle); var path = reader.GetString(document.Name); var name = Path.GetFileName(path);
                if (!expected.Remove(name)) continue;
                Check(reader.GetGuid(document.HashAlgorithm) == new Guid("8829d00f-11b8-4213-878b-770e8597ac16"), "Compiler checksum must be SHA256");
                var hash = SHA256.HashData(File.ReadAllBytes(path)); Check(hash.SequenceEqual(reader.GetBlobBytes(document.Hash)), "Compiled/current source drift: " + name);
                CompiledSources.Add(new { name, sha256 = Convert.ToHexString(hash).ToLowerInvariant(), compilerPdbMatched = true });
            }
            Check(expected.Count == 0, "Production source absent from PDB");
        }));
        await Run("no native-library import was attempted", () => Sync(() => Check(_nativeLoadAttempts == 0, "Native import attempted")));
        var failed = Results.Count(x => !JsonSerializer.SerializeToElement(x).GetProperty("passed").GetBoolean());
        var report = new { schemaVersion = "a3-power-compact-log-harness/1", workVersion = "12.11.0", passed = failed == 0, testsRun = Results.Count, failed, assertions = _assertions,
            syntheticOnly = true, format = "CompactLog/1", textFormatHeader = CPowerUnifiedLogFile.FormatHeader,
            maxNewLineUtf16 = CPowerUnifiedLogFile.MaxLineLength, memoryEvidenceFields = CPowerMeasureEvidence.FieldNames.Count, legacyParityHistories = 131,
            equipmentExecution = "not_run", networkCommunication = "not_run", vendorLoadAttempts = _nativeLoadAttempts,
            scope = "Actual service/memory evidence/report/compact writer/table/parser and Monitor observer linked. Compact output is a rounded summary, not raw/NVP reconstruction. Common math131 and Monitor math128 histories preserved. Synthetic sessions/files/cached observations/append children; no WPF/device Run/hardware acceptance claim.",
            compiledSources = CompiledSources, results = Results };
        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(Path.Combine(Artifacts, "synthetic-measurements.json"), JsonSerializer.Serialize(Evidence, jsonOptions) + "\n");
        var reportPath = args.Length == 2 && args[0] == "--report" ? args[1] : Path.GetFullPath(Path.Combine(DirectoryPath(), "../../..", "validation", "power-unified-harness.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, jsonOptions) + "\n");
        Console.WriteLine($"RESULT {Results.Count - failed}/{Results.Count} PASS; native loads={_nativeLoadAttempts}");
        return failed == 0 ? 0 : 1;
    }
}

internal sealed class SyntheticSession(Func<int, double, double> curve, double initial = 55) : IPowerMeasureSession
{
    public ConcurrentDictionary<int, double> Angles { get; } = new();
    public ConcurrentQueue<(int Head, double Requested, double Readback)> Moves { get; } = new();
    public ConcurrentDictionary<int, int> Begins { get; } = new();
    public ConcurrentDictionary<int, int> Ends { get; } = new();
    public ConcurrentDictionary<int, int> Finishes { get; } = new();
    public Func<int, double, double>? Readback { get; set; }
    public Func<ST_POWER_MEASURE_TARGET, CancellationToken, Task<double>>? ReadOverride { get; set; }
    public bool FailStage, FailPrepare, FailFinish;
    public Task CheckStageReady(CancellationToken token) { token.ThrowIfCancellationRequested(); if (FailStage) throw new IOException("synthetic stage failure"); return Task.CompletedTask; }
    public Task Prepare(ST_POWER_MEASURE_TARGET target, CancellationToken token) { token.ThrowIfCancellationRequested(); if (FailPrepare) throw new IOException("synthetic prepare failure"); return Task.CompletedTask; }
    public Task<double> GetAttenuatorPosition(ST_POWER_MEASURE_TARGET target, CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.FromResult(Angles.GetOrAdd(target.HeadNo, initial)); }
    public Task MoveAttenuator(ST_POWER_MEASURE_TARGET target, double angle, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var actual = Readback?.Invoke(target.HeadNo, angle) ?? angle;
        Angles[target.HeadNo] = actual; Moves.Enqueue((target.HeadNo, angle, actual)); return Task.CompletedTask;
    }
    public Task BeginMeasurement(ST_POWER_MEASURE_TARGET target, CancellationToken token) { token.ThrowIfCancellationRequested(); Begins.AddOrUpdate(target.HeadNo, 1, (_, value) => value + 1); return Task.CompletedTask; }
    public Task EndMeasurement(ST_POWER_MEASURE_TARGET target) { Ends.AddOrUpdate(target.HeadNo, 1, (_, value) => value + 1); return Task.CompletedTask; }
    public Task<double> ReadPower(ST_POWER_MEASURE_TARGET target, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return ReadOverride?.Invoke(target, token) ?? Task.FromResult(curve(target.HeadNo, Angles.GetOrAdd(target.HeadNo, initial))); }
    public Task Finish(ST_POWER_MEASURE_TARGET target) { Finishes.AddOrUpdate(target.HeadNo, 1, (_, value) => value + 1); if (FailFinish) throw new IOException("synthetic cleanup failure"); return Task.CompletedTask; }
}

internal sealed class RecordingTable(double? angle = null) : IPowerMeasureTable
{
    public ConcurrentQueue<(int Head, double Angle, double Power)> Saved { get; } = new();
    public bool FailSave;
    public ST_POWER_MEASURE_START FindStart(int headNo, double targetPower, CancellationToken token) { token.ThrowIfCancellationRequested(); return new(angle, "synthetic table"); }
    public void SaveMeasurement(int headNo, double angle, double measuredPower, CancellationToken token)
    { token.ThrowIfCancellationRequested(); if (FailSave) throw new IOException("synthetic save failure"); Saved.Enqueue((headNo, angle, measuredPower)); }
}
