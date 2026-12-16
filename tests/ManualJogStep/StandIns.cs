using System.Windows.Media;

namespace Drilling.UI.Menu.Menus;

// Display brushes are the only handwritten production-name stand-in. No motion or gate is stubbed here.
internal static class CStatusBrush
{
    public static Brush Simul => Brushes.Goldenrod;
    public static Brush Online => Brushes.Green;
    public static Brush Offline => Brushes.Red;
}
