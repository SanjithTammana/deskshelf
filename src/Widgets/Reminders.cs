using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

internal static partial class Widgets
{
    private static FrameworkElement Reminders(Tile t, Action changed) => new Grid();

    private static IEnumerable<(string Text, Action Run)> RemindersMenu(Tile t, Action changed) => Array.Empty<(string, Action)>();
}
