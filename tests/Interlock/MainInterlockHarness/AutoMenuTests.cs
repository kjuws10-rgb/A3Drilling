using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Managers;
using Drilling.UI;
using Drilling.UI.Menu.Menus;

// Test the shell's real menu filtering and navigation guards without starting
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
        Set("_operatorMenuItems", items);
        Set("<Menus>k__BackingField", new ObservableCollection<CMenuItem>(items));
        Set("_pmLockStatus", new ST_PM_LOCK_STATUS(false, null));
        Set("_operationMode", EN_SYSTEM_MODE.Manual);
        apply();
        Require(root.Menus.SequenceEqual(items) && items.All(x => x.IsEnabled), "initial MANUAL menu");

        foreach (var selected in items.Where(x => x.Menu is EN_MENU.Main or EN_MENU.Alarm))
        {
            Set("_selectedMenu", selected);
            Set("_navigationSelectedMenu", selected);
            Set("_operationMode", EN_SYSTEM_MODE.Auto);
            apply();
            apply(); // A periodic status update must not duplicate or drop entries.
            Require(root.Menus.Select(x => x.Menu).SequenceEqual([EN_MENU.Main, EN_MENU.Alarm]), "AUTO list");
            Require(root.Menus.Contains(selected) && root.Menus.All(x => x.IsEnabled), "AUTO selection");
            foreach (var id in Enum.GetValues<EN_MENU>())
                Require(allowed(id) == (id is EN_MENU.Main or EN_MENU.Alarm), $"AUTO permission {id}");

            var screen = new CScreenViewModel(selected.Menu, selected.Name, "", [], []);
            setScreen(screen);
            Require(ReferenceEquals(root.CurrentScreen, screen), "allowed AUTO screen");
            foreach (var hidden in items.Except(root.Menus))
            {
                Require(!hidden.IsEnabled, $"AUTO disabled {hidden.Menu}");
                root.SelectedMenu = hidden;
                root.NavigationSelectedMenu = hidden;
                setScreen(new CScreenViewModel(hidden.Menu, hidden.Name, "", [], []));
                Require(root.SelectedMenu == selected && root.NavigationSelectedMenu == selected &&
                    ReferenceEquals(root.CurrentScreen, screen), $"direct selection or delayed build {hidden.Menu}");
            }
            Set("_operationMode", EN_SYSTEM_MODE.Manual);
            apply();
            Require(root.Menus.SequenceEqual(items) && items.All(x => x.IsEnabled), "restore MANUAL identities and order");
        }

        Set("_pmLockStatus", new ST_PM_LOCK_STATUS(true, DateTimeOffset.UtcNow));
        apply();
        Require(root.Menus.SequenceEqual(items) && items.All(x => x.IsEnabled == (x.Menu == EN_MENU.Pm)), "MANUAL PM lock");
        Console.WriteLine("PASS AUTO MAIN/ALARM only, direct access and stale screens blocked, MANUAL order and PM lock restored");
    }

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException("Menu access: " + check);
    }
}
