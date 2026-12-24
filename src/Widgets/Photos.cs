using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

internal static partial class Widgets
{
    private static FrameworkElement Photos(Tile t, Action changed) => new Grid();

    private static IEnumerable<(string Text, Action Run)> PhotosMenu(Tile t, Action changed) => Array.Empty<(string, Action)>();
}
