using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Drilling.UI.Popup;
public enum EN_DEFAULT_RESTART_CHOICE { Cancel, AllFromStart, InspectionFromStart }
public enum EN_GLASS_DATA_SOURCE_CHOICE { Cancel, Dummy, StagePcData }

public partial class CRecipeConfirmDialog : Window
{
    private bool _alternateSelected;
    public static bool ShowConfirmation(string title, string message, string confirmText = "확인", bool useDangerStyle = false)
    {
        var dialog = new CRecipeConfirmDialog(title, message, confirmText, useDangerStyle)
        {
            Owner = Application.Current?.MainWindow
        };
        return dialog.ShowDialog() == true;
    }

    public static bool ConfirmProtectWindow(string title, string message, string action)
    {
        var dialog = new CRecipeConfirmDialog(title, message, action, useDangerStyle: true)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.CancelButton.IsCancel = true;
        dialog.Loaded += (_, _) => Keyboard.Focus(dialog.CancelButton);
        return dialog.ShowDialog() == true;
    }

    internal static int? ShowReinspectionBeamChoice(string message, int maximumBeam)
    {
        var dialog = CreateReinspectionBeamChoice(message, maximumBeam);
        return dialog.ShowDialog() == true ? dialog.ReinspectionBeamComboBox.SelectedIndex : null;
    }

    internal static CRecipeConfirmDialog CreateReinspectionBeamChoice(string message, int maximumBeam)
    {
        var dialog = new CRecipeConfirmDialog("이동 후 검사", message, "시작", useDangerStyle: false)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.ReinspectionBeamPanel.Visibility = Visibility.Visible;
        dialog.ReinspectionBeamComboBox.Items.Add("기존 Beam 유지");
        for (var beam = 1; beam <= maximumBeam; beam++)
            dialog.ReinspectionBeamComboBox.Items.Add($"Beam {beam:00}");
        dialog.ReinspectionBeamComboBox.SelectedIndex = 0;
        return dialog;
    }

    public static bool ShowDuplicateOffsetConfirmation(string title, string message)
    {
        var dialog = new CRecipeConfirmDialog(title, message, "중복 적용", useDangerStyle: true)
        {
            Owner = Application.Current?.Windows.OfType<COffsetApplyProgressDialog>().FirstOrDefault(window => window.IsVisible)
                ?? Application.Current?.MainWindow
        };
        dialog.CancelButton.Content = "아니오";
        return dialog.ShowDialog() == true;
    }

    public static bool ShowSavedResultLoadConfirmation(string title, string message)
    {
        var dialog = new CRecipeConfirmDialog(title, message, "예, LOAD", useDangerStyle: false)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.CancelButton.Content = "아니오";
        return dialog.ShowDialog() == true;
    }

    public static bool ShowRecipeFolderCopy(string title, string message)
    {
        var dialog = new CRecipeConfirmDialog(title, message, "복사", useDangerStyle: false)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.CancelButton.Content = "복사 안 함";
        return dialog.ShowDialog() == true;
    }

    public static EN_GLASS_DATA_SOURCE_CHOICE ShowGlassDataSourceChoice()
    {
        var dialog = new CRecipeConfirmDialog(
            "Glass 생성",
            "생성할 Glass Data의 원본을 선택하세요.\n\nSTAGE PC DATA는 MELSEC WF600 Glass Data를 새로 읽습니다.\nDUMMY는 로컬 ID를 생성하고 나머지 항목을 비워 둡니다.",
            "STAGE PC DATA",
            useDangerStyle: false)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.CancelButton.Content = "DUMMY";
        dialog.AbortGap.Width = new GridLength(12);
        dialog.AbortColumn.Width = new GridLength(1, GridUnitType.Star);
        dialog.AbortButton.Content = "취소";
        dialog.AbortButton.Visibility = Visibility.Visible;
        var result = dialog.ShowDialog();
        return result == true
            ? EN_GLASS_DATA_SOURCE_CHOICE.StagePcData
            : dialog._alternateSelected
                ? EN_GLASS_DATA_SOURCE_CHOICE.Dummy
                : EN_GLASS_DATA_SOURCE_CHOICE.Cancel;
    }

    // true: rename this folder, false: keep it, null: cancel the entire recipe rename.
    public static bool? ShowRecipeFolderRename(string title, string message)
    {
        var dialog = CreateRecipeFolderRename(title, message);
        return dialog.ShowDialog() == true ? true : dialog._alternateSelected ? false : null;
    }

    internal static CRecipeConfirmDialog CreateRecipeFolderRename(string title, string message)
    {
        var owner = Application.Current?.MainWindow;
        var dialog = new CRecipeConfirmDialog(title, message, "함께 변경", useDangerStyle: false);
        if (owner is not null)
            dialog.Owner = owner;
        dialog.CancelButton.Content = "폴더 유지";
        dialog.AbortGap.Width = new GridLength(12);
        dialog.AbortColumn.Width = new GridLength(1, GridUnitType.Star);
        dialog.AbortButton.Visibility = Visibility.Visible;
        return dialog;
    }

    public static bool ShowRecipeFolderDelete(string title, string message) => ShowRecipeFolderAction(title, message, "함께 삭제", true);
    private static bool ShowRecipeFolderAction(string title, string message, string action, bool danger)
    {
        var dialog = new CRecipeConfirmDialog(title, message, action, danger)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.CancelButton.Content = "폴더 유지";
        return dialog.ShowDialog() == true;
    }

    internal static void PostPowerLogWarning(string message) => PostWarning("파워 측정 로그 저장 실패", message);

    // Post after the originating edit or device operation has returned to its caller.
    internal static void PostWarning(string title, string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (dispatcher.HasShutdownStarted || Application.Current?.MainWindow is not { IsLoaded: true } owner) return;
            try { ShowWarning(title, message, owner); }
            catch (InvalidOperationException error)
            {
                // The owner may close before the dispatcher processes the warning.
                System.Diagnostics.Debug.WriteLine(error);
            }
        }));
    }

    public static void ShowCompletion(string title, string message, Window? owner = null)
    {
        ShowMessage(title, message, useDangerStyle: false, owner);
    }

    public static void ShowWarning(string title, string message, Window? owner = null)
    {
        ShowMessage(title, message, useDangerStyle: true, owner);
    }

    internal static void ShowStartupFailure(string message, Action onRendered)
    {
        // Main이 아직 표시되지 않았으므로 Owner를 지정하지 않는다.
        var dialog = new CRecipeConfirmDialog("프로그램 초기화 실패", message, "확인 후 종료")
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        dialog.ContentRendered += (_, _) => onRendered();
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        Grid.SetColumnSpan(dialog.ConfirmButton, 3);
        dialog.ShowDialog();
    }

    public static EN_REVIEW_RESUME_CHOICE ShowReviewResumeChoice(string message)
    {
        var dialog = new CRecipeConfirmDialog("미완료 Review 확인", message, "이어서 검사", useDangerStyle: false)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.CancelButton.Content = "처음부터";
        var result = dialog.ShowDialog();
        if (result == true)
        {
            return EN_REVIEW_RESUME_CHOICE.Resume;
        }

        return dialog._alternateSelected ? EN_REVIEW_RESUME_CHOICE.Restart : EN_REVIEW_RESUME_CHOICE.Cancel;
    }

    public static EN_REVIEW_RESUME_CHOICE ShowFineRetryChoice(string message)
    {
        var dialog = CreateFineRetryChoice(message);
        var result = dialog.ShowDialog();
        return result == true ? EN_REVIEW_RESUME_CHOICE.Resume : dialog._alternateSelected ? EN_REVIEW_RESUME_CHOICE.Restart : EN_REVIEW_RESUME_CHOICE.Cancel;
    }

    public static EN_DEFAULT_RESTART_CHOICE ShowDefaultRestartChoice(string message)
    {
        var dialog = CreateDefaultRestartChoice(message);
        var result = dialog.ShowDialog();
        return result == true ? EN_DEFAULT_RESTART_CHOICE.InspectionFromStart : dialog._alternateSelected ? EN_DEFAULT_RESTART_CHOICE.AllFromStart : EN_DEFAULT_RESTART_CHOICE.Cancel;
    }

    internal static CRecipeConfirmDialog CreateDefaultRestartChoice(string message)
    {
        var owner = Application.Current?.MainWindow;
        var dialog = new CRecipeConfirmDialog("Default 전체 실행 재시작", message, "검사부터 다시", useDangerStyle: false);
        if (owner is not null) dialog.Owner = owner;
        dialog.CancelButton.Content = "처음부터";
        dialog.AbortGap.Width = new GridLength(12);
        dialog.AbortColumn.Width = new GridLength(1, GridUnitType.Star);
        dialog.AbortButton.Visibility = Visibility.Visible;
        return dialog;
    }

    internal static CRecipeConfirmDialog CreateFineRetryChoice(string message)
    {
        var owner = Application.Current?.MainWindow;
        var dialog = new CRecipeConfirmDialog("FINE NG 재검사", message, "NG 라인부터", useDangerStyle: false);
        if (owner is not null)
            dialog.Owner = owner;
        dialog.CancelButton.Content = "처음부터";
        return dialog;
    }

    private static void ShowMessage(string title, string message, bool useDangerStyle, Window? owner)
    {
        var dialog = new CRecipeConfirmDialog(title, message, "확인", useDangerStyle)
        {
            Owner = owner ?? Application.Current?.MainWindow
        };
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        Grid.SetColumnSpan(dialog.ConfirmButton, 3);
        dialog.ShowDialog();
    }

    internal static CRecipeConfirmDialog CreateOffsetApplyConfirmation(string calculationMethod, bool accumulate)
    {
        var mode = accumulate ? "누적" : "갱신";
        var dialog = new CRecipeConfirmDialog("OFFSET 적용", "", "적용", useDangerStyle: false);
        dialog.MessageText.Inlines.Clear();
        var methods = new Run($"계산 방식: {calculationMethod}\n적용 방식: {mode}")
        {
            FontWeight = FontWeights.Bold,
            FontSize = 18
        };
        methods.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
        dialog.MessageText.Inlines.Add(methods);
        dialog.MessageText.Inlines.Add(new Run("\n\n"));
        dialog.MessageText.Inlines.Add(new Run(accumulate
            ? "기존 OFFSET에 현재 계산된 값을 더하여 누적합니다."
            : "계산 대상 SHOT의 기존 OFFSET만 현재 미리보기 값으로 덮어씁니다.\n나머지 SHOT의 기존 OFFSET은 유지합니다.")
        {
            Foreground = Brushes.Red,
            FontWeight = FontWeights.SemiBold,
            FontSize = 16
        });
        dialog.MessageText.Inlines.Add(new Run("\n\n현재 미리보기 값을 새 Review Offset으로 적용하시겠습니까?"));
        return dialog;
    }

    public CRecipeConfirmDialog(string title, string message, string confirmText = "확인", bool useDangerStyle = true)
    {
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 40);
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        if (!useDangerStyle)
        {
            ConfirmButton.SetResourceReference(Control.BackgroundProperty, "ButtonSuccessBrush");
            ConfirmButton.SetResourceReference(Control.BorderBrushProperty, "ButtonSuccessBorderBrush");
        }

        ConfirmButton.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            _alternateSelected = false;
            DialogResult = false;
        }
    }

    private void OnConfirmClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        _alternateSelected = true;
        DialogResult = false;
    }

    private void OnAbortClicked(object sender, RoutedEventArgs e)
    {
        _alternateSelected = false;
        DialogResult = false;
    }
}

public enum EN_REVIEW_RESUME_CHOICE
{
    Cancel,
    Resume,
    Restart
}
