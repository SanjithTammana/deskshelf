using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- calendar ----

    private static FrameworkElement Calendar()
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
            var button = Look.Button(glyph, () => { offset = Math.Clamp(offset + step, -1200, 1200); draw(); });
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
            // In the same calendar and language as the day letters below, whatever the computer's are.
            title.Text = month.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture).ToUpperInvariant();
            grid.Children.Clear();
            foreach (var d in "SMTWTFS") grid.Children.Add(Cell(d.ToString(), Look.Dim, null));
            for (var i = 0; i < (int)month.DayOfWeek; i++) grid.Children.Add(new Border());
            for (var d = 1; d <= DateTime.DaysInMonth(month.Year, month.Month); d++)
            {
                var isToday = offset == 0 && d == today.Day;
                grid.Children.Add(Cell(d.ToString(), isToday ? Over(Look.Red) : Look.Ink, isToday ? Look.Red : null));
            }
        };
        // A new day brings the page back to this month.
        Live(root, 60, () => { if (DateTime.Today != today) offset = 0; else if (grid.Children.Count > 0) return; draw(); });
        return root;

        // Dark on a light accent, light on a dark one.
        static Brush Over(Brush back) => back is SolidColorBrush { Color: var c } && c.R * 0.299 + c.G * 0.587 + c.B * 0.114 > 160 ? Brushes.Black : Brushes.White;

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
