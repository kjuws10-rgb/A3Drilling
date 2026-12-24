using System.Collections.Concurrent;
using System.Diagnostics;
using Drilling.Common.Interface;
using Drilling.Common.Station;
using static Drilling.Common.Station.CStageRequestSequence;

internal static class ProcessAbleDelayTests
{
    private enum Scenario { Stop, AbleLost, EarlyStart, EarlyComplete, TaskFault, Normal }

    public static async Task Run()
    {
        foreach (var scenario in Enum.GetValues<Scenario>())
            await Check(scenario);
        Console.WriteLine("PASS AUTO Process ABLE after verification, STOP, lost ABLE, early START/COMPLETE, Task fault and cleanup");
    }

    private static async Task Check(Scenario scenario)
    {
        var words = new ConcurrentDictionary<string, int>
        {
            [StgAble] = 0, [StgStart] = 0, [StgComplete] = 0,
            [StgProcessAble] = 1, [StgProcessStart] = 0, [StgProcessComplete] = 0
        };
        var elapsed = new Stopwatch();
        var high = new List<(string Id, TimeSpan At)>();
        var cleared = new HashSet<string>();
        int runs = 0, stops = 0, machining = 0, failures = 0, fault = 0;

        void Require(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException($"Process ABLE {scenario} · {detail}");
        }

        ST_STAGE_SIGNAL_SNAPSHOT Read() => new(true, words.ToDictionary(p => p.Key,
            p => new ST_MELSEC_CACHED_VALUE(p.Key, p.Value, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, 1, "")));
        Task Write(string id, int value, CancellationToken _)
        {
            if (value != 0) high.Add((id, elapsed.Elapsed));
            else if (stops > 0) cleared.Add(id); // Do not count the initial synchronization writes.
            words[id] = value;
            return Task.CompletedTask;
        }
        static Task Done(CancellationToken _) => Task.CompletedTask;
        // Production rechecks controller readiness just before ABLE. Pause exactly there,
        // instead of waiting for the retired PROCESS_ABLE_DELAY state.
        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sequence = new CStageRequestSequence(Read, Write, new(), _ => { },
            stopTasks: _ => { stops++; return Task.CompletedTask; },
            checkActiveWork: () =>
            {
                if (Volatile.Read(ref fault) != 0) throw new InvalidOperationException("H05 A1/T1 simulated Task fault");
            },
            processMachining: _ => { machining++; return Task.CompletedTask; },
            readOpticPermit: () => new(true, 0L),
            verifyBeforeProcessAble: token =>
            {
                verifying.SetResult();
                return release.Task.WaitAsync(token);
            });
        sequence.Failed += _ => failures++;

        async Task WaitFor(string? state, int timeoutSeconds)
        {
            var wait = Stopwatch.StartNew();
            while (sequence.IsRunning && (state is null || sequence.Status.State != state))
            {
                Require(wait.Elapsed < TimeSpan.FromSeconds(timeoutSeconds), $"timeout in {sequence.Status.State}");
                await Task.Delay(10);
            }
            if (state is not null)
                Require(sequence.IsRunning && sequence.Status.State == state, $"expected {state}, got {sequence.Status}");
        }

        try
        {
            sequence.Start(Done, Done, Done, _ =>
            {
                runs++;
                elapsed.Restart();
                return Task.CompletedTask;
            }, loadLatestScripts: Done);
            await verifying.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(high.Count == 0, "output went high before final controller verification");
            Require(!sequence.Status.ReadyForProcess, "ready was published before ABLE");
            switch (scenario)
            {
                case Scenario.AbleLost: words[StgProcessAble] = 0; break;
                case Scenario.EarlyStart: words[StgProcessStart] = 1; break;
                case Scenario.EarlyComplete: words[StgProcessComplete] = 1; break;
                case Scenario.TaskFault: Volatile.Write(ref fault, 1); break;
                case Scenario.Normal:
                    // Leave STG START low and stop only after the PC has confirmed ABLE.
                    release.SetResult();
                    await WaitFor("PROCESS_WAIT_START", 10);
                    Require(sequence.Status.ReadyForProcess && words[PrcProcessAble] == 1, "missing confirmed ABLE");
                    break;
                case Scenario.Stop: break;
            }
            if (scenario is not (Scenario.Stop or Scenario.Normal))
            {
                release.SetResult();
                await WaitFor(null, 10);
            }
        }
        finally
        {
            Require(await sequence.StopAsync(), "cleanup did not finish");
        }

        Require(runs == 1 && stops == 1 && !sequence.NeedsCleanup && !sequence.IsRunning, "incorrect Task lifetime");
        Require(machining == 0, "machining ran without a valid START");
        Require(cleared.SetEquals([PrcProcessComplete, PrcProcessStart, PrcProcessAble]) &&
            cleared.All(id => words[id] == 0), "missing Process OFF after Task stop");
        Require(failures == (scenario is Scenario.Stop or Scenario.Normal ? 0 : 1), "unexpected sequence failure count");
        if (scenario == Scenario.Normal)
        {
            Require(high.Count == 1 && high[0].Id == PrcProcessAble, "unexpected output before Stage START");
            Require(release.Task.IsCompletedSuccessfully, "missing verification");
            Console.WriteLine($"PASS PRC PROCESS ABLE ON at {high[0].At.TotalSeconds:F3} s after simulated RUN");
        }
        else Require(high.Count == 0, "Process output went high during interrupted verification");
    }
}
