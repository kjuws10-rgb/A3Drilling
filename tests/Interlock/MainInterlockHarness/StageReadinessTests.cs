using System.IO;
using System.Reflection;
using System.Text;
using Drilling.Common.Alarm;
using Drilling.Common.Automation;
using Drilling.Common.Interface;
using Drilling.Common.Station;
using Drilling.File.JHMI;

internal static class StageReadinessTests
{
    private sealed class Fake(CInterfaceManager device) : CAutomationManager(device)
    {
        public string Mode = "running";
        public string? H05Response;
        public int Samples;
        public override Task<string> ReadTaskStatus(int taskIndex, int number, CancellationToken cancellationToken)
        {
            if (number == 1 && taskIndex == 1 && H05Response is { } response)
                return Task.FromResult(response);
            var state = Mode switch
            {
                "stop" => "Idle",
                "ready" => "ProgramReady",
                "error" => "Error",
                "standard" => "ProgramRunning",
                "paused" => "QueuePaused",
                _ => "QueueRunning"
            };
            return Task.FromResult($"OK:TASK:{taskIndex}:{state}:script:");
        }
        public override Task<ST_MOF_READINESS> ReadMofReadiness(int task, int controller, CancellationToken token)
        {
            Samples++;
            return Task.FromResult(new ST_MOF_READINESS(controller == 1 && task == 4 &&
                (Mode == "stale" || Samples == 8) ? 22 : 23));
        }
        public override Task<string> StopTask(int taskIndex, int number, CancellationToken cancellationToken) =>
            Task.FromResult($"OK:TASK:{taskIndex}:Stopped::");
    }

    public static async Task Run()
    {
        const string source = "// Task=4\n// MOF Ready: GlobalInteger[3], RunId=23\n$iglobal[3] = 0\n$iglobal[3] = 23\n";
        CBufferedCommandFeed.ValidateStageHeader(Encoding.UTF8.GetBytes(source), 4, 23);
        foreach (var bad in new[] { source.Replace("Task=4", "Task=3"), source.Replace("[3]", "[4]"),
            source.Replace("= 23", "= 22"), source.Replace("Id=23", "Id=22"), "" })
        {
            try { CBufferedCommandFeed.ValidateStageHeader(Encoding.UTF8.GetBytes(bad), 4, 23); throw new Exception("Invalid upload accepted"); }
            catch (InvalidDataException) { }
        }

        var root = Directory.CreateTempSubdirectory("a3-ready-");
        try
        {
            var device = new CInterfaceManager(simulationMode: true);
            var manager = new Fake(device);
            using var snapshots = manager.StatusSnapshots;
            var station = new CStationProcess(device, null!, null!, null!, null!, manager, dataDirectory: root.FullName);
            var heads = Enumerable.Range(0, 8).Select(i => new ST_HEAD_SCRIPT_RESULT(i + 1, i / 4, i % 4 + 1,
                $"H{i + 1}", "", 58890, 117780, DateTimeOffset.UtcNow)).ToArray();
            var available = typeof(CStationProcess).GetMethod("RequireStageTasksAvailable", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Task CheckBeforeRun() => (Task)available.Invoke(station, [heads, CancellationToken.None])!;
            manager.Mode = "stop";
            foreach (var state in new[] { "Idle", "ProgramReady", "ProgramComplete" })
            {
                manager.H05Response = $"OK:TASK:1:{state}:script:";
                await CheckBeforeRun();
            }
            foreach (var response in new[]
            {
                "OK:TASK:1:ProgramRunning:script:", "OK:TASK:1:ProgramPaused:script:", "OK:TASK:1:ProgramFeedhold:script:",
                "OK:TASK:1:QueueRunning:script:", "OK:TASK:1:QueuePaused:script:", "OK:TASK:1:Error:script:",
                "OK:TASK:1:Inactive::", "OK:TASK:1:Unavailable::", "OK:TASK:2:ProgramReady:script:",
                "OK:TASK:1:ProgramReady:script:Axis fault"
            })
            {
                manager.H05Response = response;
                try { await CheckBeforeRun(); throw new Exception($"H05 A1/T1 accepted before RUN: {response}"); }
                catch (InvalidOperationException e) when (e.Message.Contains("H05")) { }
            }
            manager.H05Response = null;
            manager.Mode = "running";
            var method = typeof(CStationProcess).GetMethod("VerifyStageReadiness", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Task Check(CancellationToken token = default) =>
                (Task)method.Invoke(station, [heads, 23L, manager.Mode != "standard", token])!;
            await Check();
            if (manager.Samples != 16) throw new Exception("Mismatched run ID was accepted");
            manager.Mode = "standard";
            await Check();
            // All readiness slots now match. A loaded H05 program must still prevent START.
            manager.H05Response = "OK:TASK:1:ProgramReady:script:";
            foreach (var mode in new[] { "standard", "running" })
            {
                manager.Mode = mode;
                using var deadline = new CancellationTokenSource(200);
                try { await Check(deadline.Token); throw new Exception($"H05 ProgramReady accepted after RUN ({mode})"); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            }
            manager.H05Response = null;
            Console.WriteLine("PASS H05 A1/T1 pre-RUN states, task identity, fault field and ProgramReady blocking START in both modes");
            manager.Mode = "paused";
            using var cancel = new CancellationTokenSource(200);
            try { await Check(cancel.Token); throw new Exception("Paused Task accepted"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            manager.Mode = "error";
            try { await Check(); throw new Exception("Task error accepted"); }
            catch (InvalidOperationException e) when (e.Message.Contains("H01")) { }
            manager.Mode = "stop";
            await manager.StopStagePreparedTask(4, 1, CancellationToken.None);
            manager.Mode = "ready";
            await manager.StopStagePreparedTask(4, 1, CancellationToken.None);
            Console.WriteLine("PASS header, slot, stale/run ID recovery, standard RUN, paused STOP, Task fault and direct STOP readback");

            var list = new CAlarmListFile(root.FullName);
            File.WriteAllText(list.FilePath, "CODE,GROUP,ID,LEVEL,CAUSE,SOLUTION,CIM_ADRESS\n" +
                "1224,PROCESS,SEQ_PROCESS_PROCESS_TASK_RUN_NG,HEAVY,RUN NG,Reset,\n" +
                "1229,PROCESS,SEQ_PROCESS_PROCESS_SIGNALS_CLEAR_NG,HEAVY,Clear NG,Reset,\n");
            var alarms = new CAlarmManager();
            alarms.InitializeDefinitions(list);
            manager.Mode = "stale";
            try { await Check(); throw new Exception("Old execution accepted"); }
            catch (TimeoutException error)
            {
                alarms.SetSequenceFailure(CSequenceFailureException.Action(CSequenceActionIds.ProcessTaskRun, error));
            }
            alarms.SetSequenceFailure(CSequenceFailureException.Action(CSequenceActionIds.ProcessSignalsClear,
                new AggregateException(new TimeoutException("A1/T4 queue termination"))));
            var run = alarms.CurAlarm.Single(a => a.Code == 1224);
            var stop = alarms.CurAlarm.Single(a => a.Code == 1229);
            if (!run.Message.Contains("15초") || !run.Message.Contains("H08 A1/T4") || !stop.Message.Contains("A1/T4 queue"))
                throw new Exception($"Wrong alarms {run.Message}, {stop.Message}");
            Console.WriteLine("PASS 15 s stale H08/A1/T4 blocks RUN readiness, 1224 and 1229 identify failing Task and phase");
        }
        finally { root.Delete(recursive: true); }
    }
}
