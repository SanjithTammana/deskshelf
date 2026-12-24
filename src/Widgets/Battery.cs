using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- battery ----

    private static FrameworkElement Battery(Tile t)
    {
        var box = new Viewbox { Margin = new Thickness(14) };
        Live(box, 20, () =>
        {
            GetSystemPowerStatus(out var power);
            var level = power.Percent > 100 ? 1 : power.Percent / 100.0;
            var ring = new Grid { Width = 80, Height = 80 };
            for (var i = 0; i < 28; i++)
            {
                var a = i / 28.0 * 2 * Math.PI;
                var dot = new Ellipse { Width = 5, Height = 5, Fill = i < Math.Round(level * 28) ? (level <= 0.2 ? Look.Red : Look.Ink) : Look.Faint, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                dot.Margin = new Thickness(37.5 + 36 * Math.Sin(a), 37.5 - 36 * Math.Cos(a), 0, 0);
                ring.Children.Add(dot);
            }
            var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var number = Look.Label(power.Percent > 100 ? "AC" : $"{power.Percent}%", 16);
            middle.Children.Add(number);
            if (power.AC == 1) middle.Children.Add(Look.Label("charging", 7));
            ring.Children.Add(middle);
            box.Child = ring;
        });
        return box;
    }

    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte AC, Flag, Percent, Saver; public int Life, FullLife; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
}
