using System.IO;
using Drilling.Common.Managers;
using Drilling.Common.Station;
using Drilling.File.Script;

internal static class MofAuxReplayTests
{
    public static void Run()
    {
        using var temp = new TempScripts();
        var old = MofAuxTests.Model(headFlip: "OFF");
        var current = MofAuxTests.Model();
        foreach (var mode in new[] { "Standard", "BufferedRun" })
        {
            var saved = temp.Files.Build(old, mode);
            var path = saved.HeadScripts.Single().FilePath;
            var original = File.ReadAllBytes(path);
            RejectReplay(temp.Files, current, mode);
            Require(original.SequenceEqual(File.ReadAllBytes(path)), "existing file untouched");
            Require(temp.Files.LoadLatest(old, mode).MofReadyRunId == saved.MofReadyRunId, "matching OFF replay");

            var built = temp.Files.Build(current, mode);
            var loaded = temp.Files.LoadLatest(current, mode);
            Require(loaded.MofReadyRunId == built.MofReadyRunId && loaded.HeadScripts.Single().FilePath == built.HeadScripts.Single().FilePath,
                "current run and script preserved");
            var input = new Dictionary<string, string>(current.Parameters)
            {
                [CSettingManager.AutoRunMofLaserKey] = "OFF"
            };
            var dryRun = temp.Files.LoadLatest(current with { Parameters = input }, mode);
            var off = File.ReadAllText(dryRun.HeadScripts.Single().FilePath);
            Require(!off.Contains("GalvoLaser.On)") && off.Contains("AuxiliaryFeedback) >= "), "laser suppression and AUX");

            // Same header, wrong sign or comparison inside the generated commands.
            var activePath = built.HeadScripts.Single().FilePath;
            var script = File.ReadAllText(activePath);
            foreach (var invalid in new[] { "<= -", ">= -", "<= " })
            {
                File.WriteAllText(activePath, script.Replace("AuxiliaryFeedback) >= ", "AuxiliaryFeedback) " + invalid));
                RejectReplay(temp.Files, current, mode);
            }
            Console.WriteLine($"PASS {mode} AUX replay, run ID, laser OFF and stale trigger rejection");
        }

        var head = current.HeadPlans.Single();
        var bad = head with { Shots = [head.Shots[0] with { EncoderWaitPosition = 10 }, head.Shots[^1]] };
        try
        {
            temp.Files.Build(current with { HeadPlans = [bad] });
            throw new Exception("Unexpected mixed direction accepted");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Shift Y")) { }
        var defaults = new Dictionary<string, string>(current.Parameters);
        defaults.Remove("SCAN_ENCODER_FEEDBACK_FLIP");
        defaults.Remove("H01_ENCODER_FEEDBACK_FLIP");
        var defaultScript = temp.Files.Build(current with { Parameters = defaults }).HeadScripts.Single();
        Require(File.ReadAllText(defaultScript.FilePath).Contains("AuxiliaryFeedback) >= "), "default polarity");
        Console.WriteLine("PASS default polarity and invalid sign before script creation");
    }

    private static void RejectReplay(CAutomation1ScriptFile files, ST_PROCESS_MODEL model, string mode)
    {
        try { files.LoadLatest(model, mode); }
        catch (InvalidDataException ex) when (ex.Message.Contains("AUX") && ex.Message.Contains("DoReady")) { return; }
        throw new Exception("Stale AUX trigger accepted");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new Exception(detail);
    }

    private sealed class TempScripts : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("MofAuxReplay-");
        public CAutomation1ScriptFile Files => new(directory.FullName);
        public void Dispose() => directory.Delete(recursive: true);
    }
}
