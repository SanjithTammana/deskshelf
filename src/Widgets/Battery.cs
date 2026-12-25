using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- battery ----

    private static FrameworkElement Battery()
    {
        var root = new Grid();
        var shown = "";
        IReadOnlyList<BtDevice> others = Array.Empty<BtDevice>();
        var (asking, failed) = (false, false);
        var (askedAt, heardAt) = (0L, 0L);
        Action draw = () => { };

        // Two tiles wide or more has room for what else runs on a battery.
        bool Wide() => root.ActualWidth >= 150;

        async void Ask()
        {
            if (asking) return;
            asking = true;
            askedAt = Environment.TickCount64;
            try
            {
                var state = await BluetoothDevices.Read().WaitAsync(Patience);
                others = state.On != true ? Array.Empty<BtDevice>()
                    : state.Paired.Where(d => d.Connected && d.Battery is >= 0 and <= 100).ToList();
                (heardAt, failed) = (Environment.TickCount64, false);
            }
            catch (Exception e)
            {
                others = Array.Empty<BtDevice>();
                if (!failed) Log.Write($"bluetooth: {e.GetType().Name} {e.HResult:X8}");
                failed = true;
            }
            asking = false;
            draw();
        }

        draw = () =>
        {
            if (!GetSystemPowerStatus(out var power)) power = new PowerStatus { AC = 255, Flag = 255, Percent = 255 };
            // A reading that has not been renewed is not news: better no percentage than an old one.
            if (Environment.TickCount64 - heardAt > 15_000) others = Array.Empty<BtDevice>();
            // Three fit beside the computer: the emptiest matter most, and they stay in the order listed.
            var lowest = others.OrderBy(d => d.Battery).Take(3).ToHashSet();
            var devices = Wide() ? others.Where(lowest.Contains).ToList() : new List<BtDevice>();
            var tall = root.ActualHeight >= 150;
            var now = $"{power.AC}|{power.Flag}|{power.Percent}|{tall}|{string.Join("|", devices.Select(d => $"{d.Name}:{d.Battery}"))}";
            if (now == shown) return;
            shown = now;
            root.Children.Clear();

            var level = power.Percent > 100 ? 1 : power.Percent / 100.0;
            var number = power.Percent <= 100 ? $"{power.Percent}%" : power.AC == 1 ? "AC" : "—";
            var words = PowerWords(power.AC, power.Flag, power.Percent);
            if (devices.Count == 0)
            {
                root.Children.Add(new Viewbox { Margin = new Thickness(14), Child = Ring(level, number, 16, words) });
                return;
            }

            var count = devices.Count + 1;
            var cells = new UniformGrid
            {
                Columns = tall ? 2 : count, Rows = tall && count > 2 ? 2 : 1,
                Margin = new Thickness(6), VerticalAlignment = tall && count <= 2 ? VerticalAlignment.Center : VerticalAlignment.Stretch
            };
            var across = tall ? 56 : count > 3 ? 40 : 46;
            void Cell(double part, string value, string name, string under)
            {
                var cell = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 1, 0) };
                cell.Children.Add(new Viewbox { Width = across, Height = across, Child = Ring(part, value, 20, "") });
                foreach (var (text, fill) in new[] { (name, Look.Ink), (under, Look.Dim) })
                {
                    if (text.Length == 0) continue;
                    var line = Look.Text(text, 7.5, fill);
                    (line.HorizontalAlignment, line.ToolTip) = (HorizontalAlignment.Center, text);
                    cell.Children.Add(line);
                }
                cells.Children.Add(cell);
            }
            Cell(level, number, "This PC", words);
            foreach (var device in devices)
                Cell(device.Battery!.Value / 100.0, $"{device.Battery}%", BluetoothDevices.Clean(device.Name), "");
            root.Children.Add(cells);
        };

        root.SizeChanged += (_, _) =>
        {
            if (Wide() && askedAt == 0) Ask();
            draw();
        };
        // Back after being away: what was connected then says nothing about now.
        Left(root, () => (others, askedAt) = (Array.Empty<BtDevice>(), 0));
        // Looked at often, so pulling the cable shows at once; drawn again only when something changed.
        Live(root, 2, () =>
        {
            draw();
            if (Wide() && (askedAt == 0 || Environment.TickCount64 - askedAt >= 5_000)) Ask();
        });
        return root;
    }

    private static FrameworkElement Ring(double level, string number, double size, string words)
    {
        var ring = new Grid { Width = 80, Height = 80 };
        for (var i = 0; i < 28; i++)
        {
            var a = i / 28.0 * 2 * Math.PI;
            var dot = new Ellipse { Width = 5, Height = 5, Fill = i < Math.Round(level * 28) ? (level <= 0.2 ? Look.Red : Look.Ink) : Look.Faint, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            dot.Margin = new Thickness(37.5 + 36 * Math.Sin(a), 37.5 - 36 * Math.Cos(a), 0, 0);
            ring.Children.Add(dot);
        }
        var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        middle.Children.Add(Look.Label(number, size));
        if (words.Length > 0) middle.Children.Add(Look.Label(words, 7));
        ring.Children.Add(middle);
        return ring;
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
