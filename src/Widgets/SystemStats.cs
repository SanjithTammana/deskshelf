using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Net.NetworkInformation;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- system ----

    private static FrameworkElement Meter(string name, double fraction, string value, int dots)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        var label = Look.Text(name, 10);
        label.Width = 34;
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);
        var number = Look.Text(value, 10);
        (number.Width, number.TextAlignment) = (38, TextAlignment.Right);
        DockPanel.SetDock(number, Dock.Right);
        row.Children.Add(number);
        var bar = new UniformGrid { Rows = 1, Columns = dots, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < dots; i++)
            bar.Children.Add(new Ellipse { Width = 4.5, Height = 4.5, Fill = i < Math.Round(fraction * dots) ? (fraction > 0.88 ? Look.Red : Look.Ink) : Look.Faint });
        row.Children.Add(bar);
        return row;
    }

    private static FrameworkElement SystemStats(Tile t)
    {
        var stack = new StackPanel { Margin = new Thickness(14, 10, 14, 10), VerticalAlignment = VerticalAlignment.Center };
        long idle = 0, busy = 0, received = 0, sent = 0;
        var last = Stopwatch.StartNew();
        var history = new Queue<double>();
        long totalDown = 0, totalUp = 0;
        var counting = false;
        void Count()
        {
            if (counting) return;
            counting = true;
            Task.Run(() =>
            {
                try
                {
                    long down = 0, up = 0;
                    foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        var s = n.GetIPStatistics();
                        down += s.BytesReceived;
                        up += s.BytesSent;
                    }
                    (totalDown, totalUp) = (down, up);
                }
                catch (NetworkInformationException) { } // an adapter went away mid-read
                finally { counting = false; }
            });
        }
        Live(stack, 1.5, () =>
        {
            GetSystemTimes(out var i, out var k, out var u);
            var (di, dt) = (i - idle, k + u - busy);
            (idle, busy) = (i, k + u);
            var cpu = dt > 0 ? Math.Clamp(1 - (double)di / dt, 0, 1) : 0;
            var memory = new MemoryStatus { Length = 64 };
            GlobalMemoryStatusEx(ref memory);
            var dots = t.W > 2 ? 30 : 13;
            stack.Children.Clear();
            stack.Children.Add(Meter("CPU", cpu, $"{cpu:P0}".Replace(" ", ""), dots));
            stack.Children.Add(Meter("RAM", memory.Load / 100.0, $"{memory.Load}%", dots));
            if (t.H < 2) return;
            try
            {
                var drive = new DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory)!);
                var used = 1 - (double)drive.AvailableFreeSpace / drive.TotalSize;
                stack.Children.Add(Meter("SSD", used, $"{used:P0}".Replace(" ", ""), dots));
            }
            catch (IOException) { }
            Count();
            var (down, up) = (totalDown, totalUp);
            var seconds = Math.Max(0.1, last.Elapsed.TotalSeconds);
            last.Restart();
            var (rx, tx) = (received == 0 ? 0 : Math.Max(0, down - received) / seconds, sent == 0 ? 0 : Math.Max(0, up - sent) / seconds);
            (received, sent) = (down, up);
            var net = Look.Text($"NET  ↓ {Rate(rx)}   ↑ {Rate(tx)}", 10);
            net.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(net);
            if (t.W < 4) return;
            history.Enqueue(cpu);
            while (history.Count > 60) history.Dequeue();
            var chart = new Canvas { Height = 34, Margin = new Thickness(0, 8, 0, 0) };
            var x = 0;
            foreach (var v in history)
            {
                var bar = new Rectangle { Width = 4, Height = Math.Max(2, v * 34), Fill = Look.Dim, RadiusX = 2, RadiusY = 2 };
                Canvas.SetLeft(bar, x++ * 6);
                Canvas.SetBottom(bar, 0);
                chart.Children.Add(bar);
            }
            stack.Children.Add(chart);
        });
        return stack;
    }

    private static string Rate(double bytes) => bytes >= 1 << 20 ? $"{bytes / (1 << 20):F1} MB/s" : $"{bytes / 1024:F0} KB/s";

    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
