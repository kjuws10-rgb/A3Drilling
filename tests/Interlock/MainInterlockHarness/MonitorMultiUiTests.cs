using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;

internal static class MonitorMultiUiTests
{
    private sealed class Options : CSettingFileBase
    {
        public override IReadOnlyList<ST_SYSTEM_PARAMETER> Load(EN_SETTING_TAB section, CancellationToken cancellationToken = default) =>
            Enumerable.Range(1, 8).Select(n => new ST_SYSTEM_PARAMETER(section, $"H{n:00}_USE", "ON", "", "", Key: $"H{n:00}_USE")).ToArray();
        public override void Save(EN_SETTING_TAB section, IReadOnlyList<ST_SYSTEM_PARAMETER> parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public override IReadOnlyList<ST_SETTING_HISTORY> LoadHistory(EN_SETTING_TAB section, CancellationToken cancellationToken = default) => [];
    }

    // Exercise the actual selector template, including its bindings, without launching the machine UI.
    public static void Run(string appRoot)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var template = LoadTemplate(appRoot);
                foreach (var (tab, module) in new[]
                {
                    ("LASER", EN_EQP_MODULE.TalonLaser), ("ATTENUATOR", EN_EQP_MODULE.Attenuator), ("BET", EN_EQP_MODULE.Bet)
                })
                    CheckTab(template, tab, module);
            }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(25))) throw new TimeoutException("Monitor multi-select STA timed out.");
        if (error != null) throw new InvalidOperationException("Monitor selector WPF test failed", error);
        Console.WriteLine("PASS Monitor LASER/ATT/BET WPF selection, All/Clear and busy-state bindings");
    }

    private static DataTemplate LoadTemplate(string root)
    {
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        const string key = "MonitorHeadSelectionTemplate";
        var source = XDocument.Load(Path.Combine(root, "Drilling.UI", "Views", "CMonitorView.xaml"));
        var selector = source.Descendants(p + "DataTemplate").Single(e => (string?)e.Attribute(x + "Key") == key);
        var resources = new XElement(p + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", x),
            new XElement(p + "BooleanToVisibilityConverter", new XAttribute(x + "Key", "BooleanToVisibilityConverter")),
            new XElement(selector));
        return (DataTemplate)((ResourceDictionary)XamlReader.Parse(resources.ToString()))[key];
    }

    private static void CheckTab(DataTemplate template, string tab, EN_EQP_MODULE module)
    {
        var devices = new CInterfaceManager(simulationMode: true);
        try
        {
            for (int n = 0; n < 8; n++)
            {
                devices.Register(new(EN_INTERFACE_TYPE.Serial, module, n, $"SIM_{n}", tab,
                    false, true, ["SIM_ONLY", "115200", "NONE", "8", "ONE", "", "NONE"]));
                Check(devices.IsSimul(module, n), "expected simulation only");
            }
            var settings = new CSettingManager(new Options(), null!, devices);
            var monitor = new CMenuMonitor(devices, null!, null!, null!, null!, settings, null!,
                () => "test", () => tab, _ => { }, _ => { }, () => { }, () => Task.CompletedTask, () => true);
            typeof(CMenuMonitor).GetProperty(nameof(monitor.SelectedTab))!.SetValue(monitor, tab);
            var busy = typeof(CMenuMonitor).GetProperty(nameof(monitor.IsOpticCommandBusy))!;
            foreach (bool running in new[] { false, true })
            {
                busy.SetValue(monitor, running);
                var panel = (FrameworkElement)template.LoadContent();
                panel.DataContext = monitor;
                Flush();
                var multi = Tree(panel).OfType<CheckBox>().Single();
                var all = Tree(panel).OfType<Button>().Single();
                var summary = Tree(panel).OfType<TextBlock>().Single(t =>
                    t.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path == nameof(monitor.HeadTargetSummary));

                void Verify(bool enabled, int count)
                {
                    Check(multi.IsEnabled && all.IsEnabled && Visible(multi) && Visible(all), $"disabled or hidden selector, busy={running}");
                    Check(multi.IsChecked == enabled && monitor.MultiHead == enabled, "Multi binding");
                    Check(ReferenceEquals(all.Command, monitor.ToggleHeadTargetsCommand) && monitor.ToggleHeadTargetsCommand.CanExecute(null), "All command");
                    Check(all.Content?.ToString() == (count == 8 ? "Clear" : "All"), "All/Clear binding");
                    Check(summary.Text == monitor.HeadTargetSummary, "summary not updated");
                    if (enabled)
                    {
                        Check(monitor.HeadSelectRows.Count(r => r.IsSelected) == count, "selected row count");
                        if (count == 8) Check(summary.Text.Contains("8대"), "all eight heads missing in summary");
                    }
                }

                Verify(false, 0);
                Check(!monitor.ExecuteOperationCommand.CanExecute("CANCEL QUEUE"), "no BET queue is active");
                Click(multi);
                Verify(true, 0);
                Check(!monitor.ExecuteOperationCommand.CanExecute("HOME"), "empty selection must not execute");
                if (running)
                {
                    monitor.SelectHeadDeviceCommand.Execute(monitor.HeadSelectRows[3]);
                    Flush();
                    Verify(true, 1);
                    Check(!monitor.ExecuteOperationCommand.CanExecute("HOME"), "concurrent writes blocked");
                }
                Click(all);
                Verify(true, 8);
                Click(all);
                Verify(true, 0);
                Click(multi);
                Verify(false, 0);
                Click(all);
                Verify(true, 8);
                Click(multi);
                Verify(false, 0);
                panel.DataContext = null;
            }
        }
        finally { devices.Destroy().GetAwaiter().GetResult(); }

        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException($"{tab} · {message}");
        }
    }

    private static void Click(ButtonBase button)
    {
        // OnClick performs the actual WPF toggle / command dispatch. Raising Click alone does not.
        typeof(ButtonBase).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(button, null);
        Flush();
    }

    private static void Flush() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));

    private static bool Visible(FrameworkElement element)
    {
        // No presentation source is attached, so IsVisible itself would always be false.
        for (FrameworkElement? e = element; e != null; e = e.Parent as FrameworkElement)
            if (e.Visibility != Visibility.Visible) return false;
        return true;
    }

    private static IEnumerable<FrameworkElement> Tree(FrameworkElement root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<FrameworkElement>())
            foreach (var node in Tree(child)) yield return node;
    }
}
