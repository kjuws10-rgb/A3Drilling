using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Drilling.Common.Managers;
using Drilling.UI.Popup;

internal static class KeypadTests
{
    // Run separately on an interactive desktop. Only raise routed events on these test dialogs.
    public static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                CheckValues();
                CheckPair();
                CheckPassword();
            }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Require(thread.Join(TimeSpan.FromSeconds(30)), "dialog timeout");
        if (failure != null) throw new InvalidOperationException("WPF keypad test failed", failure);
        Console.WriteLine("PASS WPF keypad initial selection, signed and decimal input, X/Y, password, BACK and CANCEL");
    }

    private static void CheckValues()
    {
        Show(new CValueInputDialog("Integer", "123", EN_RECIPE_DATA_TYPE.Int, -500, 500), dialog =>
        {
            var box = Selected(dialog, "ValueTextBox", "123");
            Press(dialog, "4", "5", "6");
            Require(dialog.ResultValue == "456", "first digit replaces, following digits append");
            box.Select(1, 1);
            Press(dialog, "8");
            Require(dialog.ResultValue == "486", "partial selection");
        });
        Show(new CValueInputDialog("Signed", "-123", EN_RECIPE_DATA_TYPE.Int, -500, 500), dialog =>
        {
            Selected(dialog, "ValueTextBox", "-123");
            Press(dialog, "-", "4");
            Require(dialog.ResultValue == "-4", "sign as first key");
        });
        Show(new CValueInputDialog("Decimal", "12.34", EN_RECIPE_DATA_TYPE.Double, -100, 100), dialog =>
        {
            Selected(dialog, "ValueTextBox", "12.34");
            Press(dialog, ".", "5", ".", "2");
            Require(dialog.ResultValue is ".52" or "0.52", "replace selected decimal, ignore second point");
        });
        Show(new CValueInputDialog("Text", "OLD", EN_RECIPE_DATA_TYPE.String, 0, 0), dialog =>
        {
            Selected(dialog, "ValueTextBox", "OLD");
            Press(dialog, "A", "SPACE", "B");
            Require(dialog.ResultValue == "A B", "text replacement");
        }, accept: false);
    }

    private static void CheckPair()
    {
        var pair = (CValueInputDialog)Activator.CreateInstance(typeof(CValueInputDialog),
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            ["Coordinates", "1.25", "-2.75"], CultureInfo.InvariantCulture)!;
        Show(pair, dialog =>
        {
            var x = Selected(dialog, "ValueTextBox", "1.25");
            var y = (TextBox)dialog.FindName("YValueTextBox");
            Press(dialog, "8");
            Require(x.Text == "8" && y.Text == "-2.75", "only X changed");
            Require(y.Focus(), "Y focus");
            dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Selected(dialog, "YValueTextBox", "-2.75");
            Press(dialog, "-", "3", ".", "5");
            Require(x.Text == "8" && y.Text == "-3.5", "only Y changed");
        });
    }

    private static void CheckPassword()
    {
        Show(new CPasswordInputDialog("OLD"), dialog =>
        {
            Press(dialog, "A", "B", "BACK");
            Require(dialog.ResultPassword == "A", "password replacement and single BACK");
        });
        Show(new CPasswordInputDialog("OLD"), dialog =>
        {
            Press(dialog, "BACK");
            Require(dialog.ResultPassword == "", "BACK deletes selected password");
            Press(dialog, "1", "SPACE", "2");
            Require(dialog.ResultPassword == "1 2", "password re-entry");
        }, accept: false);
    }

    private static TextBox Selected(Window window, string name, string expected)
    {
        var field = (TextBox)window.FindName(name);
        Require(field.IsKeyboardFocused && field.Text == expected && field.SelectedText == expected,
            $"{name} focus and full selection");
        return field;
    }

    private static void Show<T>(T dialog, Action<T> edit, bool accept = true) where T : Window
    {
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.ShowInTaskbar = false;
        dialog.Left = SystemParameters.VirtualScreenLeft - 1600;
        dialog.Top = SystemParameters.VirtualScreenTop - 1600;
        Exception? error = null;
        bool clicked = false;
        dialog.Loaded += (_, _) => dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                edit(dialog);
                Press(dialog, accept ? "OK" : "CANCEL");
                clicked = !dialog.IsVisible;
            }
            catch (Exception ex) { error = ex; }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        var result = dialog.ShowDialog();
        if (error != null) throw new InvalidOperationException(dialog.Title, error);
        Require(clicked && result == accept, "modal result");
    }

    private static void Press(Window dialog, params string[] keys)
    {
        static IEnumerable<Button> Buttons(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                if (child is Button button) yield return button;
                else foreach (var nested in Buttons(child)) yield return nested;
            }
        }
        foreach (var key in keys)
        {
            var button = Buttons(dialog).Single(b => Equals(b.Content, key));
            Require(button.IsEnabled && button.IsVisible, $"key unavailable: {key}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            // PasswordBox may queue text editing at Input priority between two real clicks.
            if (dialog.IsVisible) dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        }
    }

    private static void Require(bool valid, string detail)
    {
        if (!valid) throw new InvalidOperationException($"Keypad: {detail}");
    }
}
