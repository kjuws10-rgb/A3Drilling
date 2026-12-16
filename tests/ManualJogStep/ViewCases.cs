using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drilling.Common.Interface;
using Drilling.Common.Motion;
using Drilling.UI.Popup;
using Drilling.UI.Views;

internal static partial class Program
{
    private sealed class ViewHost : IDisposable
    {
        public readonly CManualPowerStageView View;
        public readonly Window Window;
        public readonly string Theme;
        public ViewHost(Fixture fixture, double width = 340, string theme = "Dark")
        {
            Theme = theme;
            Window = new() { Width = width, Height = 700, Left = -20000, Top = -20000,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false };
            // Load only the unmodified brush dictionary. The equipment App and theme manager are not started.
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Drilling.UI", "Themes", "Theme" + theme + ".xaml")))
                directory = directory.Parent;
            if (directory is null) throw new FileNotFoundException("Production theme dictionary not found: " + theme);
            var themePath = Path.Combine(directory.FullName, "Drilling.UI", "Themes", "Theme" + theme + ".xaml");
            Window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(themePath, UriKind.Absolute) });
            Window.Background = (Brush)Window.FindResource("WindowBackgroundBrush");
            View = new() { DataContext = fixture.Panel }; Window.Content = View;
            Window.Show(); Window.UpdateLayout();
            Assert(View.IsLoaded && View.IsVisible, "Actual WPF view failed to load.");
        }
        public Button Direction(string tag) => Descendants<Button>(View).Single(b => b.Tag?.ToString() == tag);
        public Button Editor(string tag) => Descendants<Button>(View).Single(b => b.Tag?.ToString() == tag);
        public CheckBox Mode => Descendants<CheckBox>(View).Single();
        public void Layout()
        {
            Window.UpdateLayout(); View.UpdateLayout();
            View.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Window.UpdateLayout(); View.UpdateLayout();
        }
        public void Dispose() => Window.Close();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static KeyEventArgs KeyArgs(Button target, Key key, bool down, bool repeat = false)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, Environment.TickCount, key)
        { RoutedEvent = down ? Keyboard.PreviewKeyDownEvent : Keyboard.PreviewKeyUpEvent, Source = target };
        if (repeat)
        {
            var field = typeof(KeyEventArgs).GetField("_isRepeat", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert(field is not null, "Runtime repeat flag unavailable; cannot claim repeat coverage.");
            field!.SetValue(args, true); Assert(args.IsRepeat);
        }
        return args;
    }
    private static MouseButtonEventArgs MouseArgs(Button target, bool down) => new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
    { RoutedEvent = down ? UIElement.PreviewMouseLeftButtonDownEvent : UIElement.PreviewMouseLeftButtonUpEvent, Source = target };
    private static void Click(Button target) => target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, target));
    private static void SaveView(ViewHost host, string name)
    {
        host.Layout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(host.View.ActualWidth), (int)Math.Ceiling(host.View.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host.View); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(_output, name)); encoder.Save(file);
    }
    private static object? Private(object target, string field) => target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);
    private static async Task Done(ViewHost host, Fixture fixture)
    {
        fixture.Driver.Complete.TrySetResult(true);
        await Until(() => fixture.Panel.CanMove && !(bool)Private(host.View, "_stepMoveInFlight")!);
    }
    private static void DialogAction(ViewHost host, Button button, Action<CValueInputDialog> action)
    {
        Exception? error = null; var found = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<CValueInputDialog>().FirstOrDefault();
            if (dialog is null) return;
            timer.Stop(); found = true; dialog.Left = -20000; dialog.Top = -20000;
            try { action(dialog); }
            catch (Exception ex) { error = ex; if (dialog.IsVisible) Invoke(dialog, "CancelClick", dialog, new RoutedEventArgs()); }
        };
        timer.Start();
        try { Click(button); }
        finally { timer.Stop(); }
        Assert(found, "Expected actual numeric keypad dialog.");
        if (error is not null) throw error;
    }
    private static async Task ViewCases()
    {
        await Case("view_checkbox_binding_and_four_direction_common_inputs", () =>
        {
            using var f = new Fixture(); using var h = new ViewHost(f);
            Assert(h.Mode.IsChecked == false);
            Assert(ReferenceEquals(h.Mode.Foreground, h.Window.FindResource("TextPrimaryBrush")), "Checkbox text must resolve the production theme foreground resource.");
            Assert(h.Mode.Content?.ToString() == "Click Move");
            Assert(ReferenceEquals(h.Mode.Style, h.View.FindResource("StageJogOption")));
            Assert(!h.Mode.Style.Setters.OfType<Setter>().Any(s => s.Property == Control.TemplateProperty), "Keep the native WPF checkbox template.");
            Assert(!h.Editor("JOG_STEP_DISTANCE").IsVisible && !h.Editor("JOG_STEP_SPEED").IsVisible);
            h.Mode.IsChecked = true; h.Layout(); Assert(f.Panel.IsStepJogEnabled);
            Assert(f.Panel.JogHint == "One click = one relative move");
            Assert(Descendants<TextBlock>(h.View).Any(t => t.Text == "Distance (mm)" && t.IsVisible));
            Assert(Descendants<TextBlock>(h.View).Any(t => t.Text == "Speed (mm/s)" && t.IsVisible));
            Assert(h.Editor("JOG_STEP_DISTANCE").IsVisible && h.Editor("JOG_STEP_SPEED").IsVisible);
            Assert(h.Editor("JOG_STEP_DISTANCE").Content?.ToString() == "0.100");
            Assert(h.Editor("JOG_STEP_SPEED").Content?.ToString() == "5.000");
            foreach (var tag in new[] { "Y+", "Y-", "X-", "X+" }) Assert(h.Direction(tag).IsEnabled);
            h.Mode.IsChecked = false; h.Layout(); Assert(!f.Panel.IsStepJogEnabled);
            Assert(f.Panel.JogHint == "SIM only - press and hold to jog");
            Assert(!h.Editor("JOG_STEP_DISTANCE").IsVisible && !h.Editor("JOG_STEP_SPEED").IsVisible);
            SaveView(h, "manual-jog-unchecked-view.png");
            return Task.CompletedTask;
        });
        foreach (var tag in new[] { "Y+", "Y-", "X-", "X+" })
            await Case("view_routed_click_" + tag, async () =>
            {
                using var f = new Fixture(); f.Step("0.25", "7.5"); f.Driver.Hold = true; using var h = new ViewHost(f);
                Click(h.Direction(tag)); await Until(() => f.Driver.Calls.Count == 1);
                Near(f.Driver.Calls[0].Distance, tag.EndsWith('+') ? .25 : -.25); Near(f.Driver.Calls[0].Speed, 7.5);
                Assert(f.Driver.Calls[0].Relative); Assert(f.Confirmations == 0);
                foreach (var dir in new[] { "Y+", "Y-", "X-", "X+" }) Assert(!h.Direction(dir).IsEnabled);
                Assert(!h.Mode.IsEnabled && !h.Editor("JOG_STEP_DISTANCE").IsEnabled);
                Click(h.Direction("X+")); Assert(f.Driver.Calls.Count == 1, "Busy routed clicks must not queue.");
                await Done(h, f);
            });
        await Case("view_actual_button_automation_invoke_uses_click_path_once", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; using var h = new ViewHost(f); var b = h.Direction("X+");
            var peer = new ButtonAutomationPeer(b);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => f.Driver.Calls.Count == 1); Near(f.Driver.Calls[0].Distance, .1); await Done(h, f);
        });
        foreach (var key in new[] { Key.Space, Key.Enter })
            await Case("view_keyup_accepts_once_and_repeat_does_not_requeue_" + key, async () =>
            {
                using var f = new Fixture(); f.Step(); f.Driver.Hold = true; using var h = new ViewHost(f); var b = h.Direction("Y+");
                b.RaiseEvent(KeyArgs(b, key, true)); Assert(f.Driver.Calls.Count == 0);
                b.RaiseEvent(KeyArgs(b, key, true, true)); Assert(f.Driver.Calls.Count == 0);
                Click(b); Assert(f.Driver.Calls.Count == 0, "Click during pending key-down must not accept early.");
                b.RaiseEvent(KeyArgs(b, key, false)); await Until(() => f.Driver.Calls.Count == 1);
                b.RaiseEvent(KeyArgs(b, key, true, true)); b.RaiseEvent(KeyArgs(b, key, false)); Assert(f.Driver.Calls.Count == 1);
                await Done(h, f);
            });
        await Case("view_wrong_key_or_focus_loss_cancels_pending_not_motion", async () =>
        {
            using var f = new Fixture(); f.Step(); using var h = new ViewHost(f); var b = h.Direction("X+");
            b.RaiseEvent(KeyArgs(b, Key.Space, true)); b.RaiseEvent(KeyArgs(b, Key.Enter, false)); Assert(f.Driver.Calls.Count == 0);
            Invoke(h.View, "JogLostKeyboardFocus", b, new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, b, null));
            b.RaiseEvent(KeyArgs(b, Key.Space, false)); Assert(f.Driver.Calls.Count == 0);
            f.Driver.Hold = true; Click(b); await Until(() => f.Driver.Calls.Count == 1);
            Invoke(h.View, "JogLostKeyboardFocus", b, new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, b, null));
            Assert(f.Driver.Cancelled == 0 && !f.Panel.CanMove); await Done(h, f);
        });
        await Case("view_mouse_preview_up_then_capture_release_then_click_once", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; using var h = new ViewHost(f); var b = h.Direction("X-");
            var down = MouseArgs(b, true); b.RaiseEvent(down);
            Assert(!down.Handled && f.Driver.Calls.Count == 0);
            Assert(ReferenceEquals(Private(h.View, "_stepMouseButton"), b));
            Click(b); Assert(f.Driver.Calls.Count == 0, "Mouse-down alone must not accept.");
            var up = MouseArgs(b, false); b.RaiseEvent(up); Assert(!up.Handled);
            b.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent, Source = b });
            Click(b); await Until(() => f.Driver.Calls.Count == 1); Near(f.Driver.Calls[0].Distance, -.1);
            b.RaiseEvent(MouseArgs(b, false)); Assert(f.Driver.Cancelled == 0); await Done(h, f);
        });
        await Case("view_capture_loss_before_release_cancels_pending_mouse_input", () =>
        {
            using var f = new Fixture(); f.Step(); using var h = new ViewHost(f); var b = h.Direction("Y+");
            b.RaiseEvent(MouseArgs(b, true));
            b.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent, Source = b });
            Assert(Private(h.View, "_stepMouseButton") is null && f.Driver.Calls.Count == 0);
            return Task.CompletedTask;
        });
        foreach (var life in new[] { "deactivate", "hide", "unload", "datacontext" })
            await Case("view_lifecycle_" + life + "_preserves_accepted_step", async () =>
            {
                using var f = new Fixture(); f.Step(); f.Driver.Hold = true; using var h = new ViewHost(f); var b = h.Direction("Y-");
                Click(b); await Until(() => f.Driver.Calls.Count == 1);
                if (life == "deactivate") Invoke(h.View, "WindowDeactivated", h.Window, EventArgs.Empty);
                else if (life == "hide") h.View.Visibility = Visibility.Collapsed;
                else if (life == "unload") h.Window.Content = null;
                else h.View.DataContext = null;
                Assert(f.Driver.Cancelled == 0 && !f.Panel.CanMove);
                f.Driver.Complete.TrySetResult(true); await Until(() => !(bool)Private(h.View, "_stepMoveInFlight")!);
                Assert(f.Driver.Cancelled == 0);
            });
        await Case("view_stop_button_cancels_accepted_step_and_waits_cleanup", async () =>
        {
            using var f = new Fixture(); f.Step(); f.Driver.Hold = true; f.Driver.DelayCleanup = true; using var h = new ViewHost(f);
            Click(h.Direction("Y+")); await Until(() => f.Driver.Calls.Count == 1);
            var stop = Descendants<Button>(h.View).Single(b => b.Content?.ToString() == "STOP");
            Assert(stop.Command?.CanExecute(null) == true); stop.Command!.Execute(null);
            await Until(() => f.Driver.Cancelled == 1); Assert(!f.Panel.CanMove && !f.Panel.CanEdit);
            Click(h.Direction("X-")); Assert(f.Driver.Calls.Count == 1);
            f.Driver.Cleanup.TrySetResult(true); await Done(h, f);
        });
        await Case("view_unchecked_hold_keyboard_keeps_original_speed_and_release", () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); using var h = new ViewHost(f); var b = h.Direction("Y+");
            b.RaiseEvent(KeyArgs(b, Key.Space, true)); f.Advance(.2); Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).Speed, 5);
            b.RaiseEvent(KeyArgs(b, Key.Space, false)); f.Advance(.2);
            Assert(!f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).IsMoving && f.Driver.Calls.Count == 0);
            return Task.CompletedTask;
        });
        await Case("view_unchecked_mouse_capture_hold_and_release_preserves_original_behavior", () =>
        {
            using var f = new Fixture(false, EN_COMM_STATE.Simulation); using var h = new ViewHost(f); var b = h.Direction("X-");
            var down = MouseArgs(b, true); b.RaiseEvent(down);
            Assert(down.Handled && b.IsMouseCaptured, "Isolated WPF hold must acquire its own mouse capture.");
            f.Advance(.2); Near(f.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.ReviewX).Speed, -5);
            var up = MouseArgs(b, false); b.RaiseEvent(up);
            Assert(up.Handled && !b.IsMouseCaptured); f.Advance(.2);
            Assert(f.Simulation.GetSnapshot().All(s => !s.IsMoving)); Assert(f.Driver.Calls.Count == 0);
            return Task.CompletedTask;
        });
        await Case("view_old_held_owner_released_on_datacontext_switch", () =>
        {
            using var first = new Fixture(false, EN_COMM_STATE.Simulation); using var second = new Fixture(false, EN_COMM_STATE.Simulation);
            using var h = new ViewHost(first); var b = h.Direction("X+");
            b.RaiseEvent(KeyArgs(b, Key.Space, true)); first.Advance(.2);
            Assert(second.Panel.StartJog("Y+")); second.Advance(.2);
            h.View.DataContext = second.Panel;
            Assert(!first.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.ReviewX).IsMoving);
            Assert(second.Simulation.GetSnapshot().Single(s => s.Axis == EN_MANUAL_STAGE_AXIS.StageY).IsMoving,
                "Release must stop the old captured owner, not the replacement panel's unrelated hold.");
            return Task.CompletedTask;
        });
        await Case("view_numeric_keypads_write_shared_distance_and_speed", () =>
        {
            using var f = new Fixture(); f.Step(); using var h = new ViewHost(f);
            foreach (var (tag, value) in new[] { ("JOG_STEP_DISTANCE", "0.2500"), ("JOG_STEP_SPEED", "8.125") })
                DialogAction(h, h.Editor(tag), d =>
                {
                    Assert(((TextBlock)d.FindName("PromptText")).Text == (tag == "JOG_STEP_SPEED" ? "Click Move - Speed (mm/s)" : "Click Move - Distance (mm)"));
                    ((TextBox)d.FindName("ValueTextBox")).Text = value; Invoke(d, "OkClick", d, new RoutedEventArgs());
                });
            Assert(f.Panel.JogStepDistance == "0.2500" && f.Panel.JogStepSpeed == "8.125");
            return Task.CompletedTask;
        });
        await Case("view_keypad_rejects_nonpositive_nonfinite_and_cancel_preserves", () =>
        {
            using var f = new Fixture(); f.Step(); using var h = new ViewHost(f);
            DialogAction(h, h.Editor("JOG_STEP_DISTANCE"), d =>
            {
                var text = (TextBox)d.FindName("ValueTextBox");
                foreach (var bad in new[] { "0", "-1", "NaN", "Infinity", "-Infinity" })
                {
                    text.Text = bad;
                    // The actual OK handler shows a native MessageBox for invalid input. Call its same
                    // pure validator to verify rejection without opening any system message box.
                    var validation = typeof(CValueInputDialog).GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    object?[] args = [bad, null]; Assert(validation.Invoke(d, args) is false); Assert(args[1] is string { Length: > 0 });
                    Assert(d.IsVisible && d.DialogResult != true);
                }
                Invoke(d, "CancelClick", d, new RoutedEventArgs());
            });
            Assert(f.Panel.JogStepDistance == "0.100"); return Task.CompletedTask;
        });
        await Case("view_keypad_owner_or_mode_change_during_dialog_discards_result", () =>
        {
            using var f = new Fixture(); using var replacement = new Fixture(); f.Step(); using var h = new ViewHost(f);
            DialogAction(h, h.Editor("JOG_STEP_DISTANCE"), d =>
            {
                h.View.DataContext = replacement.Panel; ((TextBox)d.FindName("ValueTextBox")).Text = "9";
                Invoke(d, "OkClick", d, new RoutedEventArgs());
            });
            Assert(f.Panel.JogStepDistance == "0.100" && replacement.Panel.JogStepDistance == "0.100");
            h.View.DataContext = f.Panel;
            DialogAction(h, h.Editor("JOG_STEP_SPEED"), d =>
            {
                f.Panel.IsStepJogEnabled = false; ((TextBox)d.FindName("ValueTextBox")).Text = "9";
                Invoke(d, "OkClick", d, new RoutedEventArgs());
            });
            Assert(f.Panel.JogStepSpeed == "5.000"); return Task.CompletedTask;
        });
        await Case("view_unchecked_or_busy_input_handler_does_not_open_dialog", async () =>
        {
            using var f = new Fixture(); using var h = new ViewHost(f);
            Click(h.Editor("JOG_STEP_DISTANCE")); Assert(!Application.Current.Windows.OfType<CValueInputDialog>().Any());
            f.Step(); f.Driver.Hold = true; Click(h.Direction("Y+")); await Until(() => f.Driver.Calls.Count == 1);
            Click(h.Editor("JOG_STEP_DISTANCE")); Assert(!Application.Current.Windows.OfType<CValueInputDialog>().Any());
            await Done(h, f);
        });
        foreach (var width in new[] { 300.0, 340.0, 420.0 })
            await Case("view_narrow_layout_" + width, () =>
            {
                foreach (var theme in new[] { "Light", "Dark" })
                {
                using var f = new Fixture(); f.Step(); using var h = new ViewHost(f, width, theme); h.Layout();
                var buttons = new[] { "Y+", "Y-", "X-", "X+", "JOG_STEP_DISTANCE", "JOG_STEP_SPEED" }
                    .Select(t => t.StartsWith("JOG") ? h.Editor(t) : h.Direction(t)).ToArray();
                var rectangles = buttons.Select(b => b.TransformToAncestor(h.View).TransformBounds(new Rect(b.RenderSize))).ToArray();
                for (var i = 0; i < buttons.Length; i++)
                {
                    Assert(buttons[i].IsVisible && rectangles[i].Width > 45 && rectangles[i].Height >= 20);
                    Assert(rectangles[i].Left >= -1 && rectangles[i].Right <= h.View.ActualWidth + 1);
                    for (var j = 0; j < i; j++) Assert(!rectangles[i].IntersectsWith(rectangles[j]), "JOG/editor controls overlap.");
                }
                var option = h.Mode.TransformToAncestor(h.View).TransformBounds(new Rect(h.Mode.RenderSize));
                var title = Descendants<TextBlock>(h.View).Single(t => t.Text == "JOG MOVE");
                var titleBounds = title.TransformToAncestor(h.View).TransformBounds(new Rect(title.RenderSize));
                Assert(h.Mode.ActualHeight >= 24 && option.Left >= 0 && option.Right <= h.View.ActualWidth);
                Assert(!option.IntersectsWith(titleBounds), "English option must fit beside the JOG title.");
                Assert(h.Mode.Template is not null && ReferenceEquals(h.Mode.Foreground, h.Window.FindResource("TextPrimaryBrush")));
                File.WriteAllText(Path.Combine(_output, "layout-" + theme.ToLowerInvariant() + "-" + (int)width + ".json"), JsonSerializer.Serialize(new
                { width, theme, height = h.View.ActualHeight, scope = "Actual WPF measure/arrange with unchanged production theme brush dictionaries; JOG and shared input controls only",
                    option = new { content = h.Mode.Content?.ToString(), left = option.Left, top = option.Top, width = option.Width, height = option.Height,
                        foreground = ((SolidColorBrush)h.Mode.Foreground).Color.ToString(), nativeTemplatePresent = h.Mode.Template is not null },
                    controls = buttons.Select((b, i) => new { tag = b.Tag?.ToString(), left = rectangles[i].Left, top = rectangles[i].Top,
                        width = rectangles[i].Width, height = rectangles[i].Height, visible = b.IsVisible, enabled = b.IsEnabled }),
                    existingDataGrid = Descendants<DataGrid>(h.View).Select(g => new { width = g.ActualWidth, height = g.ActualHeight,
                        columns = g.Columns.Select(c => new { width = c.ActualWidth, requested = c.Width.ToString() }) }) }, new JsonSerializerOptions { WriteIndented = true }));
                if (width == 340)
                {
                    SaveView(h, "manual-jog-step-" + theme.ToLowerInvariant() + ".png");
                    h.Mode.IsChecked = false; h.Layout();
                    Assert(!h.Editor("JOG_STEP_DISTANCE").IsVisible && !h.Editor("JOG_STEP_SPEED").IsVisible);
                    SaveView(h, "manual-jog-unchecked-" + theme.ToLowerInvariant() + ".png");
                }
                }
                return Task.CompletedTask;
            });
    }
}
