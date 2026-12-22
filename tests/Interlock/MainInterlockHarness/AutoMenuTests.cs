using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Managers;
using Drilling.UI;
using Drilling.UI.Menu.Menus;

// Test the shell's real menu state and navigation guards without starting
// WPF, creating any device managers or opening the operator dialogs.
internal static class AutoMenuTests
{
    public static void Run()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(CRootView);
        var root = (CRootView)RuntimeHelpers.GetUninitializedObject(type);
        void Set(string name, object value) => type.GetField(name, fields)!.SetValue(root, value);
        var apply = type.GetMethod("ApplyMenuAccessForOperationMode", fields)!.CreateDelegate<Action>(root);
        var allowed = type.GetMethod("CanAccessMenu", fields)!.CreateDelegate<Func<EN_MENU, bool>>(root);
        var setScreen = type.GetProperty(nameof(CRootView.CurrentScreen))!.GetSetMethod(true)!
            .CreateDelegate<Action<CScreenViewModel>>(root);
        var menuIds = (IReadOnlyList<EN_MENU>)type.GetField("OperatorMenus", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var items = menuIds.Select(id => new CMenuItem(id, id.ToString())).ToArray();
        var modeChanges = 0;
        var autoNavigation = System.ComponentModel.TypeDescriptor.GetProperties(root)[nameof(CRootView.IsAutoNavigation)]!;
        autoNavigation.AddValueChanged(root, (_, _) => modeChanges++);
        Set("<Menus>k__BackingField", new ObservableCollection<CMenuItem>(items));
        Set("_menus", new Dictionary<EN_MENU, CMenuBase>());
        Set("_pmLockStatus", new ST_PM_LOCK_STATUS(false, null));
        Set("_operationMode", EN_SYSTEM_MODE.Manual);
        apply();
        Require(!root.IsAutoNavigation && items.Length == 8 && root.Menus.SequenceEqual(items) &&
            items.All(x => x.IsEnabled), "initial MANUAL menu");

        foreach (var selected in items.Where(x => x.Menu is EN_MENU.Main or EN_MENU.Alarm))
        {
            Set("_selectedMenu", selected);
            Set("_navigationSelectedMenu", selected);
            Set("_operationMode", EN_SYSTEM_MODE.Auto);
            apply();
            apply(); // A periodic status update must not duplicate or drop entries.
            Require(root.IsAutoNavigation && root.Menus.SequenceEqual(items), "AUTO retains all eight menu slots");
            Require(root.Menus.Where(x => x.IsEnabled).Select(x => x.Menu).SequenceEqual([EN_MENU.Main, EN_MENU.Alarm]),
                "AUTO only enables MAIN and ALARM");
            Require(root.NavigationSelectedMenu == selected && selected.IsEnabled, "AUTO selection");
            foreach (var id in Enum.GetValues<EN_MENU>())
                Require(allowed(id) == (id is EN_MENU.Main or EN_MENU.Alarm), $"AUTO permission {id}");

            var screen = new CScreenViewModel(selected.Menu, selected.Name, "", [], []);
            setScreen(screen);
            Require(ReferenceEquals(root.CurrentScreen, screen), "allowed AUTO screen");
            foreach (var blocked in items.Where(x => x.Menu is not (EN_MENU.Main or EN_MENU.Alarm)))
            {
                Require(!blocked.IsEnabled, $"AUTO disabled {blocked.Menu}");
                root.SelectedMenu = blocked;
                root.NavigationSelectedMenu = blocked;
                setScreen(new CScreenViewModel(blocked.Menu, blocked.Name, "", [], []));
                Require(root.SelectedMenu == selected && root.NavigationSelectedMenu == selected &&
                    ReferenceEquals(root.CurrentScreen, screen), $"direct selection or delayed build {blocked.Menu}");
            }
            Set("_operationMode", EN_SYSTEM_MODE.Manual);
            apply();
            Require(!root.IsAutoNavigation && root.Menus.SequenceEqual(items) && items.All(x => x.IsEnabled), "restore MANUAL identities and order");
        }

        Set("_pmLockStatus", new ST_PM_LOCK_STATUS(true, DateTimeOffset.UtcNow));
        apply();
        Require(root.Menus.SequenceEqual(items) && items.All(x => x.IsEnabled == (x.Menu == EN_MENU.Pm)), "MANUAL PM lock");
        Require(!root.IsAutoNavigation && items.All(x => allowed(x.Menu)), "MANUAL PM unlock remains clickable");
        Require(modeChanges == 4, "WPF receives exactly one notification per AUTO/MANUAL transition");
        Console.WriteLine("PASS AUTO keeps all eight slots, only MAIN/ALARM enabled, direct access and stale screens blocked, MANUAL PM unlock restored");
    }

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException("Menu access: " + check);
    }
}
