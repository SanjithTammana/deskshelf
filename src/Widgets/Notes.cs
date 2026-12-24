using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- notes ----

    private static FrameworkElement Notes(Tile t, Action changed)
    {
        var root = new DockPanel { Margin = new Thickness(12, 10, 12, 10) };
        var head = Heading("Notes");
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        var box = new TextBox
        {
            Text = Option(t, "text", ""), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = Look.Mono, FontSize = 11,
            Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0)
        };
        var save = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        save.Tick += (_, _) => { save.Stop(); changed(); };
        box.TextChanged += (_, _) => { t.Options["text"] = box.Text; save.Stop(); save.Start(); };
        box.Unloaded += (_, _) => { if (save.IsEnabled) { save.Stop(); changed(); } };
        root.Children.Add(box);
        return root;
    }
}
