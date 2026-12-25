using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

internal static partial class Widgets
{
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
        var listed = new List<Row>();
        Action draw = () => { };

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
            List<Row> list;
            try { list = await Task.Run(() => Sample(times, seconds)); }
            catch (Exception e)
            {
                Log.Write($"tasks: {e.GetType().Name} {e.HResult:X8}");
                busy = false;
                return;
            }
            busy = false;
            listed = list;
            // Redrawing under a held button would swallow the click, and rows must not move while End is showing.
            if (root.IsMouseOver && (System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed || arm != "")) return;
            draw();
        };
        draw = () =>
        {
            var byCpu = Option(t, "sort", "mem") == "cpu";
            var count = (int)((t.H * Look.Cell + (t.H - 1) * Look.Gap - 52) / 21);
            rows.Children.Clear();
            foreach (var p in listed.OrderByDescending(r => byCpu ? r.Cpu : r.Memory).Take(count))
            {
                var line = new DockPanel { Height = 21 };
                if (!Protected.Contains(p.Name))
                {
                    var armed = arm == p.Name;
                    var end = Look.Button(armed ? "End" : "×", () =>
                    {
                        if (!armed || arm != p.Name) { arm = p.Name; draw(); return; }
                        arm = "";
                        foreach (var id in p.Ids)
                            // The number may belong to another program by now.
                            try { using var process = Process.GetProcessById(id); if (process.ProcessName.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) process.Kill(); }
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
                var name = Look.Text(p.Ids.Length > 1 ? $"{p.Name} ({p.Ids.Length})" : p.Name, 10);
                name.ToolTip = "Switch to it";
                Click(name, () => SwitchTo(p.Ids));
                line.Children.Add(name);
                rows.Children.Add(line);
            }
        };
        sort.Click += (_, _) => { arm = ""; draw(); };
        root.MouseLeave += (_, _) => { if (arm == "") return; arm = ""; draw(); };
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
            var alive = found.Select(f => f.Id).ToHashSet();
            foreach (var gone in times.Keys.Where(id => !alive.Contains(id)).ToList()) times.Remove(gone);
        }
        return found.GroupBy(f => f.Name)
            .Select(g => new Row(g.Key, g.Sum(f => f.Cpu), g.Sum(f => f.Memory), g.Select(f => f.Id).ToArray()))
            .ToList();
    }

    // Brings forward the first window any of these processes has.
    private static void SwitchTo(int[] ids)
    {
        foreach (var id in ids)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                if (process.MainWindowHandle == IntPtr.Zero) continue;
                AppProbe.SwitchTo(process.MainWindowHandle);
                return;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        }
    }

    private static void Start(string what)
    {
        try { Process.Start(new ProcessStartInfo(Opening.AsOpened(what)) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    }
}
