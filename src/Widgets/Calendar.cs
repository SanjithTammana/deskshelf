using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- calendar ----

    private static FrameworkElement Calendar(Tile t)
    {
        var root = new DockPanel { Margin = new Thickness(10, 8, 10, 8) };
        var head = new DockPanel();
        var offset = 0;
        var today = DateTime.Today;
        Action draw = () => { };
        var title = Look.Label("", 10);
        title.MaxWidth = 200;
        Button Arrow(string glyph, int step, Dock side)
        {
            var button = Look.Button(glyph, () => { offset += step; draw(); });
            (button.BorderThickness, button.Padding) = (new Thickness(0), new Thickness(8, 0, 8, 0));
            DockPanel.SetDock(button, side);
            return button;
        }
        head.Children.Add(Arrow("‹", -1, Dock.Left));
        head.Children.Add(Arrow("›", 1, Dock.Right));
        head.Children.Add(title);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        var grid = new UniformGrid { Columns = 7, Rows = 7 };
        root.Children.Add(grid);
        draw = () =>
        {
            today = DateTime.Today;
            var month = new DateTime(today.Year, today.Month, 1).AddMonths(offset);
            title.Text = month.ToString("MMMM yyyy").ToUpperInvariant();
            grid.Children.Clear();
            foreach (var d in "SMTWTFS") grid.Children.Add(Cell(d.ToString(), Look.Dim, null));
            for (var i = 0; i < (int)month.DayOfWeek; i++) grid.Children.Add(new Border());
            for (var d = 1; d <= DateTime.DaysInMonth(month.Year, month.Month); d++)
            {
                var isToday = offset == 0 && d == today.Day;
                grid.Children.Add(Cell(d.ToString(), isToday ? Brushes.White : Look.Ink, isToday ? Look.Red : null));
            }
        };
        Live(root, 60, () => { if (DateTime.Today != today || grid.Children.Count == 0) draw(); });
        return root;

        static FrameworkElement Cell(string text, Brush fill, Brush? back)
        {
            var label = Look.Text(text, 9, fill);
            (label.HorizontalAlignment, label.TextTrimming) = (HorizontalAlignment.Center, TextTrimming.None);
            var cell = new Grid();
            if (back is not null) cell.Children.Add(new Ellipse { Width = 17, Height = 17, Fill = back });
            cell.Children.Add(label);
            return cell;
        }
    }
}
