using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Drilling.Common.Managers;

namespace Drilling.UI.Popup;
public partial class CValueInputDialog : Window
{
    private readonly EN_RECIPE_DATA_TYPE _dataType;
    private readonly double _min;
    private readonly double _max;
    private readonly bool _pairedCoordinates;
    private TextBox? _keypadInput;

    private TextBox KeypadInput => _keypadInput ?? ValueTextBox;

    public CValueInputDialog(string parameter, string value, EN_RECIPE_DATA_TYPE dataType, double min, double max)
    {
        InitializeComponent();
        _dataType = dataType;
        _min = min;
        _max = max;
        PromptText.Text = parameter;
        ValueTextBox.Text = value;
        RangeText.Text = dataType switch
        {
            EN_RECIPE_DATA_TYPE.String => "String input",
            EN_RECIPE_DATA_TYPE.Double when max == double.MaxValue => $"{min.ToString(CultureInfo.InvariantCulture)} 이상",
            EN_RECIPE_DATA_TYPE.Int or EN_RECIPE_DATA_TYPE.Double when max > min => $"Range: {min.ToString(CultureInfo.InvariantCulture)} ~ {max.ToString(CultureInfo.InvariantCulture)}",
            _ => "Numeric input"
        };
        DataObject.AddPastingHandler(ValueTextBox, ValueTextBoxPasting);
        BuildKeys();
        Loaded += (_, _) =>
        {
            ValueTextBox.Focus();
            ValueTextBox.SelectAll();
        };
    }

    internal CValueInputDialog(string prompt, string x, string y)
        : this(prompt, x, EN_RECIPE_DATA_TYPE.Double, 0, 0)
    {
        _pairedCoordinates = true;
        Title = "결과값 수기 입력";
        XLabel.Visibility = Visibility.Visible;
        ValueTextBox.Margin = new Thickness(0, 4, 0, 8);
        FirstInputPanel.Margin = new Thickness(0, 0, 6, 0);
        SecondInputColumn.Width = new GridLength(1, GridUnitType.Star);
        SecondInputPanel.Visibility = Visibility.Visible;
        YValueTextBox.Text = y;
        RangeText.Visibility = Visibility.Collapsed;
        DataObject.AddPastingHandler(YValueTextBox, ValueTextBoxPasting);
        foreach (var input in new[] { ValueTextBox, YValueTextBox })
        {
            input.GotKeyboardFocus += (_, _) =>
            {
                if (ReferenceEquals(_keypadInput, input)) return;
                _keypadInput = input;
                input.SelectAll();
            };
            // Consume only the click that changes axes. A second click can place the caret normally.
            input.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (!input.IsKeyboardFocusWithin && input.Focus())
                {
                    input.SelectAll();
                    e.Handled = true;
                }
            };
        }
    }

    internal double XResultMm => double.Parse(ValueTextBox.Text, CultureInfo.InvariantCulture);
    internal double YResultMm => double.Parse(YValueTextBox.Text, CultureInfo.InvariantCulture);

    public string ResultValue
    {
        get
        {
            return ValueTextBox.Text;
        }
    }

    private void BuildKeys()
    {
        var keys = _dataType switch
        {
            EN_RECIPE_DATA_TYPE.Int => ["7", "8", "9", "4", "5", "6", "1", "2", "3", "0", "-"],
            EN_RECIPE_DATA_TYPE.Double => ["7", "8", "9", "4", "5", "6", "1", "2", "3", "0", ".", "-"],
            _ => "1234567890QWERTYUIOPASDFGHJKLZXCVBNM_-./:".Select(value => value.ToString()).ToArray()};
        KeyGrid.Columns = _dataType == EN_RECIPE_DATA_TYPE.String ? 10 : 3;
        foreach (var key in keys)
        {
            var button = new Button
            {
                Content = key,
                Tag = key,
                Style = (Style)FindResource("KeyButton")
            };
            button.Click += KeyClick;
            KeyGrid.Children.Add(button);
        }
    }

    private void KeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key })
            return;
        var input = KeypadInput;
        // A selected value is replaced even when the first new character is '-' or '.'.
        if (_dataType != EN_RECIPE_DATA_TYPE.String && key == "-" && input.SelectionLength == 0)
        {
            input.Text = input.Text.StartsWith('-') ? input.Text[1..] : $"-{input.Text}";
            input.CaretIndex = input.Text.Length;
            return;
        }

        if (_dataType != EN_RECIPE_DATA_TYPE.String && !IsValidNumericInput(CreateProspectiveValue(input, key)))
            return;
        var insertionStart = input.SelectionStart;
        input.SelectedText = key;
        input.CaretIndex = insertionStart + key.Length;
        input.SelectionLength = 0;
    }

    private void SpaceClick(object sender, RoutedEventArgs e)
    {
        if (_dataType != EN_RECIPE_DATA_TYPE.String)
            return;
        var insertionStart = ValueTextBox.SelectionStart;
        ValueTextBox.SelectedText = " ";
        ValueTextBox.CaretIndex = insertionStart + 1;
        ValueTextBox.SelectionLength = 0;
    }

    private void BackClick(object sender, RoutedEventArgs e)
    {
        var input = KeypadInput;
        if (input.SelectionLength > 0)
        {
            input.SelectedText = "";
        }
        else if (input.CaretIndex > 0)
        {
            var caretIndex = input.CaretIndex;
            input.Text = input.Text.Remove(caretIndex - 1, 1);
            input.CaretIndex = caretIndex - 1;
        }
    }

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        KeypadInput.Clear();
    }

    private void ValueTextBoxPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_dataType == EN_RECIPE_DATA_TYPE.String)
            return;
        e.Handled = !IsValidNumericInput(CreateProspectiveValue((TextBox)sender, e.Text));
    }

    private void ValueTextBoxPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (_dataType == EN_RECIPE_DATA_TYPE.String)
            return;
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText) || e.DataObject.GetData(DataFormats.UnicodeText)is not string pastedText
            || !IsValidNumericInput(CreateProspectiveValue((TextBox)sender, pastedText)))
        {
            e.CancelCommand();
        }
    }

    private static string CreateProspectiveValue(TextBox field, string input)
    {
        var text = field.Text ?? "";
        var start = Math.Clamp(field.SelectionStart, 0, text.Length);
        var length = Math.Clamp(field.SelectionLength, 0, text.Length - start);
        return text.Remove(start, length).Insert(start, input);
    }

    private bool IsValidNumericInput(string value)
    {
        if (value.Length == 0 || value == "-")
            return true;
        var unsigned = value[0] == '-' ? value[1..] : value;
        if (_dataType == EN_RECIPE_DATA_TYPE.Int)
        {
            return unsigned.Length > 0 && unsigned.All(char.IsDigit);
        }

        var decimalPointCount = 0;
        foreach (var character in unsigned)
        {
            if (char.IsDigit(character))
                continue;
            if (character == '.' && ++decimalPointCount == 1)
                continue;
            return false;
        }

        return true;
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OkClick(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }

    private void OkClick(object sender, RoutedEventArgs e)
    {
        if (!ValidateField(ValueTextBox, _pairedCoordinates ? "X" : null)
            || (_pairedCoordinates && !ValidateField(YValueTextBox, "Y"))) return;
        DialogResult = true;
    }

    private bool ValidateField(TextBox field, string? axis)
    {
        var value = field.Text.Trim();
        if (!Validate(value, out var error))
        {
            MessageBox.Show(this, axis is null ? error : $"{axis} (mm)에 유효한 숫자를 입력해 주세요.",
                "입력값 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            field.Focus();
            field.SelectAll();
            return false;
        }

        field.Text = value;
        return true;
    }

    private bool Validate(string value, out string error)
    {
        error = "";
        if (_dataType == EN_RECIPE_DATA_TYPE.String)
            return true;
        if (_dataType == EN_RECIPE_DATA_TYPE.Int)
        {
            if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                error = "Enter a valid integer.";
                return false;
            }

            return ValidateRange(parsed, out error);
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            error = "Enter a valid number.";
            return false;
        }

        return ValidateRange(number, out error);
    }

    private bool ValidateRange(double value, out string error)
    {
        error = "";
        // MIN/MAX here are input metadata: equal bounds (including 0/0) mean no input range.
        // ATT motion limits are separate Setting values, where 0/0 permits only a 0-degree target.
        if (_max <= _min || value >= _min && value <= _max)
            return true;
        error = _max == double.MaxValue
            ? $"{_min.ToString(CultureInfo.InvariantCulture)} 이상의 값을 입력해 주세요."
            : $"Value must be between {_min.ToString(CultureInfo.InvariantCulture)} and {_max.ToString(CultureInfo.InvariantCulture)}.";
        return false;
    }
}
