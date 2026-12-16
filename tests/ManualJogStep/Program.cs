using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Drilling.Common.Interface;
using Drilling.Common.Motion;
using Drilling.UI.Menu.Menus;

internal static partial class Program
{
    private static readonly List<object> Checks = [];
    private static int _failures, _assertions;
    private static string _output = "";
    private static Application _app = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        _output = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--")) ?? "artifacts");
        Directory.CreateDirectory(_output);
        _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(_app.Dispatcher));
        var task = Run(args.Contains("--panel-only"));
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => _app.Dispatcher.BeginInvoke(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        try { return task.GetAwaiter().GetResult(); }
        finally { _app.Shutdown(); }
    }

    private static async Task<int> Run(bool panelOnly)
    {
        await PanelCases();
        if (!panelOnly) await ViewCases();
        await Case("portable_pdb_matches_current_linked_sources", () => { VerifyPdb(); return Task.CompletedTask; });
        await Case("exact_projection_origins_match_current_repository", () => { VerifyProjectionOrigins(); return Task.CompletedTask; });
        var forbidden = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? "")
            .Where(n => n.StartsWith("Aerotech", StringComparison.OrdinalIgnoreCase) || n.StartsWith("ACS.SPii", StringComparison.OrdinalIgnoreCase)
                || n is "CmdLib" or "CmdLib8742" or "DeviceIOLib" or "NpEthernet" or "Newport.XPS.CommandInterface").ToArray();
        await Case("vendor_device_assembly_loads_zero", () => { Assert(forbidden.Length == 0, string.Join(',', forbidden)); return Task.CompletedTask; });
        var result = new { schema = "manual-jog-step-harness/1", version = "12.11.3", passed = _failures == 0,
            tests = Checks.Count, failures = _failures, assertions = _assertions, panelOnly,
            scope = "Actual linked panel/view/keypad/commands and exact managed simulator projections; fake motion delegate only. Not the production application or physical PLC/axis acceptance.",
            vendorDeviceAssemblyLoads = forbidden.Length, checks = Checks };
        File.WriteAllText(Path.Combine(_output, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{Checks.Count - _failures}/{Checks.Count} PASS; {_assertions} assertions; vendor loads={forbidden.Length}");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task Case(string name, Func<Task> action)
    {
        try { await action(); Checks.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception error) { _failures++; Checks.Add(new { name, passed = false, error = error.ToString() }); Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
    private static void Assert(bool condition, string message = "Assertion failed") { _assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Near(double actual, double expected, double epsilon = 1e-9) => Assert(Math.Abs(actual - expected) <= epsilon, $"{actual} != {expected}");
    private static async Task Until(Func<bool> condition, int timeoutMs = 2000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition()) { if (clock.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Managed fixture did not reach expected state."); await Task.Delay(5); }
    }
    private static async Task Finish(Task task) { await Until(() => task.IsCompleted); await task; }
    private static void Invoke(object target, string name, params object?[] args)
    {
        try { (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException(name)).Invoke(target, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); }
    }
    private static void VerifyPdb()
    {
        var pdb = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".pdb");
        using var stream = File.OpenRead(pdb);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();
        var checkedFiles = new List<object>();
        foreach (var handle in reader.Documents)
        {
            var document = reader.GetDocument(handle); var path = reader.GetString(document.Name);
            if (!File.Exists(path)) continue;
            var expected = reader.GetBlobBytes(document.Hash); if (expected.Length == 0) continue;
            var bytes = File.ReadAllBytes(path); var actual = expected.Length == 32 ? SHA256.HashData(bytes) : SHA1.HashData(bytes);
            Assert(actual.SequenceEqual(expected), "PDB/source byte mismatch: " + path);
            checkedFiles.Add(new { path, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() });
        }
        Assert(checkedFiles.Count >= 8, "Too few source checksums in portable PDB.");
        File.WriteAllText(Path.Combine(_output, "compiled-source-audit.json"), JsonSerializer.Serialize(new { passed = true, checkedFiles }, new JsonSerializerOptions { WriteIndented = true }));
    }
    private static void VerifyProjectionOrigins()
    {
        using var stream = File.OpenRead(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".pdb"));
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream); var reader = provider.GetMetadataReader();
        var generated = reader.Documents.Select(h => reader.GetString(reader.GetDocument(h).Name)).Single(p => Path.GetFileName(p) == "ProductionProjections.g.cs");
        var metadata = Path.Combine(Path.GetDirectoryName(generated)!, "production-projection.json");
        using var json = JsonDocument.Parse(File.ReadAllBytes(metadata));
        Assert(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(generated))).ToLowerInvariant() == json.RootElement.GetProperty("generatedSha256").GetString());
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(generated)!, "..", "..", ".."));
        foreach (var origin in json.RootElement.GetProperty("declarations").EnumerateArray())
        {
            var file = Path.Combine(root, origin.GetProperty("path").GetString()!);
            Assert(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant() == origin.GetProperty("sourceSha256").GetString(), "Projection source changed after extraction: " + file);
            Assert(origin.GetProperty("endLine").GetInt32() >= origin.GetProperty("startLine").GetInt32());
        }
        File.Copy(metadata, Path.Combine(_output, "production-projection.json"), true);
    }

    private sealed record Call(EN_MANUAL_STAGE_AXIS Axis, double Distance, bool Relative, double Speed, CancellationToken Token);
    private sealed class Driver
    {
        public readonly List<Call> Calls = [];
        public bool Hold, DelayCleanup, ExternalBusy;
        public int SharedStops, Cancelled;
        public Exception? Failure;
        public TaskCompletionSource<bool> Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task Move(EN_MANUAL_STAGE_AXIS axis, double value, bool relative, double speed, CancellationToken token)
        {
            Calls.Add(new(axis, value, relative, speed, token));
            if (Failure is not null) throw Failure;
            if (!Hold) return;
            try { await Complete.Task.WaitAsync(token); }
            catch (OperationCanceledException) { Cancelled++; throw; }
            finally { if (DelayCleanup) await Cleanup.Task; }
        }
    }
    private sealed class Fixture : IDisposable
    {
        public EN_COMM_STATE State;
        public double Seconds;
        public int Confirmations;
        public readonly List<string> Warnings = [];
        public readonly Driver Driver = new();
        public CManualStageMotionSimulation Simulation { get; }
        public CManualStageMoveOperation? Operation { get; }
        public CManualPowerStagePanel Panel { get; }
        public Fixture(bool withDriver = true, EN_COMM_STATE state = EN_COMM_STATE.Online)
        {
            State = state; Simulation = new(() => Seconds);
            Operation = withDriver ? new(Driver.Move, () => Driver.SharedStops++, () => Driver.ExternalBusy) : null;
            Panel = new(() => [new("Stage Y", "0.000", "0.000", "0"), new("Review X", "0.000", "0.000", "0")], Warnings.Add,
                _ => { Confirmations++; return true; }, Simulation, () => State, Operation);
            Panel.SetActive(true);
        }
        public void Step(string distance = "0.100", string speed = "5.000") { Panel.IsStepJogEnabled = true; Panel.JogStepDistance = distance; Panel.JogStepSpeed = speed; }
        public void Advance(double seconds) { Seconds += seconds; Panel.Refresh(); }
        public void Dispose() { Driver.Complete.TrySetResult(true); Driver.Cleanup.TrySetResult(true); Panel.Stop(); Panel.SetActive(false); }
    }
}
