using System.Globalization;
using System.Windows;
using Drilling.Common.Station;

namespace Drilling.UI.Popup;

public enum EN_REVIEW_SHIFT_OFFSET_CHOICE
{
    Cancel,
    Apply,
    WithoutShift
}

public partial class CReviewShiftOffsetDialog : Window
{
    private EN_REVIEW_SHIFT_OFFSET_CHOICE _choice = EN_REVIEW_SHIFT_OFFSET_CHOICE.Cancel;
    private readonly bool _canApplyHistory;

    private CReviewShiftOffsetDialog(ST_MANUAL_MOF_COMPLETION completion, string context, string? recipeId)
    {
        InitializeComponent();
        var sourceRecipe = completion.RecipeId?.Trim() ?? "";
        var selectedRecipe = recipeId?.Trim() ?? "";
        var sourceKnown = sourceRecipe.Length > 0;
        var selectedKnown = selectedRecipe.Length > 0;
        var mismatch = sourceKnown && selectedKnown && !string.Equals(sourceRecipe, selectedRecipe, StringComparison.OrdinalIgnoreCase);
        _canApplyHistory = !mismatch;
        ApplyShiftButton.IsEnabled = _canApplyHistory;
        var recipeContext = $"Source recipe: {(sourceKnown ? sourceRecipe : "not recorded")}\n" +
                            $"Selected recipe: {(selectedKnown ? selectedRecipe : "not supplied")}";
        var historyNotice = !sourceKnown
            ? "Legacy history: recipe not recorded\nRecipe match is not verified. Apply remains an explicit choice."
            : mismatch
                ? "Recipe mismatch: this recorded shift cannot be applied to the selected recipe."
                : !selectedKnown
                    ? "Selected recipe not supplied; recipe match is not verified."
                    : "Recipe IDs match.";
        ContextText.Text = $"{context}\n\n{recipeContext}\n{historyNotice}";
        ApplyShiftButton.ToolTip = mismatch
            ? "Use inspection without shift or cancel when recipe IDs differ."
            : "Apply this recorded shift to inspection.";
        CompletedAtText.Text = completion.CompletedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        ShiftXText.Text = $"{completion.ShiftOffsetX:+0.000000;-0.000000;0.000000} mm";
        ShiftYText.Text = $"{completion.ShiftOffsetY:+0.000000;-0.000000;0.000000} mm";
    }

    public static EN_REVIEW_SHIFT_OFFSET_CHOICE Show(ST_MANUAL_MOF_COMPLETION completion, string context, string? recipeId = null)
    {
        var dialog = new CReviewShiftOffsetDialog(completion, context, recipeId)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.ShowDialog();
        return dialog._choice;
    }

    private void OnApplyClicked(object sender, RoutedEventArgs e)
    {
        // @보호 [리뷰검사] 검증 - 알려진 다른 레시피 이력은 UI 상태와 무관하게 적용 선택을 차단한다.
        if (!_canApplyHistory) return;
        _choice = EN_REVIEW_SHIFT_OFFSET_CHOICE.Apply;
        DialogResult = true;
    }

    private void OnWithoutShiftClicked(object sender, RoutedEventArgs e)
    {
        _choice = EN_REVIEW_SHIFT_OFFSET_CHOICE.WithoutShift;
        DialogResult = true;
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        _choice = EN_REVIEW_SHIFT_OFFSET_CHOICE.Cancel;
        DialogResult = false;
    }
}
