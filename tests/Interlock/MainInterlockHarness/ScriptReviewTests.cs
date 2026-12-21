using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Interface;
using Drilling.Common.Station;
using static Drilling.Common.Station.CStageRequestSequence;

internal static class ScriptReviewTests
{
    public static async Task Run()
    {
        await VerifyLocalSave();
        await Cycle(false, false, false);
        await Cycle(true, false, false);
        await Cycle(false, false, true);
        await Cycle(false, false, false, dropPermit: true);
        await Cycle(false, true, false);
        Console.WriteLine("PASS DoReady/Process-only review stops, output OFF verified, cleanup fault and real 1206 retained");
    }

    private static async Task VerifyLocalSave()
    {
        // No device services: any attempt to dispatch an upload or RUN will fail the test.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var station = (CStationProcess)RuntimeHelpers.GetUninitializedObject(typeof(CStationProcess));
        var hold = new ST_MOF_UPLOAD_HOLD("run", "H01", "width", "DoReady");
        var generated = new ST_SCRIPT_BUILD_RESULT("head.ascript", "run/head.ascript", 1, DateTimeOffset.UtcNow,
            [new(1, 0, 1, "head.ascript", "run/head.ascript", 1, 3, DateTimeOffset.UtcNow)]) { UploadHold = hold };
        typeof(CStationProcess).GetField("_lastScript", flags)!.SetValue(station, generated);
        var upload = typeof(CStationProcess).GetMethod("UploadAutomationScript", flags)!;
        var actions = new CSequenceActionStatusStore();
        await actions.RunAsync("BUILD", () => Task.CompletedTask);
        foreach (var stage in new[] { false, true })
        {
            var result = await actions.RunWithResultAsync("UPLOAD", () => Task.FromResult(
                (ST_MOF_UPLOAD_HOLD?)upload.Invoke(station, [null, CancellationToken.None, stage])));
            var states = actions.GetSnapshot();
            if (result != hold || states["BUILD"].State != EN_SEQUENCE_ACTION_STATE.Completed ||
                states["UPLOAD"].State != EN_SEQUENCE_ACTION_STATE.Stopped || !states["UPLOAD"].Detail.Contains("H01"))
                throw new Exception("saved script misreported as upload success/failure");
        }
        typeof(CStationProcess).GetMethod("RunScannerProcess", flags)!.Invoke(station, [null, CancellationToken.None]);
        var pending = new TaskCompletionSource<ST_MOF_UPLOAD_HOLD?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRun = actions.RunWithResultAsync("UPLOAD", () => pending.Task);
        actions.ResetToWaiting(["UPLOAD"]);
        pending.SetResult(hold);
        if (await oldRun != hold || actions.GetSnapshot()["UPLOAD"].State != EN_SEQUENCE_ACTION_STATE.Waiting)
            throw new Exception("old hold overwrote RESET");
        Console.WriteLine("PASS saved script returns without exception or dispatch, BUILD complete, UPLOAD stopped, RESET preserved");
    }

    private static async Task Cycle(bool replay, bool uploadFailure, bool failOff, bool dropPermit = false)
    {
        var words = new Dictionary<string, int>
        {
            [StgAble] = replay ? 0 : 1, [StgStart] = 0, [StgComplete] = 0,
            [StgProcessAble] = replay ? 1 : 0, [StgProcessStart] = 0, [StgProcessComplete] = 0
        };
        var failures = new List<string>();
        var logs = new List<string>();
        int builds = 0, completed = 0, motion = 0;
        ST_STAGE_SIGNAL_SNAPSHOT Read() => new(true, words.ToDictionary(p => p.Key,
            p => new ST_MELSEC_CACHED_VALUE(p.Key, p.Value, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, 1, "")));
        Task Write(string id, int value, CancellationToken token)
        {
            if (id == PrcAble && value == 1) words[StgStart] = 1;
            if (value == 1 && id is (PrcComplete or PrcProcessAble or PrcProcessStart or PrcProcessComplete)) completed++;
            if (id == PrcStart && value == 0 && builds > 0 && failOff) throw new IOException("OFF failed");
            words[id] = value;
            return Task.CompletedTask;
        }
        Task<ST_MOF_UPLOAD_HOLD?> Rejected(CancellationToken token)
        {
            builds++;
            if (uploadFailure) throw new IOException("upload failed");
            var generated = new ST_SCRIPT_BUILD_RESULT("PROCESS_H01.ascript", "run/PROCESS_H01.ascript", 1, DateTimeOffset.UtcNow, [])
            {
                UploadHold = new("run", "H01", "review", "DoReady")
            };
            return Task.FromResult<ST_MOF_UPLOAD_HOLD?>(generated.UploadHold);
        }
        Task<ST_MOF_UPLOAD_HOLD?> Motion(CancellationToken _) { motion++; return Task.FromResult<ST_MOF_UPLOAD_HOLD?>(null); }
        static Task Done(CancellationToken _) => Task.CompletedTask;
        var actions = new CSequenceActionStatusStore();
        var seq = new CStageRequestSequence(Read, Write, actions, logs.Add, processMachining: Motion,
            readOpticPermit: () => dropPermit && builds > 0 ? new(false, 1L) : new(true, 0L));
        seq.Failed += error => failures.Add(error.AlarmId);
        seq.Start(Done, replay ? Motion : Rejected, Motion, Motion, loadLatestScripts: replay ? Rejected : Motion);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            while (seq.IsRunning) await Task.Delay(5, deadline.Token);
            if (builds != 1 || completed != 0 || motion != 0) throw new Exception("unexpected stage work");
            const string upload = "SEQ_DOREADY_DOREADY_SCRIPT_BUILD_UPLOAD_NG";
            if (uploadFailure)
            {
                if (failures.Single() != upload) throw new Exception("lost 1206");
                return;
            }
            if (actions.GetSnapshot()[CSequenceActionIds.BuildUploadScript].State != EN_SEQUENCE_ACTION_STATE.Stopped ||
                logs.Any(l => l.Contains("ACTION_DONE " + CSequenceActionIds.BuildUploadScript) || l.Contains("ACTION_FAILED")))
                throw new Exception("hold reported as success or error");
            if (failOff)
            {
                if (!seq.NeedsCleanup || failures.Count == 0 || failures.Contains(upload))
                    throw new Exception("OFF error not reported");
                return;
            }
            if (seq.NeedsCleanup || seq.Status.State != ScriptReviewState || failures.Count != 0 ||
                logs.Count(l => l.Contains("CLEANUP_OUTPUT_CONFIRMED")) != 3 ||
                words.Any(kv => kv.Key.StartsWith("HANDSHAKE_PRC_") && kv.Value != 0))
                throw new Exception("invalid script review stop: " + string.Join("\n", logs.TakeLast(8)));
        }
        finally { if (seq.IsRunning) await seq.StopAsync(); }
    }
}
