using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- controls: the volume, where sound goes, and the screen's brightness ----

    private const int OutputRow = 22;

    private static FrameworkElement Controls(Tile t)
    {
        var root = new Border { Background = Brushes.Transparent, Padding = new Thickness(10, 5, 10, 5) };
        var stack = new StackPanel();
        root.Child = stack;

        SoundState? sound = null;
        int? light = null;
        var (soundFailed, lightFailed, hearing, looking, switching, gone) = (false, false, false, false, false, false);
        var (lookedAt, movedAt) = (0L, 0L);
        Newest level = new(), mute = new(), lamp = new();
        Action draw = () => { };
        Action refresh = () => { };

        var name = Look.Text("Looking…", 9, Look.Dim);
        (name.Height, name.Margin) = (13, new Thickness(0, 0, 0, 2));
        stack.Children.Add(name);

        DockPanel Row(FrameworkElement icon, LevelBar bar)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4), Visibility = Visibility.Collapsed };
            (icon.Width, icon.Height, icon.Margin) = (28, 26, new Thickness(0, 0, 4, 0));
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(bar);
            stack.Children.Add(row);
            return row;
        }

        var volume = new LevelBar(chosen =>
        {
            if (sound?.Current is not { } id) return;
            // Turning it up is asking to hear it, as in Windows.
            if (sound.Muted) mute.Send(() => Sound.SetMute(id, false));
            sound = sound with { Level = chosen, Muted = false };
            level.Send(() => Sound.SetLevel(id, chosen));
            draw();
        });
        var speaker = Glyph("\uE767");
        var silence = Look.Button(speaker, () =>
        {
            if (sound?.Current is not { } id) return;
            var muted = !sound.Muted;
            sound = sound with { Muted = muted };
            mute.Send(() => Sound.SetMute(id, muted));
            draw();
        }, radius: 8);
        silence.Padding = new Thickness(0);
        var volumeRow = Row(silence, volume);

        var brightness = new LevelBar(chosen =>
        {
            if (light is null) return;
            var percent = (int)Math.Round(chosen * 100);
            (light, lookedAt) = (percent, Environment.TickCount64);
            lamp.Send(() => Brightness.Set(percent));
            draw();
        });
        var sun = Glyph("\uE706");
        sun.TextAlignment = TextAlignment.Center;
        sun.VerticalAlignment = VerticalAlignment.Center;
        var lightRow = Row(new Border { Child = sun }, brightness);

        var list = new StackPanel();
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Resources[typeof(ScrollBar)] = Look.ScrollStyle();
        if (t.H > 1) stack.Children.Add(scroll);
        var rows = new Dictionary<string, (Button Row, Ellipse Dot, TextBlock Name)>();
        var order = new List<string>();

        async void Switch(string id)
        {
            // A row that has just slid under the pointer is not the one that was aimed at.
            if (switching || id == sound?.Current || (movedAt != 0 && Environment.TickCount64 - movedAt < SureAfter)) return;
            var onScreen = root.IsLoaded; // taken off while Windows is asked: open nothing
            switching = true;
            var done = false;
            try { done = await Sound.Use(id).WaitAsync(Patience); }
            catch (Exception e) { Log.Write($"sound: {e.GetType().Name} {e.HResult:X8}"); }
            switching = false;
            if (!done && !gone && (!onScreen || root.IsLoaded)) Sound.OpenSettings(); // Windows would not: choosing there will
            refresh();
        }

        void DrawOutputs()
        {
            var outputs = (sound?.Outputs ?? Array.Empty<SoundOutput>()).DistinctBy(o => o.Id).Take(30).ToDictionary(o => o.Id);
            // Rows already there keep their order, and new ones go last: nothing jumps.
            var next = order.Where(outputs.ContainsKey).Concat(outputs.Keys.Where(id => !order.Contains(id))).ToList();
            if (!next.SequenceEqual(order))
            {
                if (next.Where(order.Contains).Any(id => next.IndexOf(id) != order.IndexOf(id))) movedAt = Environment.TickCount64;
                foreach (var left in rows.Keys.Except(next).ToList()) rows.Remove(left);
                list.Children.Clear();
                foreach (var id in next)
                {
                    if (!rows.TryGetValue(id, out var made))
                    {
                        var line = new DockPanel();
                        var dot = new Ellipse { Width = 5, Height = 5, Margin = new Thickness(0, 0, 7, 0) };
                        DockPanel.SetDock(dot, Dock.Left);
                        line.Children.Add(dot);
                        var words = Look.Text("", 10);
                        line.Children.Add(words);
                        var button = Look.Button(line, () => Switch(id), radius: 7);
                        (button.Height, button.Padding, button.BorderThickness, button.HorizontalContentAlignment) =
                            (OutputRow, new Thickness(6, 0, 6, 0), new Thickness(0), HorizontalAlignment.Stretch);
                        rows[id] = made = (button, dot, words);
                    }
                    list.Children.Add(made.Row);
                }
                order = next;
            }
            foreach (var id in order)
            {
                var (button, dot, words) = rows[id];
                var chosen = id == sound!.Current;
                dot.Fill = chosen ? Look.Ink : Look.Faint;
                words.Foreground = chosen ? Look.Ink : Look.Dim;
                words.Text = OutputName(outputs[id].Name);
                button.ToolTip = chosen ? "Playing here" : "Play here";
            }
        }

        draw = () =>
        {
            var ready = sound?.Current is not null;
            name.Text = ready ? OutputName(sound!.Outputs.FirstOrDefault(o => o.Id == sound.Current)?.Name ?? "")
                : sound is not null ? "No sound output" : soundFailed ? "Sound unavailable" : "Looking…";
            name.ToolTip = name.Text;
            var dial = ready ? Visibility.Visible : Visibility.Collapsed;
            if (volumeRow.Visibility != dial) (volumeRow.Visibility, movedAt) = (dial, Environment.TickCount64); // the list below shifts
            if (ready)
            {
                var part = double.IsFinite(sound!.Level) ? Math.Clamp(sound.Level, 0, 1) : 0;
                volume.Show(part, sound.Muted ? "muted" : $"{Math.Round(part * 100)}%", sound.Muted);
                speaker.Text = sound.Muted ? "\uE74F" : "\uE767";
                silence.ToolTip = sound.Muted ? "Unmute" : "Mute";
            }
            var lit = light is null ? Visibility.Collapsed : Visibility.Visible;
            if (lightRow.Visibility != lit) (lightRow.Visibility, movedAt) = (lit, Environment.TickCount64); // the list below shifts
            if (light is { } percent) brightness.Show(percent / 100.0, $"{percent}%", false);
            if (t.H > 1)
            {
                DrawOutputs();
                // Whole rows only, in what is left of the tile.
                var taken = 10 + 15 + (ready ? 30 : 0) + (light is null ? 0 : 30) + 2;
                scroll.MaxHeight = Math.Max(0, (int)((t.H * Look.Cell + (t.H - 1) * Look.Gap - taken) / OutputRow)) * OutputRow;
            }
            var bare = !ready && light is null;
            name.TextAlignment = bare ? TextAlignment.Center : TextAlignment.Left;
            stack.VerticalAlignment = bare || t.H == 1 ? VerticalAlignment.Center : VerticalAlignment.Top;
        };

        async void Hear()
        {
            if (hearing) return;
            hearing = true;
            var before = (level.Changes, mute.Changes);
            try
            {
                var now = await Sound.Read().WaitAsync(Patience);
                if (now.Current != sound?.Current) volume.Let(); // the output went or changed: the drag was for the old one
                // What the person has just set is newer than a reading taken around it.
                else if (sound is not null && (volume.Dragging || level.Busy || mute.Busy || before != (level.Changes, mute.Changes)))
                    now = now with { Level = sound.Level, Muted = sound.Muted };
                (sound, soundFailed) = (now, false);
            }
            catch (Exception e)
            {
                if (!soundFailed) Log.Write($"sound: {e.GetType().Name} {e.HResult:X8}");
                volume.Let();
                (sound, soundFailed) = (null, true);
            }
            hearing = false;
            draw();
        }

        async void See()
        {
            if (looking) return;
            looking = true;
            lookedAt = Environment.TickCount64;
            var before = lamp.Changes;
            int? seen = null;
            try
            {
                seen = await Brightness.Read().WaitAsync(Patience);
                lightFailed = false;
            }
            catch (Exception e)
            {
                if (!lightFailed) Log.Write($"brightness: {e.GetType().Name} {e.HResult:X8}");
                lightFailed = true;
            }
            looking = false;
            if (brightness.Dragging || lamp.Busy || before != lamp.Changes) return;
            light = seen is >= 0 and <= 100 ? seen : null;
            draw();
        }

        refresh = () =>
        {
            Hear();
            // Where there is nothing to dim, only look now and then: a screen may be plugged in.
            if (lookedAt == 0 || Environment.TickCount64 - lookedAt >= (light is null ? 10_000 : 2_000)) See();
        };

        root.Loaded += (_, _) => gone = false;
        Left(root, () =>
        {
            gone = true;
            volume.Let();
            brightness.Let();
        });
        draw();
        Live(root, 0.5, refresh); // the keyboard's volume keys show within a second
        return root;
    }

    // A board redraw takes a widget out and puts it straight back, so look again once that has settled.
    private static void Left(FrameworkElement element, Action run) => element.Unloaded += (_, _) =>
        element.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (!element.IsLoaded) run(); });

    private static string OutputName(string name) => BluetoothDevices.Clean(name) is { Length: > 0 } plain ? plain : "Sound output";

    private static TextBlock Glyph(string mark)
    {
        var glyph = Look.Text(mark, 13);
        glyph.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        return glyph;
    }

    private static IEnumerable<(string Text, Action Run)> ControlsMenu(Tile t, Action changed) => new (string, Action)[]
    {
        ("Sound settings", () => Sound.OpenSettings()),
        ("Display settings", () => Brightness.OpenSettings())
    };
}

/// <summary>Sends changes one at a time, keeping only the newest: a slow driver is not handed every step of a drag.</summary>
internal sealed class Newest
{
    private Func<Task>? _next;
    public bool Busy { get; private set; }
    /// <summary>Goes up when something is asked and when it is done, so a reading taken across either can be told.</summary>
    public int Changes { get; private set; }

    public async void Send(Func<Task> change)
    {
        _next = change;
        Changes++;
        if (Busy) return;
        Busy = true;
        while (_next is { } now)
        {
            _next = null;
            try { await now().WaitAsync(Widgets.Patience); }
            catch (Exception e) { Log.Write($"controls: {e.GetType().Name} {e.HResult:X8}"); }
        }
        Busy = false;
        Changes++;
    }
}

/// <summary>A thick slider to press and drag anywhere along. It keeps the press to itself, so the tile stays put.</summary>
internal sealed class LevelBar : Border
{
    private readonly Border _fill = new() { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(7) };
    private readonly TextBlock _words = Look.Text("", 9);
    private readonly Action<double> _chosen;
    public double Level { get; private set; }
    public bool Dragging { get; private set; }

    public LevelBar(Action<double> chosen)
    {
        _chosen = chosen;
        (Height, CornerRadius, BorderThickness, BorderBrush, Background, Cursor) =
            (26, new CornerRadius(8), new Thickness(1), Look.Edge, Look.Hover, Cursors.Hand);
        (_words.HorizontalAlignment, _words.Margin) = (HorizontalAlignment.Right, new Thickness(0, 0, 7, 0));
        var inside = new Grid();
        inside.Children.Add(_fill);
        inside.Children.Add(_words);
        Child = inside;
        SizeChanged += (_, _) => Paint();
        MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            Press(Along(e));
            if (!CaptureMouse()) Let(); // a click still counts; without the mouse there is no drag to follow
        };
        MouseMove += (_, e) =>
        {
            if (!Dragging) return;
            if (e.LeftButton != MouseButtonState.Pressed) Let();
            else Drag(Along(e));
        };
        MouseLeftButtonUp += (_, e) => { if (!Dragging) return; e.Handled = true; Let(); };
        LostMouseCapture += (_, _) => Dragging = false;
    }

    // Not yet laid out, a press says nothing: it must not mean zero.
    private double Along(MouseEventArgs e) => ActualWidth > 0 ? e.GetPosition(this).X / ActualWidth : double.NaN;

    public void Press(double at)
    {
        Dragging = true;
        Drag(at);
    }

    public void Drag(double at)
    {
        if (Dragging && double.IsFinite(at)) _chosen(Math.Clamp(at, 0, 1));
    }

    public void Let()
    {
        Dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    public void Show(double level, string words, bool quiet)
    {
        (Level, _words.Text) = (level, words);
        _fill.Background = Look.Solid(Look.InkColor, quiet ? 0.1 : 0.3);
        Paint();
    }

    private void Paint() => _fill.Width = Math.Max(0, ActualWidth - 2) * Level;
}
