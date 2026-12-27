using System.Reflection;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;

internal static class OpticPollingTests
{
    public static async Task Run()
    {
        // No devices registered. Dispatch the callbacks synchronously to reproduce a late poll.
        var devices = new CInterfaceManager(simulationMode: true);
        try
        {
            var type = typeof(CMenuMonitor).Assembly.GetType("Drilling.UI.Menu.Menus.CMonitorStatusPollingService", true)!;
            var service = Activator.CreateInstance(type, devices, null)!;
            var update = type.GetMethod("UpdateContext")!;
            var read = type.GetMethod("GetSnapshot")!;
            var status = read.ReturnType.GetProperty("DeviceStatus")!;
            ST_DEVICE_STATUS Current() => (ST_DEVICE_STATUS)status.GetValue(read.Invoke(service, null))!;

            foreach (var tab in new[] { "ATTENUATOR", "BET" })
            {
                bool att = tab == "ATTENUATOR";
                var poll = type.GetMethod(att ? "PollAttenuator" : "PollBet", BindingFlags.Instance | BindingFlags.NonPublic)!;
                void Select(int index) => update.Invoke(service, [tab, 3, att ? index : 6, att ? 5 : index, "ALL"]);
                void Complete(int index) => poll.Invoke(service, [index, CancellationToken.None]);
                void Check(bool waiting, string step)
                {
                    var sample = Current();
                    bool pending = att ? sample.Attenuator.CommandState == "LOADING" : sample.Bet.LastCommand == "LOADING";
                    bool unknown = att
                        ? !sample.Attenuator.CommOk && double.IsNaN(sample.Attenuator.CurrentPosition)
                        : !sample.Bet.CommOk && double.IsNaN(sample.Bet.CurrentMagnification) && double.IsNaN(sample.Bet.CurrentDivergence);
                    if (waiting != pending || (waiting && !unknown))
                        throw new InvalidOperationException($"{tab} head polling failed at {step}");
                }

                Select(0);
                Check(true, "before first sample");
                Complete(0);
                Check(false, "H01 sample");
                Select(7);
                Check(true, "H01 to H08");
                Complete(0);
                Check(true, "late H01 callback");
                Complete(7);
                Check(false, "H08 sample");
                Select(0);
                Check(true, "H08 to H01");
            }
            Console.WriteLine("PASS Monitor ATT/BET selection ignores previous-head and late samples");
        }
        finally { await devices.Destroy(); }
    }
}
