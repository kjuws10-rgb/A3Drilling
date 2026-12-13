using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drilling.Common.Recipe;
using Drilling.UI.Popup;

internal static partial class Program
{
    private static void Theme(string theme)
    {
        _app.Resources.MergedDictionaries.Clear();
        _app.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri(Path.Combine(_repository, "Drilling.UI", "Themes", "Theme" + theme + ".xaml"), UriKind.Absolute) });
    }
    private static T Control<T>(CShiftOffsetDialog dialog, string name) where T : FrameworkElement => (T)dialog.FindName(name);
    private static void Position(Window dialog)
    { dialog.WindowStartupLocation = WindowStartupLocation.Manual; dialog.Left = -20000; dialog.Top = -20000; dialog.ShowInTaskbar = false; dialog.ShowActivated = false; }
    private static void Layout(Window dialog)
    { dialog.UpdateLayout(); dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); dialog.UpdateLayout(); }
    private static bool? Modal(Window dialog, Action action)
    {
        Exception? failure = null; Position(dialog); var acted = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (!dialog.IsLoaded) return; timer.Stop(); acted = true;
            try { action(); }
            catch (Exception e) { failure = e; if (dialog.IsVisible) dialog.Close(); }
        };
        timer.Start(); bool? result;
        try { result = dialog.ShowDialog(); }
        finally { timer.Stop(); if (dialog.IsVisible) dialog.Close(); }
        Assert(acted); if (failure is not null) throw failure; return result;
    }
    private static IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW> Rows(double x, double y) => [new(1, "H01", F6(x), F6(y)), new(2, "H02", F6(-x), F6(-y))];
    private static CManualShiftOffsetState Seed()
    { var s = new CManualShiftOffsetState(); Assert(s.Commit(s.Begin("A", false, 1, -2))); return s; }
    private static async Task PopupCases()
    {
        Theme("Light");
        await Case("actual_popup_legacy_four_arguments_keep_absolute_default", () =>
        {
            (double X, double Y) last = default;
            var d = new CShiftOffsetDialog("0.25", "-0.5", (x, y) => { last = (x, y); return Rows(x, y); }, (_, _) => null);
            Position(d); d.Show(); Layout(d);
            try { Assert(Control<RadioButton>(d, "AbsModeRadio").IsChecked == true); Assert(last == (.25, -.5)); Assert(Control<Button>(d, "ApplyButton").IsEnabled); }
            finally { d.Close(); }
            return Task.CompletedTask;
        });
        await Case("actual_popup_mode_switch_previews_total_without_consuming_ledger", () =>
        {
            var s = Seed(); (double X, double Y) last = default; var callbacks = 0;
            var d = new CShiftOffsetDialog("0.25", "0.5", (x, y) => { last = (x, y); return Rows(x, y); }, (_, _) => null, true,
                (relative, x, y) => { callbacks++; var r = s.Preview("A", relative, x, y); return (r.TotalX, r.TotalY); });
            Position(d); d.Show(); Layout(d);
            try
            {
                Assert(Control<RadioButton>(d, "RelModeRadio").IsChecked == true); Assert(last == (1.25, -1.5));
                Assert(Control<TextBlock>(d, "PreviewCaptionText").Text.Contains("1.25"));
                Control<RadioButton>(d, "AbsModeRadio").IsChecked = true; Assert(last == (.25, .5));
                Control<RadioButton>(d, "RelModeRadio").IsChecked = true; Assert(last == (1.25, -1.5));
                Invoke(d, "RefreshPreview"); Invoke(d, "RefreshPreview"); Assert(last == (1.25, -1.5) && callbacks >= 4);
                Assert(!s.IsPending && s.GetTotal("A") == (1, -2));
            }
            finally { d.Close(); }
            return Task.CompletedTask;
        });
        foreach (var relative in new[] { false, true })
            await Case("actual_popup_apply_returns_input_and_mode_but_validates_resolved_total_" + (relative ? "REL" : "ABS"), () =>
            {
                var s = Seed(); (double X, double Y) validated = (double.NaN, double.NaN); var d = new CShiftOffsetDialog("0.1234567", "-0.5", Rows,
                    (x, y) => { validated = (x, y); return null; }, relative, (r, x, y) => { var next = s.Preview("A", r, x, y); return (next.TotalX, next.TotalY); });
                var result = Modal(d, () => Invoke(d, "OnApplyClicked", d, new RoutedEventArgs()));
                Assert(result == true && d.ResultIsRelative == relative); Assert(d.ResultShiftOffsetX == "0.123457" && d.ResultShiftOffsetY == "-0.5");
                Near(validated.X, relative ? 1.123457 : .123457); Near(validated.Y, relative ? -2.5 : -.5);
                Assert(!s.IsPending && s.GetTotal("A") == (1, -2)); return Task.CompletedTask;
            });
        await Case("actual_popup_cancel_and_escape_do_not_apply_or_reserve", () =>
        {
            foreach (var escape in new[] { false, true })
            {
                var s = Seed(); var validations = 0; var d = new CShiftOffsetDialog("1", "2", Rows, (_, _) => { validations++; return null; }, true,
                    (r, x, y) => { var p = s.Preview("A", r, x, y); return (p.TotalX, p.TotalY); });
                var result = Modal(d, () =>
                {
                    if (escape) Invoke(d, "WindowKeyDown", d, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(d)!, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
                    else Invoke(d, "OnCloseClicked", d, new RoutedEventArgs());
                });
                Assert(result != true && validations == 0 && !s.IsPending && s.GetTotal("A") == (1, -2));
            }
            return Task.CompletedTask;
        });
        await Case("actual_popup_invalid_text_blocks_apply_without_opening_native_message_box", () =>
        {
            var d = new CShiftOffsetDialog("1", "2", Rows, (_, _) => null); Position(d); d.Show(); Layout(d);
            try
            {
                foreach (var bad in new[] { "", "-", "bad", "NaN", "Infinity", "-Infinity", "1e309" })
                {
                    Control<TextBox>(d, "ShiftXTextBox").Text = bad;
                    Assert(!Control<Button>(d, "ApplyButton").IsEnabled); Assert(Control<TextBlock>(d, "StatusText").Text.Length > 0);
                    Assert(((System.Collections.IEnumerable)Control<ItemsControl>(d, "HeadRowsControl").ItemsSource).Cast<object>().Count() == 0);
                }
                Control<TextBox>(d, "ShiftXTextBox").Text = "-0.25"; Assert(Control<Button>(d, "ApplyButton").IsEnabled);
            }
            finally { d.Close(); }
            return Task.CompletedTask;
        });
        foreach (var failure in new[] { "NAN", "INFINITY", "PROVIDER_ERROR", "HEAD_ROWS_ERROR" })
            await Case("actual_popup_preview_failure_blocks_apply_" + failure, () =>
            {
                var d = new CShiftOffsetDialog("1", "2", (x, y) => failure == "HEAD_ROWS_ERROR" ? throw new InvalidOperationException("SYNTHETIC_HEAD_ERROR") : Rows(x, y), (_, _) => null, true,
                    (_, x, y) => failure switch { "NAN" => (double.NaN, y), "INFINITY" => (x, double.PositiveInfinity), "PROVIDER_ERROR" => throw new InvalidOperationException("SYNTHETIC_PROVIDER_ERROR"), _ => (x, y) });
                Position(d); d.Show(); Layout(d);
                try { Assert(!Control<Button>(d, "ApplyButton").IsEnabled); Assert(Control<TextBlock>(d, "PreviewCaptionText").Text.Contains("unavailable")); }
                finally { d.Close(); }
                return Task.CompletedTask;
            });
        await Case("actual_popup_two_theme_ABS_REL_layout_and_total_visuals", () =>
        {
            var observations = new List<object>();
            foreach (var theme in new[] { "Light", "Dark" })
            {
                Theme(theme); var s = Seed(); var d = new CShiftOffsetDialog("0.25", "-0.5", Rows, (_, _) => null, false,
                    (r, x, y) => { var p = s.Preview("A", r, x, y); return (p.TotalX, p.TotalY); });
                Position(d); d.Show(); Layout(d);
                try
                {
                    foreach (var relative in new[] { false, true })
                    {
                        Control<RadioButton>(d, relative ? "RelModeRadio" : "AbsModeRadio").IsChecked = true; Layout(d);
                        Assert(Control<Button>(d, "ApplyButton").IsEnabled);
                        var controls = new[] { "AbsModeRadio", "RelModeRadio", "ShiftXTextBox", "ShiftYTextBox", "ApplyButton" }.Select(name => Control<FrameworkElement>(d, name)).ToArray();
                        var bounds = controls.Select(c => c.TransformToAncestor(d).TransformBounds(new Rect(c.RenderSize))).ToArray();
                        for (var i = 0; i < controls.Length; i++)
                        {
                            Assert(controls[i].IsVisible && bounds[i].Width > 15 && bounds[i].Height >= 15);
                            Assert(bounds[i].Left >= 0 && bounds[i].Right <= d.ActualWidth && bounds[i].Top >= 0 && bounds[i].Bottom <= d.ActualHeight);
                            for (var j = 0; j < i; j++) Assert(!bounds[i].IntersectsWith(bounds[j]), "Popup controls overlap.");
                        }
                        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(d.ActualWidth), (int)Math.Ceiling(d.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(d); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        var filename = "shift-" + theme.ToLowerInvariant() + "-" + (relative ? "rel" : "abs") + ".png";
                        using (var file = File.Create(Path.Combine(_output, filename))) encoder.Save(file);
                        observations.Add(new { theme, relative, width = d.ActualWidth, height = d.ActualHeight, image = filename,
                            caption = Control<TextBlock>(d, "PreviewCaptionText").Text, controls = controls.Select((c, i) => new { name = c.Name, left = bounds[i].Left, top = bounds[i].Top, width = bounds[i].Width, height = bounds[i].Height }) });
                    }
                }
                finally { d.Close(); }
            }
            File.WriteAllText(Path.Combine(_output, "popup-layout.json"), JsonSerializer.Serialize(observations, new JsonSerializerOptions { WriteIndented = true })); return Task.CompletedTask;
        });
    }
}
