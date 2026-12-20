using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace Drilling.UI.Popup;
public partial class CPasswordInputDialog : Window
{
    public CPasswordInputDialog(string password = "", string heading = "PM Password")
    {
        InitializeComponent();
        PasswordHeading.Text = heading;
        PasswordInput.Password = password;
        BuildKeys();
        Loaded += (_, _) =>
        {
            PasswordInput.Focus();
            PasswordInput.SelectAll();
        };
    }

    public string ResultPassword
    {
        get
        {
            return PasswordInput.Password;
        }
    }

    private void BuildKeys()
    {
        string SelectItem(char value)
        {
            return value.ToString();
        }

        foreach (var key in "1234567890QWERTYUIOPASDFGHJKLZXCVBNM_-./:".Select(SelectItem))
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

        var toggleCase = new Button { Content = "A/a", Style = (Style)FindResource("KeyButton") };
        toggleCase.Click += (_, _) =>
        {
            foreach (Button key in KeyGrid.Children)
            {
                if (key.Tag is not string { Length: 1 } text || !char.IsLetter(text[0]))
                    continue;
                key.Content = key.Tag = char.IsUpper(text[0]) ? text.ToLowerInvariant() : text.ToUpperInvariant();
            }
        };
        KeyGrid.Children.Add(toggleCase);
    }

    private void KeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
            Insert(key);
    }

    // Use PasswordBox's editor for both touch and keyboard input. It preserves the current
    // selection and caret without reading or rewriting the existing password on each key.
    private void Insert(string text)
    {
        PasswordInput.Focus();
        var composition = new TextComposition(InputManager.Current, PasswordInput, text);
        PasswordInput.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
        {
            RoutedEvent = TextCompositionManager.TextInputEvent
        });
    }

    private void SpaceClick(object sender, RoutedEventArgs e) => Insert(" ");

    private void BackClick(object sender, RoutedEventArgs e) =>
        EditingCommands.Backspace.Execute(null, PasswordInput);

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        PasswordInput.Clear();
        PasswordInput.Focus();
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            DialogResult = true;
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }
}
