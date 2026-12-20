using System.IO;
using System.Reflection;
using Drilling.Common.Alarm;
using Drilling.Common.Interface;
using Drilling.Common.Station;
using Drilling.File.JHMI;
using static Drilling.Common.Station.CStageRequestSequence;
using Drilling.Common.Automation;

public static class MofZeroTests
{
    private static readonly ST_MOF_ZERO_TARGET First = new(0, 1, "GX_1");
    private static readonly ST_MOF_ZERO_TARGET Second = new(0, 2, "GX_2");

    public static async Task Run()
    {
        await CheckOrder();
        await CheckFailures();
        await CheckStop();
        await CheckStage();
    }

    // Hold each controller's first command open until both have entered. No hardware or polling cache.
    private static async Task CheckOrder()
    {
        var axes = Enumerable.Range(0, 8).Select(i => new ST_MOF_ZERO_TARGET(i / 4, i % 4 + 1, $"GX_{i + 1}")).ToArray();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0, finished = 0;
        int[] active = [0, 0], reads = [0, 0];
        var writes = new System.Collections.Concurrent.ConcurrentBag<ST_MOF_ZERO_TARGET>();
        var operation = new CProcessMofZeroOperation(async (target, token) =>
        {
            Require(Interlocked.Increment(ref active[target.Controller]) == 1, "Parallel writes on one controller");
            writes.Add(target);
            if (Interlocked.Increment(ref started) == 2) bothStarted.TrySetResult();
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            Interlocked.Decrement(ref active[target.Controller]);
            Interlocked.Increment(ref finished);
        }, (controller, names, _) =>
        {
            Require(Volatile.Read(ref finished) == axes.Length, "Feedback read before all resets completed");
            var attempt = Interlocked.Increment(ref reads[controller]);
            var expected = axes.Where(t => t.Controller == controller).Select(t => t.Axis);
            if (attempt == 1) Require(names.Order().SequenceEqual(expected.Order()), "Wrong controller readback axes");
            var result = new double[names.Count];
            if (controller == 0 && attempt == 1) result[^1] = -2;
            return Task.FromResult<IReadOnlyList<double>>(result);
        });
        await operation.Execute(axes.Append(First with { Axis = " gx_1 " }));
        Require(writes.Count == axes.Length && axes.All(writes.Contains), "Expected one reset per physical axis");
        Require(reads is [2, 1], "Recheck only the controller whose count was nonzero");
        Console.WriteLine("PASS MOF immediate reset, 8 axes, duplicate, parallel controllers, grouped read and retry");
    }

    private static async Task CheckFailures()
    {
        int writes = 0, reads = 0;
        double[] feedback = [0];
        bool rejectWrite = false;
        var operation = new CProcessMofZeroOperation((_, _) =>
        {
            writes++;
            if (rejectWrite) throw new InvalidOperationException("Simulated write rejection");
            return Task.CompletedTask;
        }, (_, _, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<double>>(feedback);
        }) { Timeout = TimeSpan.FromMilliseconds(300) };

        async Task Reject(params ST_MOF_ZERO_TARGET[] targets)
        {
            try { await operation.Execute(targets); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException) { return; }
            throw new InvalidOperationException("MOF reset accepted an invalid input or response");
        }

        await Reject();
        await Reject(First, Second with { Axis = "GX|2" });
        await Reject(First, Second with { Task = 0 });
        Require(writes == 0 && reads == 0, "Invalid plan caused I/O");
        rejectWrite = true;
        await Reject(First, Second);
        Require(writes == 1 && reads == 0, "Continued after a rejected command");
        rejectWrite = false;
        feedback = [double.NaN];
        await Reject(First);
        feedback = [];
        await Reject(First);
        feedback = [0, 0];
        await Reject(First);
        Require(writes == 4 && reads == 3, "Malformed readback must fail without another reset");
        feedback = [1];
        reads = 0;
        var pending = operation.Execute([First]);
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("Persistent nonzero count accepted");
        }
        catch (TimeoutException) when (pending.IsFaulted)
        {
            Require(writes == 5 && reads >= 2, "Unexpected reset or no readback retry");
        }
        Console.WriteLine("PASS MOF invalid plan, command failure, nonfinite/wrong count feedback and nonzero timeout");
    }

    private static async Task CheckStop()
    {
        using var stop = new CancellationTokenSource();
        int writes = 0, reads = 0;
        var operation = new CProcessMofZeroOperation((_, _) =>
        {
            writes++;
            stop.Cancel();
            return Task.CompletedTask;
        }, (_, _, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<double>>([0]);
        });
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                await operation.Execute([First, Second], stop.Token);
                throw new InvalidOperationException("STOP reported success");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Require(writes == 1 && reads == 0, "Reset or read continued after STOP");
        Console.WriteLine("PASS MOF STOP during reset and before the first command");
    }

    // No device is registered. Both command lanes are replaced with a deterministic transport.
    private sealed class FakeController() : CInterfaceManager(simulationMode: true)
    {
        public List<string> Commands { get; } = [];
        public string Ack = "OK:AUX_ZERO";
        public string Counts = "OK:AUX_GROUP:GX_1=0|ENC_3=0";
        public override Task<string> ExecuteFunction(EN_EQP_MODULE module, int number, string function,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(function);
            return Task.FromResult(Ack);
        }
        public override Task<string> ExecuteFunctionNoLog(EN_EQP_MODULE module, int number, string function,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(function);
            return Task.FromResult(Counts);
        }
    }

    private static async Task CheckStage()
    {
        var now = DateTimeOffset.UtcNow;
        var plans = Enumerable.Range(1, 3).Select(n =>
            new ST_HEAD_PROCESS_PLAN(n, 0, 0, n == 2 ? 0 : 1, 0, 0, 0, 0, 0, 0, 0, 0, [])).ToArray();
        var model = new ST_PROCESS_MODEL("P", "R", "G", "L", plans, new Dictionary<string, string>
            { ["H01_X_AXIS"] = "GX_1", ["H02_ENCODER_AXIS"] = "UNUSED", ["H03_ENCODER_AXIS"] = "ENC_3" }, now);
        var script = new ST_SCRIPT_BUILD_RESULT("", "", 2, now, plans.Select(h =>
            new ST_HEAD_SCRIPT_RESULT(h.HeadNo, 0, h.TaskNo, "", "", h.ShotCount, 0, now)).ToArray());
        var resolve = typeof(CStationProcess).GetMethod("ProcessMofTargets", BindingFlags.Static | BindingFlags.NonPublic)!;
        var targets = (ST_MOF_ZERO_TARGET[])resolve.Invoke(null, [model, script])!;
        Require(targets.Length == 2 && targets[1].Task == 3, "Nonparticipating head in reset plan");
        try
        {
            resolve.Invoke(null, [model, script with { HeadScripts = [script.HeadScripts[0] with { TaskNo = 2 }] }]);
            throw new InvalidOperationException("Controller / Task mismatch accepted");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }

        var device = new FakeController();
        using var plc = device.Melsec;
        var manager = new CAutomationManager(device);
        using var snapshots = manager.StatusSnapshots;
        var prepare = typeof(CStageRequestSequence).GetMethod("PrepareProcessTasks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var root = Directory.CreateTempSubdirectory("a3-mof-");
        try
        {
            var catalog = new CAlarmListFile(root.FullName);
            File.WriteAllText(catalog.FilePath,
                "CODE,GROUP,ID,LEVEL,CAUSE,SOLUTION,CIM_ADRESS\n1223,PROCESS,SEQ_PROCESS_PROCESS_MOF_ZERO_NG,HEAVY,MOF NG,Reset,\n");
            foreach (var mode in new[] { "ok", "ready", "ack", "swapped", "offline", "stop" })
            {
                device.Commands.Clear();
                device.Ack = mode == "ack" ? "OK:UNRELATED" : "OK:AUX_ZERO";
                device.Counts = mode == "swapped" ? "OK:AUX_GROUP:ENC_3=0|GX_1=0" : "OK:AUX_GROUP:GX_1=0|ENC_3=0";
                bool ready = false, ran = false;
                using var stop = new CancellationTokenSource();
                ST_STAGE_SIGNAL_SNAPSHOT Read() => new(mode != "offline" || device.Commands.Count == 0,
                    new[] { StgProcessAble, StgProcessStart, StgProcessComplete }.ToDictionary(k => k,
                        k => new ST_MELSEC_CACHED_VALUE(k, 0, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, 1, "")));
                var sequence = new CStageRequestSequence(Read, (_, _, _) => throw new InvalidOperationException("Unexpected output"),
                    new(), _ => { }, verifyProcessReady: _ =>
                    {
                        if (mode == "ready") throw new InvalidOperationException("Busy");
                        ready = true;
                        return Task.CompletedTask;
                    });
                typeof(CStageRequestSequence).GetField("_scenario", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(sequence, "PROCESS");
                async Task Zero(CancellationToken token)
                {
                    Require(ready, "Skipped Stage Ready");
                    await manager.ZeroProcessMofFeedback(targets, token);
                    if (mode == "stop") stop.Cancel();
                }
                Task Start(CancellationToken token) { ran = true; return Task.CompletedTask; }
                try
                {
                    await (Task)prepare.Invoke(sequence, [(Func<CancellationToken, Task>)Zero,
                        (Func<CancellationToken, Task>)Start, stop.Token])!;
                    Require(mode == "ok" && ran, "Unexpected Task RUN");
                    Require(device.Commands.SequenceEqual(new[] { "AUTOMATION1:FEEDBACK|ZERO_AUX|GX_1|1",
                        "AUTOMATION1:FEEDBACK|ZERO_AUX|ENC_3|3", "AUTOMATION1:FEEDBACK|READ_AUX_GROUP|GX_1|ENC_3" }),
                        "Expected two immediate writes followed by one direct controller read");
                }
                catch (OperationCanceledException) when (mode == "stop") { Require(!ran, "Task started after STOP"); }
                catch (CSequenceFailureException failure) when (mode != "ok" && mode != "stop")
                {
                    Require(!ran, "Task started after fault");
                    if (mode == "ready") { Require(device.Commands.Count == 0, "Reset before Stage ready"); continue; }
                    var alarms = new CAlarmManager();
                    alarms.InitializeDefinitions(catalog);
                    alarms.SetSequenceFailure(failure);
                    var alarm = alarms.CurAlarm.Single();
                    Require(alarm.Code == 1223 && alarm.Severity == EN_ALARM_LEVEL.Critical && alarm.Message.Contains(mode switch
                        { "offline" => "Stage", "ack" => "초기화 명령", _ => "0 확인" }), "Wrong diagnosis " + alarm.Message);
                }
            }
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS Process Stage Ready gate, task mapping, grouped wire data, 1223 detail and RUN inhibition");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
