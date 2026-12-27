using System.Reflection;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;

internal static class MonitorOpticTests
{
    private static readonly int[] Selected = [7, 0, 3];
    private static readonly ST_DEVICE_COMMAND_RESULT Ok = new(true, "OK");

    public static async Task Run()
    {
        foreach (var invalid in new int[][] { [], [-1, 2], [0, 8], [3, 0, 3], [0, 1, 2, 3, 4, 5, 6, 7, 8] })
        foreach (var stop in new[] { false, true })
        {
            var writes = 0;
            var result = await CMonitorHeadBatch.RunAsync(invalid, stop, _ => null,
                _ => { writes++; return Task.FromResult(Ok); });
            Require(!result.IsSuccess && writes == 0, "invalid selection reached a device");
        }

        await VerifyFrozenSelection();
        await VerifyFailures();
        await VerifySimulation();
        Console.WriteLine("PASS Monitor ATT/BET batch snapshot, preflight, stop/continue, SIM ABS/REL, MAG/DIV and combined move");
    }

    private static async Task VerifyFrozenSelection()
    {
        var selection = Selected.ToList();
        var trace = new List<string>();
        var reply = new TaskCompletionSource<ST_DEVICE_COMMAND_RESULT>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CMonitorHeadBatch.RunAsync(selection, false,
            n => { trace.Add($"V{n}"); return null; },
            n => { trace.Add($"S{n}"); return n == 0 ? reply.Task : Task.FromResult(Ok); });
        Require(!pending.IsCompleted && trace.SequenceEqual(["V0", "V3", "V7", "V0", "S0"]), "preflight before first send");
        // The user changes the next selection while H01 is awaiting its response.
        selection.Clear();
        selection.Add(5);
        reply.SetResult(Ok);
        var result = await pending;
        Require(result.IsSuccess && trace.Skip(5).SequenceEqual(["V3", "S3", "V7", "S7"]), "in-flight targets changed");
        var next = await CMonitorHeadBatch.RunAsync(selection, false, _ => null,
            n => { trace.Add($"S{n}"); return Task.FromResult(Ok); });
        Require(next.IsSuccess && trace.Count == 10 && trace[^1] == "S5", "next request must use only H06");
    }

    private static async Task VerifyFailures()
    {
        var sent = new List<int>();
        var result = await CMonitorHeadBatch.RunAsync(Selected, false,
            n => n == 3 && sent.Count > 0 ? "disconnected" : null,
            n => { sent.Add(n); return Task.FromResult(Ok); });
        Require(!result.IsSuccess && result.Message.Contains("H04") && sent.SequenceEqual([0]), "late rejection");

        foreach (var stop in new[] { false, true })
        foreach (var failure in new[] { "preflight", "reply", "exception" })
        {
            sent.Clear();
            result = await CMonitorHeadBatch.RunAsync(Selected, stop,
                n => n == 3 && failure == "preflight" ? "limit" : null,
                n =>
                {
                    sent.Add(n);
                    if (n != 3) return Task.FromResult(Ok);
                    return failure == "exception" ? Task.FromException<ST_DEVICE_COMMAND_RESULT>(new TimeoutException())
                        : Task.FromResult(new ST_DEVICE_COMMAND_RESULT(false, "NG"));
                });
            int[] expected = failure == "preflight" ? (stop ? [0, 7] : []) : (stop ? [0, 3, 7] : [0, 3]);
            Require(!result.IsSuccess && result.Message.Contains("H04") && sent.SequenceEqual(expected),
                $"retry or wrong continuation after {failure}, STOP={stop}");
        }
    }

    private sealed class SimOptions : CSettingFileBase
    {
        public override IReadOnlyList<ST_SYSTEM_PARAMETER> Load(EN_SETTING_TAB section, CancellationToken cancellationToken = default) =>
            Enumerable.Range(1, 8).Select(n => new ST_SYSTEM_PARAMETER(section, $"H{n:00}_USE", "ON", "", "", Key: $"H{n:00}_USE")).ToArray();
        public override void Save(EN_SETTING_TAB section, IReadOnlyList<ST_SYSTEM_PARAMETER> parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public override IReadOnlyList<ST_SETTING_HISTORY> LoadHistory(EN_SETTING_TAB section, CancellationToken cancellationToken = default) => [];
    }

    // Exercise the same parsing, per-device preflight and dispatch as Monitor without showing a confirmation dialog.
    private sealed class MotionFixture
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly Type Menu = typeof(CMenuMonitor);
        private static readonly Type TargetType = Menu.GetNestedType("OpticTargets", BindingFlags.NonPublic)!;
        private readonly CMenuMonitor _monitor;
        private readonly EN_EQP_MODULE _module;
        private readonly SortedSet<int> _selection;
        public readonly List<string> Requests = [];

        public MotionFixture(CInterfaceManager devices, EN_EQP_MODULE module)
        {
            _module = module;
            var tab = module == EN_EQP_MODULE.Bet ? "BET" : "ATTENUATOR";
            var settings = new CSettingManager(new SimOptions(), null!, devices);
            _monitor = new CMenuMonitor(devices, null!, null!, null!, null!, settings, null!,
                () => "test", () => tab, _ => { }, Requests.Add, () => { }, () => Task.CompletedTask, () => true);
            Menu.GetProperty(nameof(CMenuMonitor.SelectedTab))!.SetValue(_monitor, tab);
            Menu.GetField("_monitorMenuActive", Private)!.SetValue(_monitor, true);
            _monitor.MultiHead = true;
            _selection = (SortedSet<int>)Menu.GetField("_headTargets", Private)!.GetValue(_monitor)!;
            _selection.UnionWith(Selected);
        }

        public void Input(string name, string value) =>
            Menu.GetProperty(nameof(CMenuMonitor.OperationFields))!.SetValue(_monitor, new[] { new ST_MONITOR_PARAMETER_ROW(name, value, "") });

        public void Table(string mag, string div) =>
            Menu.GetProperty(nameof(CMenuMonitor.BetTableRows))!.SetValue(_monitor, new[] { new ST_MONITOR_BET_TABLE_ROW("3", "test", mag, div, "") });

        private async Task<object> Read(string key)
        {
            var task = (Task)Menu.GetMethod("ReadMotionRequest", Private)!.Invoke(_monitor, [key])!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        public async Task Reject(string key)
        {
            try { await Read(key); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException($"Expected rejection for {key}");
        }

        public async Task CancelBeforeSend(string key, CInterfaceManager? att = null)
        {
            var request = await Read(key);
            var targets = Activator.CreateInstance(TargetType, Private | BindingFlags.Public, null,
                [_monitor, _monitor.SelectedTab, _module, _selection.ToArray()], null)!;
            await (Task)TargetType.GetMethod("ReadSettings")!.Invoke(targets, null)!;
            var busy = Menu.GetProperty(nameof(CMenuMonitor.IsOpticCommandBusy))!;
            busy.SetValue(_monitor, true);
            Menu.GetMethod("BeginMotion", Private)!.Invoke(_monitor, [targets]);
            _monitor.MultiHead = false;
            var control = _module == EN_EQP_MODULE.Bet ? "CANCEL QUEUE" : "STOP";
            Require(_monitor.ExecuteOperationCommand.CanExecute(control), "STOP/cancel disconnected from approved selection");
            Task<ST_DEVICE_COMMAND_RESULT> Run() =>
                (Task<ST_DEVICE_COMMAND_RESULT>)Menu.GetMethod("RunMotion", Private)!.Invoke(_monitor, [targets, request])!;
            Requests.Clear();
            if (att != null)
            {
                var locks = (System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim>)
                    typeof(CInterfaceManager).GetField("_attenuatorMoveLocks", Private)!.GetValue(att)!;
                var gate = locks.GetOrAdd(0, _ => new SemaphoreSlim(1, 1));
                var start = att.GetCachedAttenuatorStatus(0).CurrentPosition;
                await gate.WaitAsync();
                Task<ST_DEVICE_COMMAND_RESULT> pending;
                try
                {
                    pending = Run();
                    Require(!pending.IsCompleted && Requests.Count == 1, "expected move waiting on H01");
                    await ((Task)Menu.GetMethod("StopCurrentMotion", Private)!.Invoke(_monitor, null)!).WaitAsync(TimeSpan.FromSeconds(3));
                }
                finally { gate.Release(); }
                Require(!(await pending).IsSuccess && att.GetCachedAttenuatorStatus(0).CurrentPosition == start,
                    "ATT move resumed after STOP");
            }
            else
            {
                await (Task)Menu.GetMethod("StopCurrentMotion", Private)!.Invoke(_monitor, null)!;
                Requests.Clear();
                var result = await Run();
                Require(!result.IsSuccess && result.Message.Contains("취소") && Requests.Count == 0, "motion sent after cancel");
            }
            Require(!_monitor.ExecuteOperationCommand.CanExecute(control), "duplicate STOP/cancel");
            await (Task)Menu.GetMethod("EndMotion", Private)!.Invoke(_monitor, null)!;
            busy.SetValue(_monitor, false);
            _monitor.MultiHead = true;
            _selection.UnionWith(Selected);
        }

        public async Task<ST_DEVICE_COMMAND_RESULT> Send(string key, bool editAfterApproval = false)
        {
            var request = await Read(key);
            var targets = Activator.CreateInstance(TargetType, Private | BindingFlags.Public, null,
                [_monitor, _monitor.SelectedTab, _module, _selection.ToArray()], null)!;
            bool SameSelection() => (bool)TargetType.GetProperty("StillSelected")!.GetValue(targets)!;
            Require(SameSelection(), "initial selection");
            await (Task)TargetType.GetMethod("ReadSettings")!.Invoke(targets, null)!;
            Requests.Clear();
            if (editAfterApproval)
            {
                // Edit the next request only. The approved request retains its original heads AND numeric input.
                _monitor.ToggleHeadTargetsCommand.Execute(null);
                Require(_selection.Count == 8 && !SameSelection(), "All did not change next selection");
                _monitor.OperationFields.Single().Value = "9";
            }
            var result = await (Task<ST_DEVICE_COMMAND_RESULT>)Menu.GetMethod("RunMotion", Private)!.Invoke(_monitor, [targets, request])!;
            if (editAfterApproval) Require(_selection.Count == 8, "old batch overwrote the next selection");
            return result;
        }
    }

    private static async Task VerifySimulation()
    {
        var devices = new CInterfaceManager(simulationMode: true);
        try
        {
            int[] all = Enumerable.Range(0, 8).ToArray();
            foreach (var module in new[] { EN_EQP_MODULE.Attenuator, EN_EQP_MODULE.Bet })
            foreach (var n in all)
            {
                devices.Register(new(EN_INTERFACE_TYPE.Serial, module, n, $"{module}_{n}", module.ToString(),
                    false, true, ["SIM_ONLY", "9600", "NONE", "8", "ONE", "", "NONE"]));
                Require(devices.IsSimul(module, n), "only SIM devices may be tested");
            }
            devices.ConfigureAttenuatorSoftwareLimits(() =>
            [
                new(EN_SETTING_TAB.Option, "Min", "0", "", "", Key: "ATTENUATOR_DEGREE_MIN_SW_LIMIT"),
                new(EN_SETTING_TAB.Option, "Max", "360", "", "", Key: "ATTENUATOR_DEGREE_MAX_SW_LIMIT")
            ]);
            var beforeAtt = all.Select(devices.GetCachedAttenuatorStatus).ToArray();
            var beforeBet = all.Select(devices.GetCachedBetStatus).ToArray();

            var att = new MotionFixture(devices, EN_EQP_MODULE.Attenuator);
            att.Input("I Gain", "1");
            await att.Reject("SETIGAIN");
            att.Input("Target Position", "35.25");
            await att.CancelBeforeSend("MOVEABS", devices);
            var result = await att.Send("MOVEABS");
            Require(result.IsSuccess, result.Message);
            foreach (var n in Selected)
                Require(devices.GetCachedAttenuatorStatus(n) is { CurrentPosition: 35.25, TargetPosition: 35.25 }, "ATT ABS");

            // H08 is last. If its REL would exceed 360, H01 and H04 must not move either.
            Require((await devices.ExecuteAttenuatorCommand(7, EN_ATTENUATOR_COMMAND.MoveAbs, 359)).IsSuccess, "ATT fixture");
            var beforeLimit = all.Select(devices.GetCachedAttenuatorStatus).ToArray();
            att.Input("Relative Move", "2");
            result = await att.Send("MOVEREL");
            Require(!result.IsSuccess && result.Message.Contains("H08") && att.Requests.Count == 0 &&
                beforeLimit.SequenceEqual(all.Select(devices.GetCachedAttenuatorStatus)), "last target must block the whole ATT batch");

            att.Input("Relative Move", "-1.25");
            result = await att.Send("MOVEREL", editAfterApproval: true);
            Require(result.IsSuccess && att.Requests.Count == 3, result.Message);
            foreach (var n in Selected)
            {
                var status = devices.GetCachedAttenuatorStatus(n);
                double expected = n == 7 ? 357.75 : 34;
                Require(status.CurrentPosition == expected && status.TargetPosition == expected, $"H{n + 1:00} REL once");
            }

            void VerifyBet(double mag, double? div)
            {
                foreach (var n in Selected)
                {
                    var status = devices.GetCachedBetStatus(n);
                    var targetDiv = div ?? beforeBet[n].CurrentDivergence;
                    Require(status.CurrentMagnification == mag && status.TargetMagnification == mag &&
                        status.CurrentDivergence == targetDiv && status.TargetDivergence == targetDiv, $"H{n + 1:00} BET MAG/DIV");
                }
            }
            var bet = new MotionFixture(devices, EN_EQP_MODULE.Bet);
            foreach (var invalid in new[] { "", "-1", "4501", "1.5", "bad" })
            {
                bet.Input("Target MAG POS", invalid);
                await bet.Reject("MOVEMAG");
                bet.Input("Target DIV POS", invalid);
                await bet.Reject("MOVEDIV");
            }
            bet.Table("3410", "1234");
            await bet.Reject("MOVETABLE3"); // stale DIV differs from the in-memory table
            bet.Input("Target MAG POS", "2351");
            await bet.CancelBeforeSend("MOVEMAG");
            result = await bet.Send("MOVEMAG");
            Require(result.IsSuccess, result.Message);
            VerifyBet(2351, null);
            bet.Input("Target DIV POS", "1118");
            result = await bet.Send("MOVEDIV");
            Require(result.IsSuccess, result.Message);
            VerifyBet(2351, 1118);
            bet.Table("3410", "1706");
            result = await bet.Send("MOVETABLE3");
            Require(result.IsSuccess, result.Message);
            VerifyBet(3410, 1706);

            foreach (var n in all.Except(Selected))
                Require(devices.GetCachedAttenuatorStatus(n) == beforeAtt[n] && devices.GetCachedBetStatus(n) == beforeBet[n],
                    $"unselected H{n + 1:00} changed");
        }
        finally { await devices.Destroy(); }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Monitor ATT/BET " + message);
    }
}
