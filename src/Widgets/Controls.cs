using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

internal static partial class Widgets
{
    private static FrameworkElement Controls(Tile t) => new Grid();

    private static IEnumerable<(string Text, Action Run)> ControlsMenu(Tile t, Action changed) => Array.Empty<(string, Action)>();
}
