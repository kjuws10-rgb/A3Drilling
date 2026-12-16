global using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Drilling.Common.Recipe;

internal static partial class Program
{
    private static readonly List<object> Checks = [];
    private static int _failures, _assertions;
    private static string _output = "", _repository = "";
    private static Application _app = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        _output = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--")) ?? "artifacts");
        Directory.CreateDirectory(_output);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Drilling.Common", "Recipe", "CManualShiftOffsetState.cs"))) directory = directory.Parent;
        _repository = directory?.FullName ?? throw new DirectoryNotFoundException("Current production source root not found.");
        _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(_app.Dispatcher));
        var task = Run(args.Contains("--pure-only")); var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => _app.Dispatcher.BeginInvoke(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        try { return task.GetAwaiter().GetResult(); }
        finally { _app.Shutdown(); }
    }

    private static async Task<int> Run(bool pureOnly)
    {
        await LedgerCases(); await StationBoundaryCases(); await MainBoundaryCases(); await GeometryCases(); if (!pureOnly) { await PopupCases(); await ReviewPopupCases(); }
        await Case("portable_pdb_and_projection_origins_match_current_source", () => { VerifySources(); return Task.CompletedTask; });
        var vendors = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? "")
            .Where(n => n.StartsWith("Aerotech", StringComparison.OrdinalIgnoreCase) || n.StartsWith("ACS.SPii", StringComparison.OrdinalIgnoreCase)
                || n is "CmdLib" or "CmdLib8742" or "DeviceIOLib" or "NpEthernet" or "Newport.XPS.CommandInterface").ToArray();
        await Case("vendor_device_assembly_loads_zero", () => { Assert(vendors.Length == 0, string.Join(',', vendors)); return Task.CompletedTask; });
        var result = new { schema = "manual-shift-offset-harness/1", version = "12.13.0", passed = _failures == 0,
            tests = Checks.Count, failures = _failures, assertions = _assertions, pureOnly, vendorDeviceAssemblyLoads = vendors.Length,
            scope = "Actual ledger, coordinate builder, script text writer and popups; exact managed Review calculations, Root Main transaction and Station merge/completion helpers with fake service ports. No full Root/Station/device construction, hardware scanning or script execution. Actual task-completion checkpoints/callers are independently traced.", checks = Checks };
        File.WriteAllText(Path.Combine(_output, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{Checks.Count - _failures}/{Checks.Count} PASS; {_assertions} assertions; vendor loads={vendors.Length}");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task Case(string name, Func<Task> action)
    {
        try { await action(); Checks.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception e) { _failures++; Checks.Add(new { name, passed = false, error = e.ToString() }); Console.WriteLine("FAIL " + name + ": " + e.Message); }
    }
    private static void Assert(bool condition, string message = "Assertion failed") { _assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Near(double actual, double expected, double epsilon = 1e-9) => Assert(Math.Abs(actual - expected) <= epsilon, $"{actual:R} != {expected:R}");
    private static void Reject(Action action)
    {
        try { action(); } catch (ArgumentException) { _assertions++; return; } catch (InvalidOperationException) { _assertions++; return; }
        throw new InvalidOperationException("Expected rejection.");
    }
    private static string F6(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
    private static void Invoke(object target, string name, params object?[] args)
    {
        try { (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException(name)).Invoke(target, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static void VerifySources()
    {
        using var stream = File.OpenRead(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".pdb"));
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream); var reader = provider.GetMetadataReader();
        var inputs = new List<object>(); string? generated = null;
        foreach (var handle in reader.Documents)
        {
            var doc = reader.GetDocument(handle); var path = reader.GetString(doc.Name); if (!File.Exists(path)) continue;
            var expected = reader.GetBlobBytes(doc.Hash); if (expected.Length == 0) continue;
            var bytes = File.ReadAllBytes(path); var actual = expected.Length == 32 ? SHA256.HashData(bytes) : SHA1.HashData(bytes);
            Assert(actual.SequenceEqual(expected), "Compiled source byte mismatch: " + path); inputs.Add(new { path, sha256 = Hash(path) });
            if (Path.GetFileName(path) == "ProductionProjections.g.cs") generated = path;
        }
        Assert(inputs.Count >= 12 && generated is not null);
        var metadataPath = Path.Combine(Path.GetDirectoryName(generated!)!, "production-projection.json");
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(metadataPath));
        Assert(Hash(generated!) == metadata.RootElement.GetProperty("generatedSha256").GetString());
        foreach (var origin in metadata.RootElement.GetProperty("declarations").EnumerateArray())
            Assert(Hash(Path.Combine(_repository, origin.GetProperty("path").GetString()!)) == origin.GetProperty("sourceSha256").GetString(), "Projection origin source changed.");
        File.Copy(metadataPath, Path.Combine(_output, "production-projection.json"), true);
        File.WriteAllText(Path.Combine(_output, "compiled-source-audit.json"), JsonSerializer.Serialize(new { passed = true, inputs }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
