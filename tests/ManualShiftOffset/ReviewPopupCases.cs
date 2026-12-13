using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drilling.Common.Station;
using Drilling.UI.Popup;

internal static partial class Program
{
    private static CReviewShiftOffsetDialog ReviewDialog(string source, string? selected)
    {
        var proof = new ST_MANUAL_MOF_COMPLETION(DateTimeOffset.UtcNow, .25, -.5) { RecipeId = source, ShiftRunId = Guid.NewGuid(), ProcessId = "SYNTHETIC" };
        var ctor = typeof(CReviewShiftOffsetDialog).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(ST_MANUAL_MOF_COMPLETION), typeof(string), typeof(string)], null)!;
        return (CReviewShiftOffsetDialog)ctor.Invoke([proof, "SYNTHETIC REVIEW", selected]);
    }
    private static EN_REVIEW_SHIFT_OFFSET_CHOICE Choice(CReviewShiftOffsetDialog dialog) => (EN_REVIEW_SHIFT_OFFSET_CHOICE)typeof(CReviewShiftOffsetDialog).GetField("_choice", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
    private static async Task ReviewPopupCases()
    {
        await Case("actual_review_shift_popup_same_recipe_trim_case_accepts_recorded_total", () =>
        {
            var d = ReviewDialog(" Recipe-A ", "recipe-a"); var result = Modal(d, () =>
            {
                Assert(((Button)d.FindName("ApplyShiftButton")).IsEnabled); Assert(((TextBlock)d.FindName("ContextText")).Text.Contains("Recipe IDs match"));
                Invoke(d, "OnApplyClicked", d, new RoutedEventArgs());
            });
            Assert(result == true && Choice(d) == EN_REVIEW_SHIFT_OFFSET_CHOICE.Apply); return Task.CompletedTask;
        });
        await Case("actual_review_shift_popup_mismatch_disables_and_defensively_blocks_apply", () =>
        {
            var d = ReviewDialog("A", "B"); var result = Modal(d, () =>
            {
                Assert(!((Button)d.FindName("ApplyShiftButton")).IsEnabled); Assert(((TextBlock)d.FindName("ContextText")).Text.Contains("Recipe mismatch"));
                Invoke(d, "OnApplyClicked", d, new RoutedEventArgs()); Assert(d.IsVisible && Choice(d) == EN_REVIEW_SHIFT_OFFSET_CHOICE.Cancel);
                Invoke(d, "OnWithoutShiftClicked", d, new RoutedEventArgs());
            });
            Assert(result == true && Choice(d) == EN_REVIEW_SHIFT_OFFSET_CHOICE.WithoutShift); return Task.CompletedTask;
        });
        await Case("actual_review_shift_popup_mismatch_still_allows_cancel", () =>
        {
            var d = ReviewDialog("A", "B"); var result = Modal(d, () => Invoke(d, "OnCancelClicked", d, new RoutedEventArgs()));
            Assert(result != true && Choice(d) == EN_REVIEW_SHIFT_OFFSET_CHOICE.Cancel); return Task.CompletedTask;
        });
        foreach (var sourceUnknown in new[] { true, false })
            await Case("actual_review_shift_popup_unknown_recipe_is_explicit_legacy_choice_" + sourceUnknown, () =>
            {
                var d = ReviewDialog(sourceUnknown ? "" : "A", sourceUnknown ? "B" : null); var result = Modal(d, () =>
                {
                    Assert(((Button)d.FindName("ApplyShiftButton")).IsEnabled); Assert(((TextBlock)d.FindName("ContextText")).Text.Contains("not verified"));
                    Invoke(d, "OnApplyClicked", d, new RoutedEventArgs());
                });
                Assert(result == true && Choice(d) == EN_REVIEW_SHIFT_OFFSET_CHOICE.Apply); return Task.CompletedTask;
            });
        await Case("actual_review_shift_popup_mismatch_visuals_two_original_themes", () =>
        {
            foreach (var theme in new[] { "Light", "Dark" })
            {
                Theme(theme); var d = ReviewDialog("Recipe-A", "Recipe-B"); Position(d); d.Show(); Layout(d);
                try
                {
                    Assert(!((Button)d.FindName("ApplyShiftButton")).IsEnabled);
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(d.ActualWidth), (int)Math.Ceiling(d.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(d);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(_output, "review-shift-mismatch-" + theme.ToLowerInvariant() + ".png")); encoder.Save(stream);
                }
                finally { d.Close(); }
            }
            return Task.CompletedTask;
        });
    }
}
