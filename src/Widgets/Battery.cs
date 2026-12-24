using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- battery ----

    private static FrameworkElement Battery()
    {
        var box = new Viewbox { Margin = new Thickness(14) };
        (byte, byte, byte) shown = default;
        // Looked at often, so pulling the cable shows at once; drawn again only when something changed.
        Live(box, 2, () =>
        {
            if (!GetSystemPowerStatus(out var power)) power = new PowerStatus { AC = 255, Flag = 255, Percent = 255 };
            if (box.Child is not null && shown == (power.AC, power.Flag, power.Percent)) return;
            shown = (power.AC, power.Flag, power.Percent);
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
            var number = Look.Label(power.Percent <= 100 ? $"{power.Percent}%" : power.AC == 1 ? "AC" : "—", 16);
            middle.Children.Add(number);
            if (PowerWords(power.AC, power.Flag, power.Percent) is { Length: > 0 } words) middle.Children.Add(Look.Label(words, 7));
            ring.Children.Add(middle);
            box.Child = ring;
        });
        return box;
    }

    // Plugged in is not the same as charging: a full or held battery takes nothing from the cable.
    internal static string PowerWords(byte ac, byte flag, byte percent)
    {
        if (flag == 255 || (flag & 128) != 0) return ""; // unknown, or no battery to speak of
        if (ac == 0) return "on battery";
        if (ac != 1) return "";
        return (flag & 8) != 0 ? "charging" : percent == 100 ? "full" : "plugged in";
    }

    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte AC, Flag, Percent, Saver; public int Life, FullLife; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
}
