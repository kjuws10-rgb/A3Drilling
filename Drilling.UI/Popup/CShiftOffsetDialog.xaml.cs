using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Drilling.Common.Managers;

namespace Drilling.UI.Popup;
public partial class CShiftOffsetDialog : Window
{
    private readonly Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> _headRowsProvider;
    private readonly Func<double, double, CancellationToken, Task<string?>> _validateApply;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly double? _range;
    private readonly Func<bool, double, double, (double X, double Y)> _totalProvider;
    private bool _isLoading = true;
    private bool _ready;
    public CShiftOffsetDialog(
        string shiftOffsetX, 
        string shiftOffsetY, 
        Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> headRowsProvider, 
        Func<double, double, string?> validateApply,
        double? range
    ) : this(shiftOffsetX, shiftOffsetY, headRowsProvider, (x, y, _) => Task.FromResult(validateApply(x, y)), range, null)
    {
    }

    public CShiftOffsetDialog(string shiftOffsetX, string shiftOffsetY,
        Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> headRowsProvider,
        Func<double, double, string?> validateApply, double? range, bool isRelative,
        Func<bool, double, double, (double X, double Y)> totalProvider)
        : this(shiftOffsetX, shiftOffsetY, headRowsProvider, (x, y, _) => Task.FromResult(validateApply(x, y)),
            range, null, isRelative, totalProvider)
    {
    }

    internal CShiftOffsetDialog(
        string shiftOffsetX,
        string shiftOffsetY,
        Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> headRowsProvider,
        Func<double, double, CancellationToken, Task<string?>> validateApply,
        double? range,
        Func<CancellationToken, Task>? loadOffsets)
        : this(shiftOffsetX, shiftOffsetY, headRowsProvider, validateApply, range, loadOffsets, false, null)
    {
    }

    internal CShiftOffsetDialog(string shiftOffsetX, string shiftOffsetY,
        Func<double, double, IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW>> headRowsProvider,
        Func<double, double, CancellationToken, Task<string?>> validateApply,
        double? range, Func<CancellationToken, Task>? loadOffsets, bool isRelative,
        Func<bool, double, double, (double X, double Y)>? totalProvider)
    {
        _totalProvider = totalProvider ?? ((_, x, y) => (x, y));
        _ready = loadOffsets is null;
        InitializeComponent();
        RelModeRadio.IsEnabled = totalProvider is not null;
        RelModeRadio.IsChecked = isRelative && RelModeRadio.IsEnabled;
        AbsModeRadio.IsChecked = !isRelative || !RelModeRadio.IsEnabled;
        _headRowsProvider = headRowsProvider;
        _validateApply = validateApply;
        _range = range;
        ShowRange(range);
        _isLoading = true;
        ShiftXTextBox.Text = shiftOffsetX;
        ShiftYTextBox.Text = shiftOffsetY;
        _isLoading = false;
        DataObject.AddPastingHandler(ShiftXTextBox, NumericTextBoxPasting);
        DataObject.AddPastingHandler(ShiftYTextBox, NumericTextBoxPasting);
        if (loadOffsets is not null)
        {
            ApplyButton.IsEnabled = false;
            ApplyButton.Content = "불러오는 중…";
        }
        Loaded += OnLoaded;
        async void OnLoaded(object sender, RoutedEventArgs args)
        {
            Loaded -= OnLoaded;
            if (_lifetime.IsCancellationRequested)
                return;
            RefreshPreview();
            ShiftXTextBox.Focus();
            ShiftXTextBox.SelectAll();
            if (loadOffsets is null)
                return;

            var token = _lifetime.Token;
            try
            {
                await loadOffsets(token);
                if (token.IsCancellationRequested)
                    return;
                ApplyButton.Content = "APPLY";
                _ready = true;
                RefreshPreview();
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                    return;
                CRecipeConfirmDialog.ShowWarning("Shift Offset 설정 실패", ex.Message, this);
                if (!token.IsCancellationRequested)
                    DialogResult = false;
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    public bool ResultIsRelative { get; private set; }
    public string ResultShiftOffsetX { get; private set; } = "0";
    public string ResultShiftOffsetY { get; private set; } = "0";

    private void ShowRange(double? range)
    {
        static Run Limit(string text)
        {
            var number = new Run(text) { FontWeight = FontWeights.Bold, FontSize = 16 };
            number.SetResourceReference(TextElement.ForegroundProperty, "RangeLimitTextBrush");
            return number;
        }

        var line = RangeText.Inlines;
        if (range is null)
        {
            line.Add("Manual MOF 설계좌표 기준 · X, Y ");
            line.Add(Limit("범위 제한 없음"));
            line.Add(" · SHOT은 Glass 영역 안에 있어야 합니다.");
            return;
        }

        if (range == 0)
        {
            line.Add("Manual MOF 설계좌표 기준 · X와 Y 모두 ");
            line.Add(Limit("0"));
            line.Add(" mm만 입력할 수 있습니다.");
            return;
        }

        var value = range.Value.ToString(CultureInfo.InvariantCulture);
        line.Add("Manual MOF 설계좌표 기준 · X, Y 각각 ");
        line.Add(Limit("−" + value));
        line.Add(" ~ ");
        line.Add(Limit("+" + value));
        line.Add(" mm까지 입력할 수 있습니다.");
    }

    private void OnShiftInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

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
            ? "REL 모드에서는 레시피의 마지막 가공 완료값에 입력값을 더합니다."
                + (_range is null ? "" : " 입력값과 누적값 모두 허용 범위 안에 있어야 합니다.")
            : "ABS 모드에서는 가공할 때마다 레시피 원점 기준으로 입력값을 적용합니다.";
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
            StatusText.Text = $"{(relative ? "REL" : "ABS")} 입력  X {Format(inputX)} / Y {Format(inputY)} mm";
            ApplyButton.IsEnabled = _ready;
        }
        catch (Exception errorValue)
        {
            ShowPreviewError($"Shift 미리보기 실패  {errorValue.Message}");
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
            if (CManualMofShiftOffset.RangeError(total.X, total.Y, _range) is { } issue)
            {
                error = "다음 가공 적용값이 범위를 벗어났습니다.\n" + issue;
                return false;
            }
            totalX = total.X; totalY = total.Y;
            return true;
        }
        catch (Exception errorValue)
        {
            error = $"적용값 계산 실패  {errorValue.Message}";
            return false;
        }
    }

    private void ShowPreviewError(string error)
    {
        StatusText.Text = error;
        ApplyButton.IsEnabled = false;
        HeadRowsControl.ItemsSource = Array.Empty<ST_SHIFT_OFFSET_HEAD_ROW>();
        PreviewCanvas.Children.Clear();
        PreviewCaptionText.Text = "다음 가공 적용값을 확인해 주세요.";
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

        if (GetRangeError(shiftX, shiftY) is { } message)
        {
            error = message;
            return false;
        }
        shiftX = RoundForApply(shiftX);
        shiftY = RoundForApply(shiftY);
        return true;
    }

    private static double RoundForApply(double value) => double.Parse(Format(value), CultureInfo.InvariantCulture);

    // @보호 [수동MOF] 입력 원값과 실제 저장될 소수 셋째 자리 값 모두 범위 안에 있어야 한다.
    private string? GetRangeError(double x, double y) =>
        CManualMofShiftOffset.RangeError(x, y, _range)
        ?? CManualMofShiftOffset.RangeError(RoundForApply(x), RoundForApply(y), _range);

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
                var magnitude = Math.Sqrt((shiftX * shiftX) + (shiftY * shiftY));
                var displayLength = Math.Clamp(magnitude * 45.0, 24.0, 82.0);
                dx = shiftX / magnitude * displayLength;
                dy = -shiftY / magnitude * displayLength;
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
                AddText("BEFORE", Math.Clamp(beforeLabelX, 8.0, width - 64.0), Math.Clamp(beforeLabelY, 8.0, height - 32.0), beforeBrush);
                AddText("AFTER", Math.Clamp(afterLabelX, 8.0, width - 58.0), Math.Clamp(afterLabelY, 8.0, height - 32.0), afterBrush);
            }
            else
            {
                AddPoint(originX, originY, 6.0, afterBrush, afterBrush, 1.0);
                AddText("BEFORE", originX - 66.0, originY + 10.0, beforeBrush);
                AddText("AFTER", originX + 14.0, originY - 26.0, afterBrush);
            }
        }

        AddLine(24, height - 26, width - 24, height - 26, gridBrush);
        AddLine(24, height - 26, 24, 24, gridBrush);
        AddText("Design X", width - 78, height - 22, textBrush);
        AddText("Design Y", 8, 28, textBrush);
        PreviewCaptionText.Text = isValid ? $"다음 가공 적용값  X {Format(shiftX)} mm / Y {Format(shiftY)} mm" : "입력값을 확인하세요.";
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

        e.Handled = !CanEnterValue(textBox, e.Text);
    }

    private void NumericTextBoxPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox textBox || !e.DataObject.GetDataPresent(DataFormats.UnicodeText) || e.DataObject.GetData(DataFormats.UnicodeText) is not string pastedText || !CanEnterValue(textBox, pastedText))
        {
            e.CancelCommand();
        }
    }

    private bool CanEnterValue(TextBox field, string input)
    {
        var text = CreateProspectiveValue(field, input);
        if (!IsValidNumericInput(text))
            return false;
        if (text is "" or "-" or "." or "-.")
            return true;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return false;

        var error = field == ShiftXTextBox ? GetRangeError(value, 0) : GetRangeError(0, value);
        if (error is null)
            return true;

        CRecipeConfirmDialog.ShowWarning("Shift Offset 범위 초과", error, this);
        field.Focus();
        field.SelectAll();
        return false;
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

    private async void OnApplyClicked(object sender, RoutedEventArgs e)
    {
        if (!ApplyButton.IsEnabled || _lifetime.IsCancellationRequested)
            return;

        var relative = RelModeRadio.IsChecked == true;
        if (!TryReadInputs(out var shiftX, out var shiftY, out var error) ||
            !TryResolveTotal(relative, shiftX, shiftY, out var totalX, out var totalY, out error))
        {
            MessageBox.Show(this, error, "입력값 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var token = _lifetime.Token;
        _ready = false;
        var allowRelative = RelModeRadio.IsEnabled;
        AbsModeRadio.IsEnabled = RelModeRadio.IsEnabled = false;
        ApplyButton.IsEnabled = ShiftXTextBox.IsEnabled = ShiftYTextBox.IsEnabled = false;
        ApplyButton.Content = "검증 중…";
        string? validationMessage;
        try
        {
            validationMessage = await _validateApply(totalX, totalY, token);
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested)
                return;
            validationMessage = string.IsNullOrWhiteSpace(ex.Message) ? "Shift Offset 설정 실패" : ex.Message;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                ApplyButton.Content = "APPLY";
                _ready = true;
                RelModeRadio.IsEnabled = allowRelative;
                AbsModeRadio.IsEnabled = true;
                ApplyButton.IsEnabled = ShiftXTextBox.IsEnabled = ShiftYTextBox.IsEnabled = true;
            }
        }

        if (token.IsCancellationRequested)
            return;
        if (!string.IsNullOrWhiteSpace(validationMessage))
        {
            MessageBox.Show(this, validationMessage, "Shift Offset 적용 불가", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultIsRelative = relative;
        ResultShiftOffsetX = Format(shiftX);
        ResultShiftOffsetY = Format(shiftY);
        DialogResult = true;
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
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}

public sealed record ST_SHIFT_OFFSET_HEAD_ROW(int HeadNo, string HeadName, string ScannerGx, string ScannerGy);
