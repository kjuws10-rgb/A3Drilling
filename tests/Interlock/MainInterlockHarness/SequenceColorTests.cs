using System.ComponentModel;
using System.Windows.Media;
using Drilling.Common.Interface;
using Drilling.Common.Station;
using Drilling.UI.Menu.Menus;

internal static class SequenceColorTests
{
    private static readonly Color Yellow = Color.FromRgb(0xFF, 0xD9, 0x66);
    private static readonly Color Green = Color.FromRgb(0x2E, 0x8B, 0x57);
    private static readonly Color Red = Color.FromRgb(0xE6, 0x21, 0x21);

    public static void Run()
    {
        const string ready = CStageRequestSequence.StgAble;
        const string distortion = CStageRequestSequence.StgDistortionAble;
        const string busy = "STAGE_MCC_BUSY_FLAGS";
        const string prepare = CSequenceActionIds.PrepareData;
        ST_MELSEC_MAP_DATA[] map =
        [
            new(ready, true, "IF_DOREADY", ready, 0, "WC102", EN_MELSEC_DATA_TYPE.DWord,
                EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 0.0001, 10000, 2, 100, ""),
            new(distortion, true, "DISTORTION", distortion, 0, "WC0DB", EN_MELSEC_DATA_TYPE.DWord,
                EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 0.0001, 10000, 2, 100, ""),
            new(busy, true, "IF_ALIGN", busy, 0, "WFAB3", EN_MELSEC_DATA_TYPE.Word,
                EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 1, 1, 1, 100, "")
        ];
        var status = new CMainSequenceStatus();
        var values = new Dictionary<string, ST_MELSEC_CACHED_VALUE>();
        var connections = new Dictionary<int, EN_COMM_STATE> { [0] = EN_COMM_STATE.Online };
        var actions = new Dictionary<string, ST_SEQUENCE_ACTION_STATUS>();
        long cycle = 0;
        void Refresh() => status.Refresh(values, map, connections, actions);
        void Sample(string id, object? value, EN_MELSEC_CACHE_STATE state = EN_MELSEC_CACHE_STATE.Valid)
        {
            // The DWORD snapshot has already been scaled by the driver. The busy WORD is raw.
            values[id] = new(id, value, state, DateTimeOffset.UtcNow, ++cycle, "");
            Refresh();
        }

        CMainSequenceCard Card(string id)
        {
            var card = status.Cards.Single(item => item.Id == id);
            Require(status.FlowRows.Any(row => row.Stage == card || row.Process == card), $"{id} missing from displayed rows");
            return card;
        }

        Refresh();
        var signal = Card(ready);
        var action = Card(prepare);
        var readyTab = status.Tabs.Single(tab => tab.Key == "DO_READY");
        var alignTab = status.Tabs.Single(tab => tab.Key == "DO_ALIGN");
        var signalEvents = Watch(signal);
        var actionEvents = Watch(action);
        var tabEvents = Watch(readyTab);
        var statusEvents = Watch(status);

        Check(signal, "WAIT DATA", Yellow);
        Check(action, "WAIT", Yellow);
        Sample(ready, 1d);
        Check(signal, "ON", Green);
        Expect(signalEvents, "State", "StateBrush", "TextBrush");
        signalEvents.Clear();
        Refresh();
        Sample(ready, 1d);
        Require(signalEvents.Count == 0, "identical ON sample raised duplicate notifications");
        Sample(ready, 1d, EN_MELSEC_CACHE_STATE.Pending);
        Check(signal, "WAIT DATA", Yellow);
        Sample(ready, 1d, EN_MELSEC_CACHE_STATE.Stale);
        Check(signal, "STALE", Red);
        Sample(ready, 1d, EN_MELSEC_CACHE_STATE.Error);
        Check(signal, "ERROR", Red);
        Sample(ready, 1d, EN_MELSEC_CACHE_STATE.Offline);
        Check(signal, "OFFLINE", Red);
        connections[0] = EN_COMM_STATE.Offline;
        Sample(ready, 1d);
        Check(signal, "OFFLINE", Red);
        connections[0] = EN_COMM_STATE.Online;
        Refresh();
        Check(signal, "ON", Green);
        foreach (object? invalid in new object?[] { null, "invalid", double.NaN, double.PositiveInfinity, 2d, 10000d })
        {
            Sample(ready, invalid);
            Check(signal, "ERROR", Red);
            Sample(ready, 1d);
            Check(signal, "ON", Green);
        }

        for (var i = 0; i < 100; i++)
        {
            signalEvents.Clear();
            Sample(ready, i % 2);
            Check(signal, i % 2 == 0 ? "OFF" : "ON", i % 2 == 0 ? Yellow : Green);
            Expect(signalEvents, "State", "StateBrush", "TextBrush");
            Require(signalEvents.Count(name => name == "StateBrush") == 1, "duplicate color update");
        }

        actions[prepare] = new(prepare, EN_SEQUENCE_ACTION_STATE.Running);
        Refresh();
        Check(action, "RUNNING", Green);
        Expect(actionEvents, "IsBlinking", "StateBrush");
        Expect(tabEvents, "IsBlinking", "BackgroundBrush");
        Require(readyTab.IsBlinking && ((SolidColorBrush)readyTab.BackgroundBrush).Color == Green, "running tab");
        actionEvents.Clear();
        tabEvents.Clear();
        Refresh();
        Require(actionEvents.Count == 0 && tabEvents.Count == 0, "unchanged action restarted blinking");
        actions[prepare] = new(prepare, EN_SEQUENCE_ACTION_STATE.Error);
        Refresh();
        Check(action, "ERROR", Red);
        Require(!readyTab.IsBlinking, "failed action left tab blinking");
        actions.Clear();
        Refresh();
        Check(action, "WAIT", Yellow);

        Sample(distortion, 1d);
        status.SelectScenarioCommand.Execute("DISTORTION");
        Expect(statusEvents, "Cards", "FlowRows");
        Require(!readyTab.IsSelected && status.Tabs.Single(t => t.IsSelected).Key == "DISTORTION", "tab selection");
        var distortionSignal = Card(distortion);
        Check(distortionSignal, "ON", Green);
        Sample(distortion, 0d);
        Check(distortionSignal, "OFF", Yellow);
        Sample(ready, 0d);
        Sample(busy, 3);
        Require(alignTab.IsBlinking, "hidden Align tab missed busy bit");
        status.SelectScenarioCommand.Execute("DO_ALIGN");
        var align = Card(busy);
        Check(align, "RUNNING", Green);
        Sample(busy, 1);
        Check(align, "OFF", Yellow);
        Require(!alignTab.IsBlinking, "unrelated busy bit kept Align running");
        status.SelectScenarioCommand.Execute("DO_READY");
        var restored = Card(ready);
        Check(restored, "OFF", Yellow);
        Sample(ready, 1d);
        Check(restored, "ON", Green);
        VerifyBindings(ready, map[0]);
        Console.WriteLine("PASS Main and Monitor WPF color bindings, 100 toggles, tab changes, loss and recovery");
    }

    // Bind real WPF targets without launching the equipment application or opening a window.
    private static void VerifyBindings(string id, ST_MELSEC_MAP_DATA entry)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var status = new CMainSequenceStatus();
                var card = status.Cards.Single(item => item.Id == id);
                var row = new ST_MONITOR_MELSEC_ROW(id, "IF_DOREADY", id, "0", "WC102",
                    EN_MELSEC_DATA_TYPE.DWord, "IN", "RW", "0.0001", "10000", "2", "100", "-", "pending input", "WAIT", "");
                var apply = typeof(ST_MONITOR_MELSEC_ROW)
                    .GetMethod("ApplySample", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .CreateDelegate<Action<ST_MELSEC_CACHED_VALUE?, bool>>(row);
                var box = new System.Windows.Controls.Border();
                var monitor = new System.Windows.Controls.Border();
                box.SetBinding(System.Windows.Controls.Border.BackgroundProperty,
                    new System.Windows.Data.Binding(nameof(card.StateBrush)) { Source = card });
                monitor.SetBinding(System.Windows.Controls.Border.BackgroundProperty,
                    new System.Windows.Data.Binding(nameof(row.ValueBrush)) { Source = row });
                var connections = new Dictionary<int, EN_COMM_STATE> { [0] = EN_COMM_STATE.Online };
                var map = new[] { entry };
                long cycle = 0;
                int changes = 0;
                row.ValueBrushChanged += (_, _) => changes++;
                void Push(double value, EN_MELSEC_CACHE_STATE state = EN_MELSEC_CACHE_STATE.Valid)
                {
                    var sample = new ST_MELSEC_CACHED_VALUE(id, value, state, DateTimeOffset.UtcNow, ++cycle, "");
                    status.Refresh(new Dictionary<string, ST_MELSEC_CACHED_VALUE> { [id] = sample }, map, connections,
                        new Dictionary<string, ST_SEQUENCE_ACTION_STATUS>());
                    apply(sample, false);
                    Require(box.Background == card.StateBrush && monitor.Background == row.ValueBrush,
                        $"WPF retained the previous brush for {state} {value}");
                }
                Push(1);
                var on = monitor.Background;
                Push(1);
                Require(changes == 1, "duplicate monitor update");
                Push(0);
                var off = monitor.Background;
                Require(on != off, "monitor ON and OFF identical");
                Push(0, EN_MELSEC_CACHE_STATE.Stale);
                var failed = monitor.Background;
                Require(failed != on && failed != off, "stale monitor data retained a normal color");
                Push(0);
                Require(monitor.Background == off, "stale to same OFF");
                Push(1, EN_MELSEC_CACHE_STATE.Offline);
                Require(monitor.Background == failed, "monitor disconnect");
                Push(1);
                Require(monitor.Background == on && row.WriteValue == "pending input", "reconnect or lost operator input");
                Push(1.000000001);
                Require(monitor.Background == failed && row.ReadValue == "1", "rounded invalid feedback looked ON");
                Push(1);
                Require(monitor.Background == on, "recovery with identical formatted text");

                var optic = new ST_MONITOR_MELSEC_ROW("OPTIC_EQ_RUN_ABLE", "OPTIC", "EQ RUN ABLE", "0", "W400A",
                    EN_MELSEC_DATA_TYPE.DWord, "IN", "R", "1", "1", "2", "200", "-", "", "WAIT", "");
                var update = typeof(ST_MONITOR_MELSEC_ROW)
                    .GetMethod("ApplySample", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .CreateDelegate<Action<ST_MELSEC_CACHED_VALUE?, bool>>(optic);
                monitor.SetBinding(System.Windows.Controls.Border.BackgroundProperty,
                    new System.Windows.Data.Binding(nameof(optic.ValueBrush)) { Source = optic });
                foreach (var raw in new[] { 101, 0, 1, 101 })
                {
                    update(new(optic.Id, raw, EN_MELSEC_CACHE_STATE.Valid, DateTimeOffset.UtcNow, ++cycle, ""), false);
                    Require(monitor.Background == (raw == 101 ? on : failed) && optic.State == "OK", $"W400A raw={raw}");
                }
            }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Require(thread.Join(TimeSpan.FromSeconds(15)), "timed out binding status cards");
        if (error is not null) throw new InvalidOperationException("Color binding failure", error);
    }

    private static List<string> Watch(INotifyPropertyChanged source)
    {
        var names = new List<string>();
        source.PropertyChanged += (_, args) => names.Add(args.PropertyName ?? "");
        return names;
    }

    private static void Expect(List<string> events, params string[] names)
    {
        foreach (var name in names)
            Require(events.Contains(name), $"missing PropertyChanged for {name}");
    }

    private static void Check(CMainSequenceCard card, string state, Color color)
    {
        Require(card.State == state, $"{card.Id}: expected {state}, got {card.State}");
        Require(card.StateBrush is SolidColorBrush brush && brush.Color == color, $"{card.Id}: {state} color");
        Require(card.IsBlinking == (state == "RUNNING"), $"{card.Id}: {state} blink");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Sequence colors: {message}");
    }
}
