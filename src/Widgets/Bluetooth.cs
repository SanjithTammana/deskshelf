using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- Bluetooth: on or off, what is paired, and the way to add a device ----

    /// <summary>The least time between asking "sure?" and taking the answer, so a double-click is not a yes.</summary>
    internal static int SureAfter = 600; // milliseconds

    /// <summary>How long Windows is waited for before Bluetooth is called unavailable.</summary>
    internal static TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static FrameworkElement Bluetooth(Tile t, Action? setUp)
    {
        var root = new DockPanel { Margin = new Thickness(t.W == 1 ? 7 : 12, t.W == 1 ? 7 : 9, t.W == 1 ? 7 : 12, 7), Background = Brushes.Transparent };
        var (busy, again, failed) = (false, false, false);
        var armedAt = 0L;
        var arm = false; // turning off can take the mouse or keyboard with it, so it is asked twice
        var shown = "";
        BtState? state = null;
        Action draw = () => { };

        async void Refresh()
        {
            if (busy) { again = true; return; } // the reading under way may be from before the change
            busy = true;
            do
            {
                again = false;
                try
                {
                    state = await BluetoothDevices.Read().WaitAsync(Patience);
                    failed = false;
                    draw(); // the button never lags what was read
                }
                catch (Exception e)
                {
                    (state, failed) = (null, true);
                    Log.Write($"bluetooth: {e.GetType().Name} {e.HResult:X8}");
                }
            }
            while (again);
            busy = false;
            draw(); // also when nothing could be read
        }

        async void Flip()
        {
            if (state?.On is not { } read) return;
            var on = arm || read; // "Turn off?" only ever turns off
            if (on && !arm) { (arm, armedAt) = (true, Environment.TickCount64); draw(); return; }
            if (arm && Environment.TickCount64 - armedAt < SureAfter) return;
            arm = false;
            var done = false;
            try { done = await BluetoothDevices.Turn(!on).WaitAsync(Patience); }
            catch (Exception e) { Log.Write($"bluetooth: {e.GetType().Name} {e.HResult:X8}"); }
            if (!done) BluetoothDevices.OpenSettings(); // Windows would not: the switch there will
            Refresh();
        }

        draw = () =>
        {
            if (state?.On != true) arm = false; // turned off elsewhere: "Turn off?" must not turn it back on
            var now = state is null ? (failed ? "!" : "-") : $"{state.On}|{arm}|{string.Join(";", state.Paired)}";
            if (now == shown) return; // nothing changed, so nothing moves under the pointer
            shown = now;
            root.Children.Clear();
            var connected = state?.Paired.Where(d => d.Connected).ToList() ?? new();
            var words = state is null ? (failed ? "Unavailable" : "Looking…") : state.On is null ? "No Bluetooth here" : state.On == false ? "Off"
                : connected.Count == 0 ? "On" : connected.Count == 1 ? connected[0].Name : $"{connected.Count} connected";

            if (t.W == 1)
            {
                var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var mark = Look.Text("ᛒ", 30, state?.On == true ? Look.Ink : Look.Dim);
                mark.HorizontalAlignment = HorizontalAlignment.Center;
                var under = Look.Text(words, 9, Look.Dim);
                under.HorizontalAlignment = HorizontalAlignment.Center;
                middle.Children.Add(mark);
                middle.Children.Add(under);
                root.Children.Add(middle);
                root.Tag = setUp;
                root.Cursor = setUp is null ? null : System.Windows.Input.Cursors.Hand;
                return;
            }

            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            if (state?.On is { } on)
            {
                var toggle = Look.Button(arm ? "Turn off?" : on ? "On" : "Off", Flip, on, 8);
                toggle.Padding = new Thickness(7, 1, 7, 1);
                DockPanel.SetDock(toggle, Dock.Right);
                head.Children.Add(toggle);
                var add = Look.Button("+", () => setUp?.Invoke(), radius: 8);
                (add.Padding, add.Margin, add.ToolTip) = (new Thickness(8, 0, 8, 1), new Thickness(0, 0, 5, 0), "Add or remove devices");
                DockPanel.SetDock(add, Dock.Right);
                head.Children.Add(add);
            }
            head.Children.Add(Look.Text("BLUETOOTH", 9, Look.Dim));
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            if (state is not { On: true } || state.Paired.Count == 0)
            {
                var note = Look.Text(state is { On: true } ? "Nothing paired yet" : words, 11, Look.Dim);
                note.HorizontalAlignment = HorizontalAlignment.Center;
                root.Children.Add(note);
                return;
            }
            var rows = new StackPanel();
            var room = (int)((t.H * Look.Cell + (t.H - 1) * Look.Gap - 46) / 21);
            foreach (var device in state.Paired.Take(Math.Max(1, room)))
            {
                var line = new DockPanel { Height = 21, Background = Brushes.Transparent, ToolTip = "Connect or disconnect in Windows" };
                var dot = new Ellipse { Width = 5, Height = 5, Fill = device.Connected ? Look.Ink : Look.Faint, Margin = new Thickness(0, 0, 7, 0) };
                DockPanel.SetDock(dot, Dock.Left);
                line.Children.Add(dot);
                if (device.Battery is { } left)
                {
                    var charge = Look.Text($"{left}%", 10, left <= 20 ? Look.Red : Look.Dim);
                    DockPanel.SetDock(charge, Dock.Right);
                    line.Children.Add(charge);
                }
                line.Children.Add(Look.Text(device.Name, 10, device.Connected ? Look.Ink : Look.Dim));
                // Windows has no way for a program to connect an earbud or a keyboard itself.
                Click(line, () => BluetoothDevices.OpenSettings());
                rows.Children.Add(line);
            }
            root.Children.Add(rows);
        };
        root.MouseLeave += (_, _) => { if (!arm) return; arm = false; draw(); };
        draw();
        Live(root, 5, Refresh);
        return root;
    }
}
