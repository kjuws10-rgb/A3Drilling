using System.Windows.Controls;

namespace Drilling.UI.Views;

public partial class CMainProtectWindowView : UserControl
{
    public CMainProtectWindowView() => InitializeComponent();

    private async void OnCountClick(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is Drilling.UI.Menu.Menus.CMainProtectWindowPanel panel)
            await panel.CountOnce();
    }
}
