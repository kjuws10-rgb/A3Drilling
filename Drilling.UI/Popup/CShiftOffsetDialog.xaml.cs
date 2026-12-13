using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Drilling.UI.Popup;
public partial class CShiftOffsetDialog : Window
{
    private readonly Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> _headRowsProvider;
    private readonly Func<double, double, string?> _validateApply;
    private readonly Func<bool, double, double, (double X, double Y)> _totalProvider;
    private bool _isLoading = true;
    public CShiftOffsetDialog(
        string shiftOffsetX, 
        string shiftOffsetY, 
        Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> headRowsProvider, 
        Func<double, double, string?> validateApply,
        bool isRelative = false,
        Func<bool, double, double, (double X, double Y)>? totalProvider = null
    )
    {
        _headRowsProvider = headRowsProvider ?? throw new ArgumentNullException(nameof(headRowsProvider));
        _validateApply = validateApply ?? throw new ArgumentNullException(nameof(validateApply));
        _totalProvider = totalProvider ?? ((_, x, y) => (x, y));
        InitializeComponent();
        ShiftXTextBox.Text = shiftOffsetX;
        ShiftYTextBox.Text = shiftOffsetY;
        AbsModeRadio.IsChecked = !isRelative;
        RelModeRadio.IsChecked = isRelative;
        _isLoading = false;
        DataObject.AddPastingHandler(ShiftXTextBox, NumericTextBoxPasting);
        DataObject.AddPastingHandler(ShiftYTextBox, NumericTextBoxPasting);
        Loaded += (_, _) =>
        {
            RefreshPreview();
            ShiftXTextBox.Focus();
            ShiftXTextBox.SelectAll();
        };
    }

    public string ResultShiftOffsetX { get; private set; } = "0";
    public string ResultShiftOffsetY { get; private set; } = "0";
    public bool ResultIsRelative { get; private set; }

    private void OnShiftInputChanged(object sender, TextChangedEventArgs e)
    {
        RefreshPreview();
    }

    private void OnShiftModeChanged(object sender, RoutedEventArgs e) => RefreshPreview();

    private void RefreshPreview()
    {
        if (_isLoading || ShiftXTextBox is null || ShiftYTextBox is null || AbsModeRadio is null ||
            RelModeRadio is null || ApplyButton is null || ModeDescriptionText is null || StatusText is null ||
            HeadRowsControl is null || PreviewCanvas is null || PreviewCaptionText is null) return;
        var relative = RelModeRadio.IsChecked == true;
        ModeDescriptionText.Text = relative
            ? "REL: Add this input to the previous applied total for each run."
            : "ABS: Use this fixed total from the original for every run.";
        if (!TryReadInputs(out var inputX, out var inputY, out var error) ||
            !TryResolveTotal(relative, inputX, inputY, out var totalX, out var totalY, out error))
        {
            ShowPreviewError(error);
            return;
        }
        try
        {
            HeadRowsControl.ItemsSource = _headRowsProvider(totalX, totalY);
            DrawPreview(totalX, totalY, isValid: true);
            StatusText.Text = $"{(relative ? "REL" : "ABS")} input: X {FormatPreview(inputX)} / Y {FormatPreview(inputY)} mm";
            ApplyButton.IsEnabled = true;
        }
        catch (Exception errorValue)
        {
            ShowPreviewError($"Shift preview unavailable: {errorValue.Message}");
        }
    }

    private bool TryResolveTotal(bool relative, double inputX, double inputY, out double totalX, out double totalY, out string error)
    {
        totalX = totalY = 0.0;
        error = "";
        try
        {
            // @보호 [수동MOF] 계산 - root의 예정 total만 읽으며 설정/Apply/취소에서 누적값을 소비하지 않는다.
            var total = _totalProvider(relative, inputX, inputY);
            if (!double.IsFinite(total.X) || !double.IsFinite(total.Y))
            {
                error = "Next total is outside the finite numeric range. Check the input and previous total.";
                return false;
            }
            totalX = total.X; totalY = total.Y;
            return true;
        }
        catch (Exception errorValue)
        {
            error = $"Next total unavailable: {errorValue.Message}";
            return false;
        }
    }

    private void ShowPreviewError(string error)
    {
        StatusText.Text = error;
        ApplyButton.IsEnabled = false;
        HeadRowsControl.ItemsSource = Array.Empty<ST_SHIFT_OFFSET_HEAD_ROW>();
        PreviewCanvas.Children.Clear();
        PreviewCaptionText.Text = "Next total from original: unavailable";
    }

    private bool TryReadInputs(out double shiftX, out double shiftY, out string error)
    {
        error = "";
        if (!TryParseFinite(ShiftXTextBox.Text, out shiftX))
        {
            shiftY = 0.0;
            error = "SHIFT OFFSET X 값을 확인하세요.";
            return false;
        }

        if (!TryParseFinite(ShiftYTextBox.Text, out shiftY))
        {
            error = "SHIFT OFFSET Y 값을 확인하세요.";
            return false;
        }
        // @보호 [수동MOF] 조건동결 - 미리보기와 Apply 모두 실제 요청과 같은 소수 6자리 입력을 사용한다.
        if (!TryParseFinite(Format(shiftX), out shiftX) || !TryParseFinite(Format(shiftY), out shiftY))
        {
            error = "Shift input is outside the supported six-decimal range.";
            return false;
        }
        return true;
    }

    private static bool TryParseFinite(string? text, out double value)
    {
        return double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private void DrawPreview(double shiftX, double shiftY, bool isValid)
    {
        PreviewCanvas.Children.Clear();
        var width = PreviewCanvas.ActualWidth > 0 ? PreviewCanvas.ActualWidth : 360.0;
        var height = PreviewCanvas.ActualHeight > 0 ? PreviewCanvas.ActualHeight : 220.0;
        var gridBrush = (Brush)FindResource("PanelBorderBrush");
        var beforeBrush = (Brush)FindResource("TextSecondaryBrush");
        var afterBrush = (Brush)FindResource("StatusReadyBrush");
        var textBrush = (Brush)FindResource("TextSecondaryBrush");
        var originX = width * 0.46;
        var originY = height * 0.55;

        if (isValid)
        {
            var hasShift = Math.Abs(shiftX) >= 0.000001 || Math.Abs(shiftY) >= 0.000001;
            var dx = 0.0;
            var dy = 0.0;
            if (hasShift)
            {
                // @보호 [수동MOF] 계산 - 큰 total의 제곱 오버플로를 피하려고 단위 방향을 먼저 구한다.
                var scale = Math.Max(Math.Abs(shiftX), Math.Abs(shiftY));
                var normalizedX = shiftX / scale;
                var normalizedY = shiftY / scale;
                var normalizedLength = Math.Sqrt(normalizedX * normalizedX + normalizedY * normalizedY);
                var displayLength = scale >= 82.0 / 45.0 ? 82.0 : Math.Clamp(scale * normalizedLength * 45.0, 24.0, 82.0);
                dx = normalizedX / normalizedLength * displayLength;
                dy = -normalizedY / normalizedLength * displayLength;
            }

            AddPoint(originX, originY, 11.0, beforeBrush, Brushes.Transparent, 2.0);
            if (hasShift)
            {
                var afterX = originX + dx;
                var afterY = originY + dy;
                var beforeLabelX = dx >= 0.0 ? originX - 66.0 : originX + 16.0;
                var afterLabelX = dx >= 0.0 ? afterX + 14.0 : afterX - 62.0;
                var beforeLabelY = dy >= 0.0 ? originY - 28.0 : originY + 12.0;
                var afterLabelY = dy >= 0.0 ? afterY + 12.0 : afterY - 28.0;

                AddArrow(originX, originY, afterX, afterY, afterBrush);
                AddPoint(afterX, afterY, 12.0, afterBrush, afterBrush, 2.0);
                AddText("ORIGINAL", Math.Clamp(beforeLabelX, 8.0, width - 64.0), Math.Clamp(beforeLabelY, 8.0, height - 32.0), beforeBrush);
                AddText("NEXT", Math.Clamp(afterLabelX, 8.0, width - 58.0), Math.Clamp(afterLabelY, 8.0, height - 32.0), afterBrush);
            }
            else
            {
                AddPoint(originX, originY, 6.0, afterBrush, afterBrush, 1.0);
                AddText("ORIGINAL", originX - 66.0, originY + 10.0, beforeBrush);
                AddText("NEXT", originX + 14.0, originY - 26.0, afterBrush);
            }
        }

        AddLine(24, height - 26, width - 24, height - 26, gridBrush);
        AddLine(24, height - 26, 24, 24, gridBrush);
        AddText("Design X", width - 78, height - 22, textBrush);
        AddText("Design Y", 8, 28, textBrush);
        PreviewCaptionText.Text = isValid ? $"Next total from original: X {FormatPreview(shiftX)} mm / Y {FormatPreview(shiftY)} mm" : "Check the input values.";
    }

    private void AddPoint(double centerX, double centerY, double diameter, Brush fill, Brush stroke, double strokeThickness)
    {
        var point = new Ellipse
        {
            Width = diameter,
            Height = diameter,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = strokeThickness
        };
        Canvas.SetLeft(point, centerX - (diameter / 2.0));
        Canvas.SetTop(point, centerY - (diameter / 2.0));
        PreviewCanvas.Children.Add(point);
    }

    private void AddLine(double x1, double y1, double x2, double y2, Brush stroke, double thickness = 1.0)
    {
        PreviewCanvas.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = stroke, StrokeThickness = thickness });
    }

    private void AddArrow(double x1, double y1, double x2, double y2, Brush stroke)
    {
        var angle = Math.Atan2(y2 - y1, x2 - x1);
        const double pointRadius = 7.0;
        var startX = x1 + Math.Cos(angle) * pointRadius;
        var startY = y1 + Math.Sin(angle) * pointRadius;
        var endX = x2 - Math.Cos(angle) * pointRadius;
        var endY = y2 - Math.Sin(angle) * pointRadius;
        AddLine(startX, startY, endX, endY, stroke, 2.0);
        const double length = 9.0;
        var left = angle + Math.PI * 0.82;
        var right = angle - Math.PI * 0.82;
        AddLine(endX, endY, endX + Math.Cos(left) * length, endY + Math.Sin(left) * length, stroke, 2.0);
        AddLine(endX, endY, endX + Math.Cos(right) * length, endY + Math.Sin(right) * length, stroke, 2.0);
    }

    private void AddText(string text, double x, double y, Brush foreground)
    {
        var label = new TextBlock
        {
            Text = text,
            Foreground = foreground,
            FontSize = 12.0,
            FontWeight = FontWeights.SemiBold
        };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        PreviewCanvas.Children.Add(label);
    }

    private void NumericTextBoxPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        e.Handled = !IsValidNumericInput(CreateProspectiveValue(textBox, e.Text));
    }

    private void NumericTextBoxPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox textBox || !e.DataObject.GetDataPresent(DataFormats.UnicodeText) || e.DataObject.GetData(DataFormats.UnicodeText)is not string pastedText || !IsValidNumericInput(CreateProspectiveValue(textBox, pastedText)))
        {
            e.CancelCommand();
        }
    }

    private static string CreateProspectiveValue(TextBox textBox, string input)
    {
        var text = textBox.Text ?? "";
        var start = Math.Clamp(textBox.SelectionStart, 0, text.Length);
        var length = Math.Clamp(textBox.SelectionLength, 0, text.Length - start);
        return text.Remove(start, length).Insert(start, input);
    }

    private static bool IsValidNumericInput(string value)
    {
        if (value.Length == 0 || value == "-")
        {
            return true;
        }

        var unsigned = value[0] == '-' ? value[1..] : value;
        var decimalPointCount = 0;
        foreach (var character in unsigned)
        {
            if (char.IsDigit(character))
            {
                continue;
            }

            if (character == '.' && ++decimalPointCount == 1)
            {
                continue;
            }

            return false;
        }

        return unsigned.Length > 0;
    }

    private void OnApplyClicked(object sender, RoutedEventArgs e)
    {
        var relative = RelModeRadio.IsChecked == true;
        if (!TryReadInputs(out var inputX, out var inputY, out var error) ||
            !TryResolveTotal(relative, inputX, inputY, out var totalX, out var totalY, out error))
        {
            ShowPreviewError(error);
            MessageBox.Show(this, error, "입력값 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            var rows = _headRowsProvider(totalX, totalY);
            var validationMessage = _validateApply(totalX, totalY);
            if (!string.IsNullOrWhiteSpace(validationMessage))
            {
                StatusText.Text = validationMessage;
                ApplyButton.IsEnabled = false;
                MessageBox.Show(this, validationMessage, "Shift Offset 적용 불가", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            HeadRowsControl.ItemsSource = rows;
            DrawPreview(totalX, totalY, isValid: true);
            ResultShiftOffsetX = Format(inputX);
            ResultShiftOffsetY = Format(inputY);
            ResultIsRelative = relative;
            DialogResult = true;
        }
        catch (Exception errorValue)
        {
            ShowPreviewError($"Shift apply unavailable: {errorValue.Message}");
            MessageBox.Show(this, StatusText.Text, "Shift Offset 적용 불가", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }

    private static string Format(double value)
    {
        return value.ToString("0.######", CultureInfo.InvariantCulture);
    }

    private static string FormatPreview(double value)
    {
        var text = Format(value);
        return text.Length <= 20 ? text : value.ToString("G6", CultureInfo.InvariantCulture);
    }
}

public sealed record ST_SHIFT_OFFSET_HEAD_ROW(int HeadNo, string HeadName, string ScannerGx, string ScannerGy);
