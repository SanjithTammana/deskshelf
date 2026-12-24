using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

internal static partial class Widgets
{
    private static FrameworkElement Countdown(Tile t, Action changed) => new Grid();

    private static IEnumerable<(string Text, Action Run)> CountdownMenu(Tile t, Action changed) => Array.Empty<(string, Action)>();
}
