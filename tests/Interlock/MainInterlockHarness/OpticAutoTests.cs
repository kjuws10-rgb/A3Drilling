using Drilling.Common.Interface;
using Drilling.Common.Station;
using static Drilling.Common.Station.CStageRequestSequence;

internal static class OpticAutoTests
{
    // Optic tests focus on permit transitions. ProcessAbleDelayTests exercises the real 30 s.
    private sealed class FastClock : TimeProvider
    {
        private long _stamp;
        public override long GetTimestamp() => Interlocked.Add(ref _stamp, 31 * TimestampFrequency);
    }

    private enum Scenario
    {
        Normal, BeforeStart, StaleBeforeStart, Fault, RecoveredBetweenChecks, DelayBetweenChecks,
        Sustained, ResultError, CleanupRetry, Stop
    }
    private enum IdleScenario { CachedRequest, PartialRequest, StopAndLeave, StopAndRearm, Loss }

    public static async Task Run()
    {
        await CheckEntryBlocked(new(false, 0L));
        await CheckEntryBlocked(new(false, 0L, RetryAgeMs: 1200));
        var recovered = new ST_OPTIC_AUTO_PERMIT(true, 0L, DelayRevision: 1);
        await CheckIdleDelay(IdleScenario.CachedRequest, recovered);
        await CheckIdleDelay(IdleScenario.PartialRequest, recovered);
        await CheckIdleDelay(IdleScenario.StopAndLeave, recovered);
        await CheckIdleDelay(IdleScenario.StopAndRearm, recovered);
        await CheckIdleDelay(IdleScenario.Loss, new(false, 0L)); // Delay exceeded the retry limit.
        await CheckIdleDelay(IdleScenario.Loss, new(false, 1L)); // Explicit Run Unable.
        await CheckIdleDelay(IdleScenario.Loss, new(true, 1L));  // Fault and 101 between checks.

        await CheckCycle(Scenario.Normal, doReady: true);
        await CheckCycle(Scenario.BeforeStart, doReady: false);
        await CheckCycle(Scenario.StaleBeforeStart, doReady: false);
        await CheckCycle(Scenario.Fault, doReady: false);
        await CheckCycle(Scenario.RecoveredBetweenChecks, doReady: true);
        await CheckCycle(Scenario.DelayBetweenChecks, doReady: true);
        await CheckCycle(Scenario.Sustained, doReady: true);
        await CheckCycle(Scenario.ResultError, doReady: false);
        await CheckCycle(Scenario.CleanupRetry, doReady: true);
        await CheckCycle(Scenario.Stop, doReady: false);
        Console.WriteLine("PASS OPTIC AUTO entry, wait, ProcessOnly, DoReady, delayed fault, recovery, STOP");
        Console.WriteLine("PASS OPTIC idle retry, withdrawn request, fresh restart, stale before START and missed delay during machining");
        Console.WriteLine("PASS OPTIC cached and partial requests, operator exit and rearm after STOP during idle retry");
        Console.WriteLine("PASS OPTIC sustained loss, single permit-loss log, result failure, cleanup retry, INIT protection and completion ordering");
    }

    private static async Task CheckEntryBlocked(ST_OPTIC_AUTO_PERMIT permit)
    {
        var blocked = new CStageRequestSequence(() => throw new InvalidOperationException("unexpected read"),
            (_, _, _) => Task.CompletedTask, new(), _ => { }, readOpticPermit: () => permit);
        try
        {
            var refused = false;
            try { StartCycle(blocked); }
            catch (InvalidOperationException) { refused = true; }
            Require(refused && !blocked.IsRunning, $"invalid W400A at AUTO entry: {permit}");
        }
        finally { await blocked.StopAsync(); }
    }

    private static async Task CheckIdleDelay(IdleScenario scenario, ST_OPTIC_AUTO_PERMIT next)
    {
        // @시뮬 [자동공정] 요청 - 실제 시간을 늦추지 않고 수신 상태와 Stage 요청을 독립적으로 바꾼다.
        int phase = 0, requested = 0, delayedChecks = 0, idleReads = 0;
        int partialReads = 0, cachedReads = 0;
        var cachedAt = DateTimeOffset.UtcNow;
        var partial = scenario == IdleScenario.PartialRequest;
        int initialWrites = partial ? 3 : 0;
        int waits = 0, recoveries = 0, losses = 0, writes = 0, actions = 0;
        var words = new Dictionary<string, int> { [StgAble] = 0, [StgStart] = 0, [StgComplete] = 0 };
        ST_OPTIC_AUTO_PERMIT Permit()
        {
            var current = Volatile.Read(ref phase);
            // @시뮬 [자동공정] 검증 - 출력 초기화 후 ABLE과 START가 함께 ON인 동안 한 번 더 정상 확인한 다음 지연시킨다.
            if (current == 0 && partialReads >= 3) Volatile.Write(ref phase, 1);
            if (current != 1) return current == 0 ? new(true, 0L) : next;
            if (Volatile.Read(ref requested) != 0) Interlocked.Increment(ref delayedChecks);
            return new(false, 0L, RetryAgeMs: 1200);
        }
        ST_STAGE_SIGNAL_SNAPSHOT Read()
        {
            var request = Volatile.Read(ref requested);
            words[StgAble] = request == 0 ? 0 : 1;
            if (request == 0)
            {
                words[StgStart] = 0;
                Interlocked.Increment(ref idleReads);
            }
            else if (partial && Volatile.Read(ref phase) != 2)
            {
                words[StgStart] = 1;
                if (writes == initialWrites) partialReads++;
            }
            else if (request == 2) Interlocked.Increment(ref cachedReads);
            return new(true, words.ToDictionary(p => p.Key,
                p => new ST_MELSEC_CACHED_VALUE(p.Key, p.Value, EN_MELSEC_CACHE_STATE.Valid,
                    request == 2 && p.Key == StgAble ? cachedAt : DateTimeOffset.UtcNow, 1, "")));
        }
        Task Write(string id, int value, CancellationToken token)
        {
            Interlocked.Increment(ref writes);
            words[id] = value;
            if (id == PrcAble && value == 1) words[StgStart] = 1;
            return Task.CompletedTask;
        }
        Task RunAction(CancellationToken token)
        {
            Interlocked.Increment(ref actions);
            return Task.CompletedTask;
        }
        var sequence = new CStageRequestSequence(Read, Write, new(), message =>
        {
            if (message.Contains(" OPTIC_WAIT ", StringComparison.Ordinal)) Interlocked.Increment(ref waits);
            if (message.Contains(" OPTIC_RECOVERED ", StringComparison.Ordinal)) Interlocked.Increment(ref recoveries);
            if (message.Contains(" OPTIC_PERMIT_LOST ", StringComparison.Ordinal)) Interlocked.Increment(ref losses);
        }, readOpticPermit: Permit);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, deadline.Token);
        }
        try
        {
            sequence.Start(RunAction, RunAction, RunAction, RunAction);
            await Until(() => Volatile.Read(ref idleReads) > 0);
            if (partial) Volatile.Write(ref requested, 1);
            else Volatile.Write(ref phase, 1);
            await Until(() => Volatile.Read(ref waits) != 0 || !sequence.IsRunning);
            Require(!sequence.CheckOpticAuto() && sequence.IsRunning, $"{scenario}: idle STALE must not trigger UI exit");
            Volatile.Write(ref requested, 1);
            await Until(() => Volatile.Read(ref delayedChecks) >= 2);
            Require(!sequence.CheckOpticAuto() && sequence.IsRunning && writes == initialWrites && actions == 0 && waits == 1,
                "no initialization writes or actions on a Stage request during idle STALE");

            if (scenario is IdleScenario.StopAndLeave or IdleScenario.StopAndRearm)
            {
                Require(await sequence.StopAsync() && !sequence.IsRunning, "STOP during idle retry");
                if (scenario == IdleScenario.StopAndLeave)
                {
                    Require(!sequence.LeaveOpticAuto() && losses == 0, "operator exit during idle retry is not a permit loss");
                    return;
                }
                bool refused = false;
                try { sequence.Start(RunAction, RunAction, RunAction, RunAction); }
                catch (InvalidOperationException) { refused = true; }
                Require(refused && !sequence.IsRunning && losses == 0, "STOP must not allow rearm on stale data");
            }
            // @시뮬 [자동공정] 검증 - 101 복귀 전의 ABLE=1 캐시를 유지하다가 새 표본에서 철회를 알린다.
            cachedAt = DateTimeOffset.UtcNow.AddMilliseconds(-100);
            Volatile.Write(ref requested, scenario == IdleScenario.CachedRequest ? 2 : 0);
            Volatile.Write(ref phase, 2);
            if (scenario == IdleScenario.Loss)
            {
                await Until(() => !sequence.IsRunning);
                Require(sequence.CheckOpticAuto() && sequence.LeaveOpticAuto() && losses == 1 && recoveries == 0 &&
                    writes == 0 && actions == 0, $"retry must end on {next}");
                return;
            }
            if (scenario == IdleScenario.StopAndRearm)
                sequence.Start(RunAction, RunAction, RunAction, RunAction);
            else
                await Until(() => Volatile.Read(ref recoveries) != 0);
            if (scenario == IdleScenario.CachedRequest)
            {
                await Until(() => Volatile.Read(ref cachedReads) >= 2 || Volatile.Read(ref writes) > 0);
                Require(writes == 0 && actions == 0, "pre-recovery ABLE must not initialize outputs");
                Volatile.Write(ref requested, 0);
            }
            var before = Volatile.Read(ref idleReads);
            await Until(() => Volatile.Read(ref idleReads) > before);
            Require(!sequence.CheckOpticAuto() && sequence.IsRunning && writes == initialWrites && actions == 0,
                "withdrawn request must not be replayed after 101");
            Volatile.Write(ref requested, 1);
            await Until(() => sequence.Status.State == "WAIT_COMPLETE");
            Require(actions == 2 && writes > initialWrites && await sequence.StopAsync() && !sequence.LeaveOpticAuto() &&
                waits == 1 && recoveries == 1 && losses == 0,
                $"{scenario}: fresh DoReady accepted once after 101");
        }
        finally { await sequence.StopAsync(); }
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
        bool beforeStart = scenario is Scenario.BeforeStart or Scenario.StaleBeforeStart;
        int permit = 0, injectStaleStart = 0;
        // Only the real Stage sequence worker accesses these simulated handshake words.
        var words = new Dictionary<string, int>
        {
            [StgAble] = doReady ? 1 : 0, [StgStart] = 0, [StgComplete] = 0,
            [StgProcessAble] = doReady ? 0 : 1, [StgProcessStart] = 0, [StgProcessComplete] = 0
        };
        ST_STAGE_SIGNAL_SNAPSHOT Read()
        {
            // @시뮬 [자동공정] 요청 - STG START 수신 시점에 지연을 걸어 PRC START 직전의 재검증을 확인한다.
            if (Interlocked.Exchange(ref injectStaleStart, 0) != 0)
            {
                words[StgProcessStart] = 1;
                Volatile.Write(ref permit, 3);
            }
            return new(true, words.ToDictionary(p => p.Key,
                p => new ST_MELSEC_CACHED_VALUE(p.Key, p.Value, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, 1, "")));
        }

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
            if (id == PrcProcessAble && value == 1 && !beforeStart) words[StgProcessStart] = 1;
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

        var machining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool deferred = scenario is Scenario.Fault or Scenario.RecoveredBetweenChecks or Scenario.DelayBetweenChecks or Scenario.Sustained;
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
            readOpticPermit: () => Volatile.Read(ref permit) switch
            {
                0 => new(true, 0L),
                1 => new(false, 1L),
                2 => new(true, 1L),
                3 => new(false, 0L, RetryAgeMs: 1200),
                _ => new(true, 0L, DelayRevision: 1)
            },
            onProcessReleased: () =>
            {
                Require(releases == 1 && completes == 1 && results == 1, "publish Complete after release");
                published++;
            });
        typeof(CStageRequestSequence).GetProperty("ProcessAbleClock",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(sequence, new FastClock());
        sequence.Failed += _ => failures++;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, deadline.Token);
        }

        try
        {
            StartCycle(sequence);
            if (beforeStart)
            {
                await Until(() => sequence.Status.State == "PROCESS_WAIT_START");
                if (scenario == Scenario.StaleBeforeStart)
                {
                    Volatile.Write(ref injectStaleStart, 1);
                    await Until(() => !sequence.IsRunning || Volatile.Read(ref starts) != 0);
                    Require(starts == 0 && sequence.CheckOpticAuto(), "STALE at STG START must block PRC START without UI polling");
                }
                else
                {
                    Volatile.Write(ref permit, 1);
                    Require(sequence.CheckOpticAuto(), "fault while waiting for START must not be deferred");
                }
                await Until(() => !sequence.IsRunning);
                Require(starts == 0 && stops == 1 && completes == 0 && failures == 0, "stop prepared tasks before START");
                Volatile.Write(ref permit, scenario == Scenario.StaleBeforeStart ? 4 : 2);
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
            // @시뮬 [자동공정] 검증 - UI가 지연을 보지 못해도 이미 시작한 가공은 정리 후 AUTO를 해제한다.
            if (scenario == Scenario.DelayBetweenChecks) Volatile.Write(ref permit, 4);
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
