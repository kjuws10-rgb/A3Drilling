using Drilling.Common.Interface;
using Drilling.Common.Station;
using static Drilling.Common.Station.CStageRequestSequence;

internal static class OpticAutoTests
{
    private enum Scenario { Normal, BeforeStart, Fault, RecoveredBetweenChecks, Sustained, ResultError, CleanupRetry, Stop }

    public static async Task Run()
    {
        var blocked = new CStageRequestSequence(() => throw new InvalidOperationException("unexpected read"),
            (_, _, _) => Task.CompletedTask, new(), _ => { }, readOpticPermit: () => (false, 0L));
        try
        {
            var refused = false;
            try { StartCycle(blocked); }
            catch (InvalidOperationException) { refused = true; }
            Require(refused && !blocked.IsRunning, "invalid W400A at AUTO entry");
        }
        finally { await blocked.StopAsync(); }

        await CheckCycle(Scenario.Normal, doReady: true);
        await CheckCycle(Scenario.BeforeStart, doReady: false);
        await CheckCycle(Scenario.Fault, doReady: false);
        await CheckCycle(Scenario.RecoveredBetweenChecks, doReady: true);
        await CheckCycle(Scenario.Sustained, doReady: true);
        await CheckCycle(Scenario.ResultError, doReady: false);
        await CheckCycle(Scenario.CleanupRetry, doReady: true);
        await CheckCycle(Scenario.Stop, doReady: false);
        Console.WriteLine("PASS OPTIC AUTO entry, wait, ProcessOnly, DoReady, delayed fault, recovery, STOP");
        Console.WriteLine("PASS OPTIC sustained loss, single permit-loss log, result failure, cleanup retry, INIT protection and completion ordering");
    }

    private static void StartCycle(CStageRequestSequence sequence)
    {
        static Task Done(CancellationToken _) => Task.CompletedTask;
        sequence.Start(Done, Done, Done, Done, loadLatestScripts: Done);
    }

    private static async Task CheckCycle(Scenario scenario, bool doReady)
    {
        int permitLosses = 0;
        await RunCycle(scenario, doReady, message =>
        {
            // Raw Stage logs include a Cycle= prefix. Both the worker and UI can check the same loss.
            if (message.Contains(" OPTIC_PERMIT_LOST ", StringComparison.Ordinal))
                Interlocked.Increment(ref permitLosses);
        });
        int expected = scenario == Scenario.Normal ? 0 : 1;
        Require(permitLosses == expected, $"{scenario}: expected {expected} OPTIC_PERMIT_LOST events, got {permitLosses}");
    }

    private static async Task RunCycle(Scenario scenario, bool doReady, Action<string> log)
    {
        // Only the real Stage sequence worker accesses these simulated handshake words.
        var words = new Dictionary<string, int>
        {
            [StgAble] = doReady ? 1 : 0, [StgStart] = 0, [StgComplete] = 0,
            [StgProcessAble] = doReady ? 0 : 1, [StgProcessStart] = 0, [StgProcessComplete] = 0
        };
        ST_STAGE_SIGNAL_SNAPSHOT Read() => new(true, words.ToDictionary(p => p.Key,
            p => new ST_MELSEC_CACHED_VALUE(p.Key, p.Value, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, 1, "")));

        int starts = 0, results = 0, stops = 0, completes = 0, releases = 0, published = 0, failures = 0;
        Task Write(string id, int value, CancellationToken token)
        {
            words[id] = value;
            if (id == PrcAble && value == 1) words[StgStart] = 1;
            if (id == PrcComplete && value == 1) words[StgComplete] = 1;
            if (id == PrcAble && value == 0 && words[StgComplete] == 1)
            {
                words[StgAble] = words[StgStart] = words[StgComplete] = 0;
                words[StgProcessAble] = 1;
            }
            if (id == PrcProcessAble && value == 1 && scenario != Scenario.BeforeStart) words[StgProcessStart] = 1;
            if (id == PrcProcessStart && value == 1) starts++;
            if (id == PrcProcessComplete && value == 1)
            {
                completes++;
                words[StgProcessComplete] = 1;
            }
            if (id == PrcProcessAble && value == 0 && words[StgProcessComplete] == 1)
                words[StgProcessAble] = words[StgProcessStart] = words[StgProcessComplete] = 0;
            return Task.CompletedTask;
        }

        int permit = 0; // Valid → denied → restored, without losing the observed fault revision.
        var machining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool deferred = scenario is Scenario.Fault or Scenario.RecoveredBetweenChecks or Scenario.Sustained;
        bool saveError = scenario is Scenario.ResultError or Scenario.CleanupRetry;
        var sequence = new CStageRequestSequence(Read, Write, new(), log,
            stopTasks: _ =>
            {
                if (++stops == 1 && scenario == Scenario.CleanupRetry)
                    throw new InvalidOperationException("test cleanup failure");
                return Task.CompletedTask;
            },
            processMachining: token => { machining.SetResult(); return finish.Task.WaitAsync(token); },
            processResults: _ =>
            {
                if (saveError) throw new InvalidOperationException("test result failure");
                results++;
                return Task.CompletedTask;
            },
            releaseProcessTasks: async token =>
            {
                release.SetResult();
                await released.Task.WaitAsync(token);
                releases++;
                if (deferred) words[StgProcessAble] = 1; // The next glass must not start.
            },
            readOpticPermit: () => Volatile.Read(ref permit) switch { 0 => (true, 0L), 1 => (false, 1L), _ => (true, 1L) },
            onProcessReleased: () =>
            {
                Require(releases == 1 && completes == 1 && results == 1, "publish Complete after release");
                published++;
            });
        sequence.Failed += _ => failures++;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, deadline.Token);
        }

        try
        {
            StartCycle(sequence);
            if (scenario == Scenario.BeforeStart)
            {
                await Until(() => sequence.Status.State == "PROCESS_WAIT_START");
                Volatile.Write(ref permit, 1);
                Require(sequence.CheckOpticAuto(), "fault while waiting for START must not be deferred");
                await Until(() => !sequence.IsRunning);
                Require(starts == 0 && stops == 1 && completes == 0 && failures == 0, "stop prepared tasks before START");
                Volatile.Write(ref permit, 2);
                bool refused = false;
                try { StartCycle(sequence); }
                catch (InvalidOperationException) { refused = true; }
                Require(refused && sequence.LeaveOpticAuto(), "INIT must not clear loss before MANUAL");
                words[StgProcessAble] = 0;
                StartCycle(sequence);
                Require(!sequence.CheckOpticAuto() && await sequence.StopAsync() && !sequence.LeaveOpticAuto(), "new AUTO baseline");
                return;
            }

            await machining.Task.WaitAsync(deadline.Token);
            if (scenario == Scenario.Stop)
            {
                Volatile.Write(ref permit, 1);
                Require(!sequence.CheckOpticAuto() && await sequence.StopAsync() && stops == 1 && results == 0 &&
                    completes == 0 && published == 0 && sequence.LeaveOpticAuto(), "explicit STOP overrides deferral");
                return;
            }
            if (scenario is Scenario.Fault or Scenario.Sustained || saveError)
            {
                Volatile.Write(ref permit, 1);
                Require(!sequence.CheckOpticAuto(), "defer AUTO exit during machining");
            }
            if (scenario is Scenario.Fault or Scenario.RecoveredBetweenChecks) Volatile.Write(ref permit, 2);
            finish.SetResult();
            if (saveError)
            {
                await Until(() => !sequence.IsRunning);
                Require(failures > 0 && published == 0 && completes == 0 && releases == 0 && stops == 1,
                    "result failure must not issue COMPLETE");
                if (scenario == Scenario.CleanupRetry)
                {
                    Require(sequence.NeedsCleanup && !sequence.LeaveOpticAuto(), "no premature handover");
                    Require(await sequence.StopAsync() && stops == 2, "cleanup retry");
                }
                Require(sequence.LeaveOpticAuto() && !sequence.LeaveOpticAuto(), "latched permit loss after failed process");
                return;
            }
            await release.Task.WaitAsync(deadline.Token);
            Require(results == 1 && completes == 1 && words[PrcProcessComplete] == 0 && words[PrcProcessStart] == 0 &&
                words[PrcProcessAble] == 0 && published == 0 && !sequence.CheckOpticAuto(), "finish handshake before AUTO exit");
            released.SetResult();
            await Until(() => deferred ? !sequence.IsRunning : sequence.Status.State == "WAIT_DOREADY");
            Require(sequence.CheckOpticAuto() == deferred && published == 1 && failures == 0, "fault state after release");
            Require(await sequence.StopAsync() && releases == 1 && starts == 1 && stops == 0, "no restart or extra STOP");
            Require(sequence.LeaveOpticAuto() == deferred && !sequence.LeaveOpticAuto(), "consume latched permit loss once");
        }
        finally { await sequence.StopAsync(); }
    }

    private static void Require(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException("OPTIC AUTO: " + why);
    }
}
