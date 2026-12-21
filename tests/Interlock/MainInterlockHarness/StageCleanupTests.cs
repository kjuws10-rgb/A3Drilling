using System.Collections.Concurrent;
using System.Reflection;
using Drilling.Common.Interface;
using Drilling.Common.Station;
using static Drilling.Common.Station.CStageRequestSequence;

internal static class StageCleanupTests
{
    private delegate Task Cleanup(int[] controllers, ST_HEAD_SCRIPT_RESULT[] heads,
        Func<int, CancellationToken, Task> endQueue, Func<ST_HEAD_SCRIPT_RESULT, CancellationToken, Task> stop,
        Func<ST_HEAD_SCRIPT_RESULT, CancellationToken, Task> off, CancellationToken token);

    // Exercise the production scheduler without exposing driver internals as a public API.
    private static readonly Cleanup Clean = typeof(CStationProcess).Assembly
        .GetType("Drilling.Common.Station.CStageTaskCleanup", true)!
        .GetMethod("Run", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Cleanup>();

    private static ST_HEAD_SCRIPT_RESULT Head(int controller, int task) =>
        new(controller * 4 + task, controller, task, "", "", 1, 1, DateTimeOffset.UtcNow);

    private static void Require(bool pass, string detail)
    {
        if (!pass) throw new InvalidOperationException(detail);
    }

    public static async Task Run()
    {
        await CheckFeedGroup();
        await CheckQueueDelay();
        await CheckTaskFailures();
        await CheckStage(false);
        await CheckStage(true);
        Console.WriteLine("PASS independent queue cleanup, STOP before OFF, retained failures, 1224/1229 and cleanup retry");
    }

    private static async Task CheckFeedGroup()
    {
        var type = typeof(CStationProcess).Assembly.GetType("Drilling.Common.Automation.CStageFeedGroup", true)!;
        var batch = Activator.CreateInstance(type, nonPublic: true)!;
        var run = type.GetMethod("Run", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<int, Func<Task<string>>, Task<string>>>(batch);
        var report = type.GetMethod("Report", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Action<string>>();
        var peer = type.GetProperty("PeerFailure", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = run(1, async () =>
        {
            await Task.Run(() => report("T4 GX8 AxisFault"));
            fault.SetResult();
            await ended.Task.WaitAsync(deadline.Token);
            Require(peer.GetValue(null) is null, "Original controller lost its failure.");
            return "A1";
        });
        try
        {
            await fault.Task.WaitAsync(deadline.Token);
            Require(peer.GetValue(null) is null, "Unrelated command inherited the failed group.");
            await run(0, async () =>
            {
                var lost = await Task.Run(() => peer.GetValue(null));
                Require(lost != null && !first.IsCompleted, "No stop before A1 EndCommandQueue completed.");
                report("T3 command 30 rejected");
                Require(ReferenceEquals(lost, peer.GetValue(null)) && lost!.ToString()!.Contains("T4 GX8"),
                    "Secondary rejection overwrote first fault.");
                return "A0";
            });
        }
        finally { ended.TrySetResult(); }
        await first;
        Console.WriteLine("PASS A1/T4 fault before queue end blocks A0 feed, preserves first fault and isolates unrelated commands");
    }

    private static async Task CheckQueueDelay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<string>();
        async Task Queue(int controller, CancellationToken token)
        {
            if (controller == 0)
            {
                waiting.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            else
                await waiting.Task.WaitAsync(token);
        }
        Task Stop(ST_HEAD_SCRIPT_RESULT head, CancellationToken _)
        {
            calls.Enqueue($"STOP {head.AutomationNo}");
            return Task.CompletedTask;
        }
        Task Off(ST_HEAD_SCRIPT_RESULT head, CancellationToken _)
        {
            calls.Enqueue($"OFF {head.AutomationNo}");
            done.TrySetResult();
            return Task.CompletedTask;
        }

        var clean = Clean([0, 1], [Head(0, 1), Head(0, 2), Head(1, 1)], Queue, Stop, Off, deadline.Token);
        try { await done.Task.WaitAsync(deadline.Token); }
        finally { deadline.Cancel(); }
        try
        {
            await clean;
            throw new InvalidOperationException("Delayed queue incorrectly released");
        }
        catch (AggregateException error)
        {
            Require(error.InnerExceptions.Single() is TimeoutException && error.Message.Contains("A0/T1,T2 queue"),
                "Missing delayed controller or task identity");
        }
        Require(calls.SequenceEqual(["STOP 1", "OFF 1"]), "Busy queue received a command, or independent controller skipped");
    }

    private static async Task CheckTaskFailures()
    {
        var owned = new List<ST_HEAD_SCRIPT_RESULT> { Head(0, 1), Head(0, 2), Head(0, 3) };
        var calls = new List<string>();
        var retry = false;
        Task Stop(ST_HEAD_SCRIPT_RESULT head, CancellationToken _)
        {
            calls.Add($"STOP {head.TaskNo}");
            if (!retry && head.TaskNo == 1) throw new TimeoutException("no STOP acknowledgement");
            return Task.CompletedTask;
        }
        Task Off(ST_HEAD_SCRIPT_RESULT head, CancellationToken _)
        {
            calls.Add($"OFF {head.TaskNo}");
            if (!retry && head.TaskNo == 2) throw new InvalidOperationException("OFF failed");
            owned.Remove(head);
            return Task.CompletedTask;
        }
        Task Attempt() => Clean([], owned.ToArray(), (_, _) => Task.CompletedTask, Stop, Off, CancellationToken.None);
        try
        {
            await Attempt();
            throw new InvalidOperationException("STOP/OFF errors hidden");
        }
        catch (AggregateException error)
        {
            Require(error.InnerExceptions.Count == 2 && error.Message.Contains("A0/T1 H01 STOP") &&
                error.Message.Contains("A0/T2 H02 laser OFF"), "Missing task failure evidence");
        }
        Require(calls.SequenceEqual(["STOP 1", "STOP 2", "OFF 2", "STOP 3", "OFF 3"]) &&
            owned.Select(h => h.TaskNo).SequenceEqual([1, 2]), "Unsafe STOP/OFF order or ownership lost");
        retry = true;
        calls.Clear();
        await Attempt();
        Require(owned.Count == 0 && calls.SequenceEqual(["STOP 1", "OFF 1", "STOP 2", "OFF 2"]), "Retry touched released tasks");
    }

    private static async Task CheckStage(bool failCleanup)
    {
        var words = new Dictionary<string, int>
        {
            [StgAble] = 0, [StgStart] = 0, [StgComplete] = 0,
            [StgProcessAble] = 1, [StgProcessStart] = 0, [StgProcessComplete] = 0
        };
        ST_STAGE_SIGNAL_SNAPSHOT Read() => new(true, words.ToDictionary(p => p.Key,
            p => new ST_MELSEC_CACHED_VALUE(p.Key, p.Value, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, 1, "")));
        int runs = 0, stops = 0, highWrites = 0, machining = 0;
        Task Write(string id, int value, CancellationToken _)
        {
            words[id] = value;
            if (value != 0) highWrites++;
            return Task.CompletedTask;
        }
        static Task Done(CancellationToken _) => Task.CompletedTask;
        var alarms = new List<string>();
        var sequence = new CStageRequestSequence(Read, Write, new(), _ => { },
            stopTasks: _ => ++stops == 1 && failCleanup
                ? throw new TimeoutException("A0/T1 queue termination") : Task.CompletedTask,
            processMachining: _ => { machining++; return Task.CompletedTask; },
            readOpticPermit: () => new(true, 0L));
        sequence.Failed += failure => alarms.Add(failure.AlarmId);
        void Start() => sequence.Start(Done, Done, Done, _ =>
        {
            runs++;
            throw new TimeoutException("MOF preparation");
        }, loadLatestScripts: Done);

        Start();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (sequence.IsRunning) await Task.Delay(10, deadline.Token);
            Require(alarms.Count == (failCleanup ? 2 : 1) && alarms[0] == "SEQ_PROCESS_PROCESS_TASK_RUN_NG" &&
                (!failCleanup || alarms[1] == "SEQ_PROCESS_PROCESS_SIGNALS_CLEAR_NG"), "Incorrect 1224/1229 chain");
            Require(sequence.NeedsCleanup == failCleanup && stops == 1, "Incorrect cleanup state");
            if (failCleanup)
            {
                var blocked = false;
                try { Start(); } catch (InvalidOperationException) { blocked = true; }
                Require(blocked, "Restart accepted before cleanup");
                Require(await sequence.StopAsync() && !sequence.NeedsCleanup && stops == 2, "Cleanup retry failed");
            }
            Require(runs == 1 && highWrites == 0 && machining == 0, "RUN repeated or Process started without readiness");
        }
        finally { await sequence.StopAsync(); }
    }
}
