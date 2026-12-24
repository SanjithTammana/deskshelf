using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Windows.Media.Control;

namespace DeskShelf;

internal static class Widgets
{
    public sealed record Kind(string Id, string Title, (int W, int H)[] Sizes, int Default);

    public static readonly Kind[] All =
    {
        new("clock", "Clock", new[] { (1, 1), (2, 1), (2, 2), (4, 2) }, 1),
        new("system", "System", new[] { (2, 1), (2, 2), (4, 2) }, 1),
        new("tasks", "Task manager", new[] { (2, 2), (3, 2), (3, 3), (4, 4) }, 1),
        new("battery", "Battery", new[] { (1, 1), (2, 1), (2, 2) }, 0),
        new("calendar", "Calendar", new[] { (2, 2), (3, 3) }, 0),
        new("notes", "Notes", new[] { (2, 1), (2, 2), (3, 3), (4, 3) }, 1),
        new("media", "Now playing", new[] { (2, 1), (3, 1), (4, 1), (2, 2) }, 1)
    };

    public static Kind? Find(string id) => All.FirstOrDefault(k => k.Id == id);

    public static string Option(Tile t, string key, string fallback) => t.Options.TryGetValue(key, out var v) ? v : fallback;

    public static FrameworkElement Build(Tile t, Action changed) => t.Kind switch
    {
        "clock" => Clock(t),
        "system" => SystemStats(t),
        "tasks" => Tasks(t, changed),
        "battery" => Battery(t),
        "calendar" => Calendar(t),
        "notes" => Notes(t, changed),
        "media" => Media(t),
        _ => new Grid()
    };

    // Runs only while the widget is on screen.
    private static void Live(FrameworkElement element, double seconds, Action update)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { if (!Covered()) update(); };
        element.Loaded += (_, _) => { update(); timer.Start(); };
        element.Unloaded += (_, _) => timer.Stop();
        update();
    }

    // Nothing to redraw while a maximized window on the main screen hides the desktop.
    private static bool Covered()
    {
        var front = GetForegroundWindow();
        return front != IntPtr.Zero && IsZoomed(front) && MonitorFromWindow(front, 1) == MonitorFromWindow(IntPtr.Zero, 1);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);

    private static TextBlock Heading(string text)
    {
        var heading = Look.Text(text.ToUpperInvariant(), 9, Look.Dim);
        heading.Margin = new Thickness(0, 0, 0, 6);
        return heading;
    }

    // ---- clock ----

    // Our own 5 x 7 digits, drawn as dots.
    private static readonly string[] Digits =
    {
        "01110100011001110101110011000101110", "00100011000010000100001000010001110",
        "01110100010000100010001000100011111", "11111000100010000010000011000101110",
        "00010001100101010010111110001000010", "11111100001111000001000011000101110",
        "00110010001000011110100011000101110", "11111000010001000100010000100001000",
        "01110100011000101110100011000101110", "01110100011000101111000010001001100"
    };

    private static Canvas DotText(string text)
    {
        var canvas = new Canvas { Height = 35 };
        double x = 0;
        void Dot(double cx, double cy, Brush fill)
        {
            var dot = new Ellipse { Width = 4.2, Height = 4.2, Fill = fill };
            Canvas.SetLeft(dot, cx);
            Canvas.SetTop(dot, cy);
            canvas.Children.Add(dot);
        }
        foreach (var c in text)
        {
            if (c == ':') { Dot(x, 10, Look.Red); Dot(x, 20, Look.Red); x += 10; continue; }
            for (var i = 0; i < 35; i++)
                if (Digits[c - '0'][i] == '1') Dot(x + i % 5 * 5, i / 5 * 5, Look.Ink);
            x += 31;
        }
        canvas.Width = x - 6;
        return canvas;
    }

    private static FrameworkElement Dial(DateTime now)
    {
        var canvas = new Canvas { Width = 100, Height = 100 };
        Point At(double turn, double r) => new(50 + r * Math.Sin(turn * 2 * Math.PI), 50 - r * Math.Cos(turn * 2 * Math.PI));
        void Line(Point a, Point b, Brush stroke, double width) => canvas.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = stroke, StrokeThickness = width, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        for (var i = 0; i < 12; i++) Line(At(i / 12.0, i % 3 == 0 ? 39 : 44), At(i / 12.0, 48), i % 3 == 0 ? Look.Ink : Look.Dim, 2);
        Line(At(0, 0), At((now.Hour % 12 + now.Minute / 60.0) / 12, 25), Look.Ink, 5);
        Line(At(0, 0), At(now.Minute / 60.0, 36), Look.Ink, 3);
        Line(At(now.Second / 60.0 + 0.5, 10), At(now.Second / 60.0, 42), Look.Red, 1.4);
        return canvas;
    }

    private static FrameworkElement Clock(Tile t)
    {
        var face = Option(t, "face", t.W == t.H && t.W == 1 ? "Analog" : "Dots");
        var box = new Viewbox { Margin = new Thickness(t.H == 1 ? 14 : 22), Stretch = Stretch.Uniform };
        var shown = "";
        Live(box, face == "Analog" ? 1 : 2, () =>
        {
            var now = DateTime.Now;
            var time = now.ToString(Option(t, "hours", "24") == "12" ? "hh:mm" : "HH:mm", CultureInfo.InvariantCulture);
            var key = face == "Analog" ? now.ToString("HHmmss") : time;
            if (key == shown) return;
            shown = key;
            if (face == "Analog") { box.Child = Dial(now); return; }
            var stack = new StackPanel();
            FrameworkElement digits = face == "Digital" ? Look.Text(time, 46) : DotText(time);
            digits.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(digits);
            var date = Look.Label(now.ToString("ddd d MMM"), 10);
            (date.Margin, date.MaxWidth) = (new Thickness(0, 9, 0, 0), 200);
            stack.Children.Add(date);
            box.Child = stack;
        });
        return box;
    }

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

    // ---- task manager ----

    private sealed record Row(string Name, double Cpu, long Memory, int[] Ids);

    // Ending these would break the session, so they get no button.
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "DeskShelf", "csrss", "wininit", "winlogon", "services", "lsass", "dwm", "smss", "svchost", "System", "Idle",
        "fontdrvhost", "Registry", "Memory Compression", "MsMpEng", "sihost", "ctfmon", "RuntimeBroker", "audiodg"
    };

    private static FrameworkElement Tasks(Tile t, Action changed)
    {
        var root = new DockPanel { Margin = new Thickness(12, 10, 10, 8) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var rows = new StackPanel();
        var times = new Dictionary<int, TimeSpan>();
        var last = Stopwatch.StartNew();
        var arm = "";
        var busy = false;
        Action refresh = () => { };

        var open = Look.Button("Open", () => Start("taskmgr.exe"), radius: 8);
        open.Padding = new Thickness(6, 1, 6, 1);
        DockPanel.SetDock(open, Dock.Right);
        head.Children.Add(open);
        var sort = Look.Button(Option(t, "sort", "mem") == "cpu" ? "By CPU" : "By memory", () => { }, radius: 8);
        sort.Padding = new Thickness(6, 1, 6, 1);
        sort.Margin = new Thickness(0, 0, 5, 0);
        sort.Click += (_, _) =>
        {
            t.Options["sort"] = Option(t, "sort", "mem") == "cpu" ? "mem" : "cpu";
            sort.Content = Look.Text(t.Options["sort"] == "cpu" ? "BY CPU" : "BY MEMORY", 10);
            changed();
            refresh();
        };
        DockPanel.SetDock(sort, Dock.Right);
        head.Children.Add(sort);
        head.Children.Add(Look.Text("TASKS", 9, Look.Dim));
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        root.Children.Add(rows);

        refresh = async () =>
        {
            if (busy) return;
            busy = true;
            var seconds = Math.Max(0.1, last.Elapsed.TotalSeconds);
            last.Restart();
            var byCpu = Option(t, "sort", "mem") == "cpu";
            List<Row> list;
            try { list = await Task.Run(() => Sample(times, seconds)); }
            catch (Exception e)
            {
                Log.Write($"tasks: {e.GetType().Name} {e.HResult:X8}");
                busy = false;
                return;
            }
            var count = (int)((t.H * Look.Cell + (t.H - 1) * Look.Gap - 52) / 21);
            rows.Children.Clear();
            foreach (var p in list.OrderByDescending(r => byCpu ? r.Cpu : r.Memory).Take(count))
            {
                var line = new DockPanel { Height = 21 };
                if (!Protected.Contains(p.Name))
                {
                    var armed = arm == p.Name;
                    var end = Look.Button(armed ? "End" : "×", () =>
                    {
                        if (arm != p.Name) { arm = p.Name; refresh(); return; }
                        arm = "";
                        foreach (var id in p.Ids)
                            try { using var process = Process.GetProcessById(id); process.Kill(); }
                            catch (Exception e) { Log.Write($"end task failed: {e.GetType().Name}"); }
                        refresh();
                    }, armed, 7);
                    (end.Padding, end.BorderThickness, end.Width, end.Height) = (new Thickness(0), new Thickness(armed ? 1 : 0), armed ? 34 : 18, 17);
                    DockPanel.SetDock(end, Dock.Right);
                    line.Children.Add(end);
                }
                else
                {
                    var gap = new Border { Width = 18 };
                    DockPanel.SetDock(gap, Dock.Right);
                    line.Children.Add(gap);
                }
                var memory = Look.Text(p.Memory >= 1L << 30 ? $"{p.Memory / (double)(1L << 30):F1}G" : $"{p.Memory >> 20}M", 10);
                (memory.Width, memory.TextAlignment, memory.Margin) = (40, TextAlignment.Right, new Thickness(0, 0, 5, 0));
                DockPanel.SetDock(memory, Dock.Right);
                line.Children.Add(memory);
                var cpu = Look.Text($"{p.Cpu * 100:F0}%", 10, p.Cpu > 0.25 ? Look.Red : Look.Dim);
                (cpu.Width, cpu.TextAlignment, cpu.Margin) = (30, TextAlignment.Right, new Thickness(0, 0, 6, 0));
                DockPanel.SetDock(cpu, Dock.Right);
                line.Children.Add(cpu);
                line.Children.Add(Look.Text(p.Ids.Length > 1 ? $"{p.Name} ({p.Ids.Length})" : p.Name, 10));
                rows.Children.Add(line);
            }
            busy = false;
        };
        root.MouseLeave += (_, _) => arm = "";
        Live(root, 2.5, () => refresh());
        return root;
    }

    private static List<Row> Sample(Dictionary<int, TimeSpan> times, double seconds)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var found = new List<(string Name, double Cpu, long Memory, int Id)>();
        lock (times)
        {
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    try
                    {
                        if (p.SessionId != session) continue;
                        var cpu = 0.0;
                        try
                        {
                            var total = p.TotalProcessorTime;
                            if (times.TryGetValue(p.Id, out var before)) cpu = (total - before).TotalSeconds / seconds / Environment.ProcessorCount;
                            times[p.Id] = total;
                        }
                        catch (System.ComponentModel.Win32Exception) { }
                        found.Add((p.ProcessName, Math.Clamp(cpu, 0, 1), p.WorkingSet64, p.Id));
                    }
                    catch (InvalidOperationException) { }
                }
        }
        return found.GroupBy(f => f.Name)
            .Select(g => new Row(g.Key, g.Sum(f => f.Cpu), g.Sum(f => f.Memory), g.Select(f => f.Id).ToArray()))
            .ToList();
    }

    private static void Start(string what)
    {
        try { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    }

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

    // ---- now playing ----

    private static FrameworkElement Media(Tile t)
    {
        var root = new StackPanel { Margin = new Thickness(12, 8, 12, 8), VerticalAlignment = VerticalAlignment.Center };
        var title = Look.Text("Nothing playing", 11);
        var artist = Look.Text("", 9, Look.Dim);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        void Control(string glyph, Func<GlobalSystemMediaTransportControlsSession, Task> run)
        {
            var button = Look.Button(glyph, async () =>
            {
                if (manager?.GetCurrentSession() is { } session) await run(session);
            });
            (button.Width, button.Margin) = (38, new Thickness(3, 0, 3, 0));
            buttons.Children.Add(button);
        }
        Control("⏮", async s => await s.TrySkipPreviousAsync());
        Control("⏯", async s => await s.TryTogglePlayPauseAsync());
        Control("⏭", async s => await s.TrySkipNextAsync());
        title.HorizontalAlignment = artist.HorizontalAlignment = HorizontalAlignment.Center;
        root.Children.Add(title);
        root.Children.Add(artist);
        root.Children.Add(buttons);
        Live(root, 2, async () =>
        {
            try
            {
                manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (manager.GetCurrentSession() is not { } session) { title.Text = "Nothing playing"; artist.Text = ""; return; }
                var info = await session.TryGetMediaPropertiesAsync();
                (title.Text, artist.Text) = (info.Title, info.Artist);
            }
            catch (Exception e) { title.Text = "Unavailable"; Log.Write($"media: {e.GetType().Name}"); }
        });
        return root;
    }

    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte AC, Flag, Percent, Saver; public int Life, FullLife; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
}
