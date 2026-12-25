using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>Sound, brightness and batteries that are slow, broken, hostile and pulled out mid-drag. All made up.</summary>
internal static class ControlsTests
{
    public static async Task Run(Action<bool, string> check, string output)
    {
        var real = (Sound: Sound.Read, Light: Brightness.Read, Radio: BluetoothDevices.Read);
        var (patience, sure) = (Widgets.Patience, Widgets.SureAfter);
        try
        {
            await Fakes(check, output);
        }
        finally
        {
            (Sound.Read, Brightness.Read, BluetoothDevices.Read) = real;
            (Widgets.Patience, Widgets.SureAfter) = (patience, sure);
            // The ways to change things stay made up for good: a late write must find nothing real.
            Sound.SetLevel = (_, _) => Task.CompletedTask;
            Sound.SetMute = (_, _) => Task.CompletedTask;
            Sound.Use = _ => Task.FromResult(true);
            Brightness.Set = _ => Task.CompletedTask;
            Sound.OpenSettings = Brightness.OpenSettings = () => { };
        }
        await ReadOnly(check);
    }

    private static async Task Fakes(Action<bool, string> check, string output)
    {
        var two = new SoundOutput[] { new("fake-a", "Speakers"), new("fake-b", "Headphones") };
        var sound = new SoundState("fake-a", 0.4, false, two);
        int? light = 70;
        var levels = new List<(string Id, double Level)>();
        var mutes = new List<(string Id, bool Muted)>();
        var used = new List<string>();
        var dimmed = new List<int>();
        var (soundSettings, displaySettings) = (0, 0);

        Task<SoundState> Heard() => Task.FromResult(sound);
        Task Level(string id, double level)
        {
            levels.Add((id, level));
            if (id == sound.Current) sound = sound with { Level = level };
            return Task.CompletedTask;
        }
        Sound.Read = Heard;
        Sound.SetLevel = Level;
        Sound.SetMute = (id, muted) => { mutes.Add((id, muted)); sound = sound with { Muted = muted }; return Task.CompletedTask; };
        Sound.Use = id => { used.Add(id); sound = sound with { Current = id }; return Task.FromResult(true); };
        Sound.OpenSettings = () => soundSettings++;
        Brightness.Read = () => Task.FromResult(light);
        Brightness.Set = level => { dimmed.Add(level); light = level; return Task.CompletedTask; };
        Brightness.OpenSettings = () => displaySettings++;

        var open = new List<FrameworkElement>();
        FrameworkElement Build(string kind, int w, int h)
        {
            var element = Widgets.Build(new Tile { Kind = kind, W = w, H = h }, () => { });
            var size = new Size(w * Look.Cell + (w - 1) * Look.Gap - 2, h * Look.Cell + (h - 1) * Look.Gap - 2);
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();
            element.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            open.Add(element);
            return element;
        }
        async Task Close(FrameworkElement element)
        {
            element.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            open.Remove(element);
            await Task.Delay(50);
            // What the app queued behind the unload has run, however busy the machine is.
            await element.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        void Settle(FrameworkElement element)
        {
            element.InvalidateMeasure();
            element.UpdateLayout();
        }
        static bool Seen(DependencyObject node)
        {
            for (var at = node; at is not null; at = LogicalTreeHelper.GetParent(at))
                if (at is UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }
        string Words(DependencyObject root) => string.Join("|", All<TextBlock>(root).Where(Seen).Select(t => t.Text));
        LevelBar Volume(DependencyObject root) => All<LevelBar>(root).First();
        LevelBar Light(DependencyObject root) => All<LevelBar>(root).Last();
        List<Button> Outputs(DependencyObject root) => All<Button>(root).Where(b => b.Content is DockPanel).ToList();
        string Named(Button row) => All<TextBlock>(row).First().Text;
        Button Output(DependencyObject root, string name) => Outputs(root).First(b => Named(b) == name);
        Button Mute(DependencyObject root) => All<Button>(root).First(b => b.ToolTip is "Mute" or "Unmute");
        void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        const int tick = 800; // one reading of the sound and a little over

        // ---- every size shows what was read ----
        var sizes = Widgets.Find("controls")!.Sizes;
        foreach (var (w, h) in sizes)
        {
            var widget = Build("controls", w, h);
            await Task.Delay(100);
            Settle(widget);
            var words = Words(widget);
            check(words.Contains("Speakers") && words.Contains("40%") && words.Contains("70%") && Outputs(widget).Count == (h > 1 ? 2 : 0),
                $"controls {w}x{h} shows the output, the volume and the brightness ({words})");
            var inside = (FrameworkElement)((Border)widget).Child;
            check(inside.DesiredSize.Height <= widget.ActualHeight - 10 && Volume(widget).ActualWidth > 100 && Light(widget).ActualWidth > 100,
                $"and {w}x{h} fits it in its tile ({inside.DesiredSize.Height:0} of {widget.ActualHeight:0})");
            Picture(widget, Path.Combine(output, $"controls-{w}x{h}.png"));
            await Close(widget);
        }

        // ---- changes made elsewhere ----
        var live = Build("controls", 2, 2);
        sound = sound with { Level = 0.55 };
        light = 30;
        await Task.Delay(1000);
        check(Words(live).Contains("55%"), $"a volume changed with the keyboard shows within a second ({Words(live)})");
        await Task.Delay(1800);
        check(Words(live).Contains("30%"), "and brightness changed elsewhere follows");

        // ---- dragging ----
        var bar = Volume(live);
        bar.Press(0.8);
        await Task.Delay(30);
        check(levels is [("fake-a", 0.8)] && bar.Level == 0.8, "pressing the bar sets the volume of the output shown");
        sound = sound with { Level = 0.1 };
        await Task.Delay(tick);
        check(bar.Level == 0.8 && bar.Dragging, $"a reading does not pull the slider from under a drag ({bar.Level})");
        bar.Let();
        await Task.Delay(tick);
        check(bar.Level == 0.1, "and once let go it shows what is read again");

        var gate = new TaskCompletionSource();
        levels.Clear();
        Sound.SetLevel = (id, level) => { levels.Add((id, level)); return levels.Count == 1 ? gate.Task : Task.CompletedTask; };
        bar.Press(0.1);
        foreach (var step in new[] { 0.2, 0.3, 0.6, 0.9 }) bar.Drag(step);
        bar.Let();
        check(levels.Count == 1, "a slow output is not handed every step at once");
        await Task.Delay(tick);
        check(bar.Level == 0.9, "while it catches up the slider stays where it was put");
        gate.SetResult();
        await Task.Delay(50);
        check(levels.Select(l => l.Level).SequenceEqual(new[] { 0.1, 0.9 }), $"then it gets the newest only ({string.Join(",", levels.Select(l => l.Level))})");
        Sound.SetLevel = Level;

        bar.Press(-3);
        check(bar.Level == 0, "a drag off the left end is silence, not less");
        bar.Drag(12);
        bar.Drag(double.NaN);
        check(bar.Level == 1, "and off the right end is full, and nonsense changes nothing");
        bar.Let();
        var count = levels.Count;
        bar.Drag(0.2);
        check(levels.Count == count, "a bar not being held ignores a drag");

        // ---- the output pulled out mid-drag ----
        sound = sound with { Level = 0.9 };
        await Task.Delay(tick);
        levels.Clear();
        bar.Press(0.95);
        sound = new SoundState("fake-b", 0.2, false, new[] { two[1] });
        await Task.Delay(tick);
        check(!bar.Dragging && bar.Level == 0.2 && Words(live).Contains("Headphones"), $"headphones pulled or swapped mid-drag end the drag ({bar.Level}, {Words(live)})");
        bar.Drag(1);
        check(levels.All(l => l.Id == "fake-a"), "and the drag's volume never reaches the other output");

        // ---- nothing to play on, a driver that throws, and one that never answers ----
        sound = new SoundState(null, 0, false, Array.Empty<SoundOutput>());
        await Task.Delay(tick);
        check(Words(live).Contains("No sound output") && !Seen(Volume(live)) && Outputs(live).Count == 0, $"with no output there is no volume to show ({Words(live)})");
        bar.Press(0.5);
        bar.Let();
        check(levels.All(l => l.Id == "fake-a"), "and nothing to set");

        sound = new SoundState("fake-a", 0.4, false, two);
        await Task.Delay(tick);
        Sound.Read = () => Task.FromException<SoundState>(new System.Runtime.InteropServices.COMException());
        bar.Press(0.7);
        await Task.Delay(tick);
        check(Words(live).Contains("Sound unavailable") && !Words(live).Contains("70%|") && !Seen(bar) && !bar.Dragging, $"a reading that fails takes the volume away, not leaves the old one ({Words(live)})");
        Sound.Read = () => throw new InvalidOperationException();
        await Task.Delay(tick);
        check(Words(live).Contains("Sound unavailable"), "as does one that throws before it starts");
        Sound.Read = Heard;
        await Task.Delay(tick);
        check(Words(live).Contains("Speakers") && Seen(bar), "and it comes back");

        Widgets.Patience = TimeSpan.FromMilliseconds(200);
        var asked = 0;
        Sound.Read = () => { asked++; return new TaskCompletionSource<SoundState>().Task; };
        await Task.Delay(1300);
        check(Words(live).Contains("Sound unavailable") && asked is >= 1 and <= 3, $"a reading that never returns is given up on, one at a time ({asked}, {Words(live)})");
        var never = Build("controls", 2, 1);
        await Task.Delay(400);
        check(Words(never).Contains("Sound unavailable") && !Words(never).Contains("Looking"), "and a new widget does not say Looking for ever");
        await Close(never);
        Sound.Read = Heard;
        await Task.Delay(tick);

        foreach (var bad in new Func<Task>[] { () => Task.FromException(new System.Runtime.InteropServices.COMException()), () => new TaskCompletionSource().Task, () => throw new InvalidCastException() })
        {
            var tried = 0;
            Sound.SetLevel = (_, _) => { tried++; return bad(); };
            Sound.SetMute = (_, _) => bad();
            sound = sound with { Level = 0.4, Muted = false };
            await Task.Delay(tick);
            bar.Press(0.9);
            bar.Let();
            Press(Mute(live));
            await Task.Delay(tick + 300);
            check(tried == 1 && Words(live).Contains("40%") && Mute(live).ToolTip is "Mute", $"a change that fails or hangs leaves the true volume showing ({Words(live)})");
        }
        Widgets.Patience = patienceDefault;
        Sound.SetLevel = Level;
        Sound.SetMute = (id, muted) => { mutes.Add((id, muted)); sound = sound with { Muted = muted }; return Task.CompletedTask; };

        // ---- mute ----
        mutes.Clear();
        Press(Mute(live));
        check(mutes is [("fake-a", true)] && Words(live).Contains("muted"), "the speaker button mutes");
        await Task.Delay(tick);
        Press(Mute(live));
        check(mutes is [_, ("fake-a", false)] && !Words(live).Contains("muted"), "and unmutes");
        Press(Mute(live));
        bar.Press(0.6);
        bar.Let();
        check(!sound.Muted && sound.Level == 0.6, "turning the volume up while muted unmutes");

        // ---- choosing an output ----
        await Task.Delay(tick);
        used.Clear();
        Press(Output(live, "Speakers"));
        check(used.Count == 0, "pressing the output in use does nothing");
        Press(Output(live, "Headphones"));
        await Task.Delay(tick);
        check(used is ["fake-b"] && soundSettings == 0 && Words(live).StartsWith("Headphones"), $"pressing another moves the sound there ({Words(live)})");

        Widgets.Patience = TimeSpan.FromMilliseconds(200);
        foreach (var refuse in new Func<Task<bool>>[] { () => Task.FromResult(false), () => Task.FromException<bool>(new System.Runtime.InteropServices.COMException()), () => new TaskCompletionSource<bool>().Task, () => throw new InvalidCastException() })
        {
            var before = soundSettings;
            sound = sound with { Current = "fake-a" };
            await Task.Delay(tick);
            Sound.Use = _ => refuse();
            Press(Output(live, "Headphones"));
            await Task.Delay(400);
            check(soundSettings == before + 1, "if Windows will not switch, its sound settings are opened, once");
        }
        Widgets.Patience = patienceDefault;

        var slow = new TaskCompletionSource<bool>();
        used.Clear();
        Sound.Use = id => { used.Add(id); return slow.Task; };
        Press(Output(live, "Headphones"));
        Press(Output(live, "Headphones"));
        check(used.Count == 1, "a double-click switches once");
        slow.SetResult(true);
        await Task.Delay(50);

        // ---- rows that stay where they are ----
        sound = new SoundState("fake-a", 0.4, false, two);
        await Task.Delay(tick);
        var order = Outputs(live).Select(Named).ToList();
        sound = sound with { Outputs = two.Prepend(new SoundOutput("fake-c", "Aaa new one")).Reverse().ToList() };
        await Task.Delay(tick);
        check(Outputs(live).Select(Named).SequenceEqual(order.Append("Aaa new one")), "a new output goes last and moves no other row");
        Widgets.SureAfter = 3000;
        used.Clear();
        Sound.Use = id => { used.Add(id); return Task.FromResult(true); };
        sound = sound with { Current = "fake-c", Outputs = sound.Outputs.Where(o => o.Id != order.Select(n => two.First(t => t.Name == n).Id).First()).ToList() };
        await Task.Delay(tick);
        check(Outputs(live).Count == 2, "an unplugged output leaves the list");
        Press(Outputs(live)[0]);
        check(used.Count == 0, "a row that has just slid up under the pointer is not switched to");
        Widgets.SureAfter = 1;
        await Task.Delay(20);
        Press(Outputs(live)[0]);
        check(used.Count == 1, "a moment later it is");

        // ---- names chosen by whoever made the device ----
        var nasty = new SoundOutput[]
        {
            new("fake-a", "Ear\nbuds\u202Egnp.exe"), new("fake-b", new string('x', 500)), new("fake-c", new string('a', 59) + "😀😀"), new("fake-d", " \t "), new("fake-d", "twice")
        };
        sound = new SoundState("fake-a", double.NaN, false, nasty);
        await Task.Delay(tick);
        var shown = Words(live);
        check(shown.Contains("Ear buds gnp.exe") && !shown.Contains('\n') && !shown.Contains('\u202E') && !shown.Contains(new string('x', 61))
              && shown.Contains(new string('a', 59) + "…") && shown.Contains("Sound output") && Outputs(live).Count == 4 && shown.Contains("0%") && !shown.Contains("NaN"),
            $"hostile, huge, blank and repeated names are one short plain line each ({Outputs(live).Count})");
        sound = new SoundState("fake-gone", 7, false, Enumerable.Range(0, 200).Select(i => new SoundOutput("fake-" + i, "Output " + i)).ToList());
        await Task.Delay(tick);
        check(Words(live).Contains("100%") && Outputs(live).Count == 30 && Words(live).StartsWith("Sound output"), "two hundred outputs, a level of seven and an unlisted one are survived");
        Settle(live);
        var scroll = All<ScrollViewer>(live).Single();
        check(scroll.MaxHeight % 22 == 0 && scroll.ActualHeight <= scroll.MaxHeight && ((FrameworkElement)((Border)live).Child).DesiredSize.Height <= live.ActualHeight - 10,
            $"and a long list scrolls in whole rows ({scroll.ActualHeight:0})");
        Picture(live, Path.Combine(output, "controls-crowded.png"));
        await Close(live);
        sound = new SoundState("fake-a", 0.4, false, two);

        // ---- brightness ----
        foreach (var odd in new int?[] { null, -1, 300 })
        {
            light = odd;
            var none = Build("controls", 2, 2);
            await Task.Delay(100);
            check(!Seen(Light(none)) && !Words(none).Contains("300") && !Words(none).Contains("-1"), $"where brightness cannot be read there is no slider ({odd?.ToString() ?? "none"})");
            dimmed.Clear();
            Light(none).Press(0.5);
            Light(none).Let();
            check(dimmed.Count == 0, "and a hidden one sets nothing");
            if (odd is null) Picture(none, Path.Combine(output, "controls-no-brightness.png"));
            await Close(none);
        }
        Brightness.Read = () => Task.FromException<int?>(new System.Runtime.InteropServices.COMException());
        var broken = Build("controls", 2, 1);
        await Task.Delay(100);
        check(!Seen(Light(broken)) && Words(broken).Contains("40%"), "brightness that throws is hidden, and the sound still works");
        await Close(broken);
        Brightness.Read = () => new TaskCompletionSource<int?>().Task;
        var stalled = Build("controls", 2, 2);
        sound = sound with { Level = 0.45 };
        await Task.Delay(tick);
        check(!Seen(Light(stalled)) && Words(stalled).Contains("45%"), "brightness that never answers holds nothing else up");
        await Close(stalled);

        light = 70;
        Brightness.Read = () => Task.FromResult(light);
        var screen = Build("controls", 2, 2);
        await Task.Delay(100);
        dimmed.Clear();
        var sunbar = Light(screen);
        sunbar.Press(0.25);
        light = 90;
        await Task.Delay(2600);
        check(dimmed is [25] && sunbar.Level == 0.25 && Words(screen).Contains("25%"), $"dragging brightness sets it and is not yanked back ({sunbar.Level})");
        sunbar.Let();
        await Task.Delay(2600);
        check(sunbar.Level == 0.9, "and later shows what Windows says");
        Brightness.Set = _ => Task.FromException(new System.Runtime.InteropServices.COMException());
        sunbar.Press(0.1);
        sunbar.Let();
        await Task.Delay(2600);
        check(Words(screen).Contains("90%"), "a screen that refuses shows its real brightness again");

        // ---- taken off the screen mid-action ----
        sunbar.Press(0.5);
        Volume(screen).Press(0.5);
        await Close(screen);
        check(!sunbar.Dragging && !Volume(screen).Dragging, "a widget removed mid-drag lets go");
        var gone = Build("controls", 2, 2);
        await Task.Delay(100);
        var reads = 0;
        var late = new TaskCompletionSource<bool>();
        Sound.Use = _ => late.Task;
        Press(Output(gone, "Headphones"));
        await Close(gone);
        Sound.Read = () => { reads++; return Task.FromResult(sound); };
        var settingsBefore = soundSettings;
        await Task.Delay(tick);
        check(reads == 0, "and stops listening");
        late.SetResult(false);
        await Task.Delay(100);
        check(soundSettings == settingsBefore, "and a refusal that arrives afterwards opens nothing");
        Sound.Read = Heard;

        // ---- on the board, a slider is not a handle for the tile ----
        sound = new SoundState("fake-a", 0.4, false, two);
        var tile = new Tile { Kind = "controls", W = 2, H = 2 };
        var board = new BoardWindow(new Board { Tiles = { tile } }, Path.Combine(output, "controls.json")) { Simulating = true };
        board.Show();
        await Task.Delay(300);
        var held = Volume(board.Surface);
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        var (at, was) = (board.Centre(tile), (tile.X, tile.Y));
        held.RaiseEvent(down);
        board.Move(at + new Vector(300, 200));
        board.Release(at + new Vector(300, 200));
        held.Let();
        check(down.Handled && (tile.X, tile.Y) == was, "pressing a slider does not pick the tile up");
        var row = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        Mute(board.Surface).RaiseEvent(row);
        check(row.Handled, "nor does pressing a button on it");
        held.Press(0.75);
        board.Rebuild();
        sound = sound with { Level = 0.2 };
        await Task.Delay(tick);
        check(ReferenceEquals(Volume(board.Surface), held) && held.Level == 0.75, $"a board redrawn mid-drag keeps the slider where it is held ({held.Level})");
        held.Let();
        board.Retire();

        var menu = Widgets.Menu(tile, () => { }).ToList();
        var opened = (soundSettings, displaySettings);
        foreach (var item in menu) item.Run();
        check(menu.Count == 2 && soundSettings == opened.soundSettings + 1 && displaySettings == opened.displaySettings + 1, "its menu leads to the Windows settings for both");

        await Batteries(check, output, Build, Close, Words);
        foreach (var left in open.ToList()) await Close(left);
    }

    private static readonly TimeSpan patienceDefault = TimeSpan.FromSeconds(20);

    private static async Task Batteries(Action<bool, string> check, string output, Func<string, int, int, FrameworkElement> build,
        Func<FrameworkElement, Task> close, Func<DependencyObject, string> words)
    {
        static BtDevice Device(string name, bool connected, int? battery) => new(name, name, connected, battery);
        var state = new BtState(true, new[] { Device("Buds", true, 80), Device("Mouse", true, 12), Device("Old pen", false, 55), Device("Dumb speaker", true, null), Device("Liar", true, 250) });
        var reads = 0;
        BluetoothDevices.Read = () => { reads++; return Task.FromResult(state); };
        static bool Alone(FrameworkElement widget) => ((Grid)widget).Children is { Count: 1 } all && all[0] is Viewbox { Margin.Left: 14 };

        var small = build("battery", 1, 1);
        await Task.Delay(100);
        check(Alone(small) && reads == 0, "a one-tile battery is as it was and asks Bluetooth nothing");
        await close(small);

        foreach (var (w, h) in new[] { (2, 1), (2, 2) })
        {
            var wide = build("battery", w, h);
            await Task.Delay(100);
            wide.UpdateLayout();
            var said = words(wide);
            check(said.Contains("Buds") && said.Contains("80%") && said.Contains("Mouse") && said.Contains("12%") && said.Contains("This PC")
                  && !said.Contains("Old pen") && !said.Contains("55%") && !said.Contains("Dumb") && !said.Contains("Liar") && !said.Contains("250"),
                $"battery {w}x{h} shows connected devices that report a charge, and no others ({said})");
            Picture(wide, Path.Combine(output, $"battery-{w}x{h}.png"));
            await close(wide);
        }

        state = new BtState(true, new[] { Device("A\nvery\u202Elong " + new string('w', 500), true, 90), Device("B", true, 5), Device("C", true, 70), Device("D", true, 30), Device("E", true, 100) });
        foreach (var (w, h) in new[] { (2, 1), (2, 2) })
        {
            var crowd = build("battery", w, h);
            await Task.Delay(100);
            crowd.UpdateLayout();
            var said = words(crowd);
            check(said.Contains("5%") && said.Contains("30%") && said.Contains("70%") && !said.Contains("90%") && !said.Contains("100%|E") && !said.Contains('\n') && !said.Contains(new string('w', 61)),
                $"with many devices the three emptiest are shown ({w}x{h})");
            Picture(crowd, Path.Combine(output, $"battery-crowded-{w}x{h}.png"));
            await close(crowd);
        }

        state = new BtState(true, new[] { Device("Buds", true, 80) });
        var live = build("battery", 2, 1);
        await Task.Delay(100);
        state = new BtState(true, new[] { Device("Buds", false, 80) });
        await Task.Delay(8500);
        check(!words(live).Contains("Buds") && !words(live).Contains("80%") && Alone(live), $"a device that disconnects disappears, and the widget is as before ({words(live)})");
        state = new BtState(true, new[] { Device("Buds", true, 79) });
        await Task.Delay(6500);
        check(words(live).Contains("79%"), "and returns with its new charge");
        BluetoothDevices.Read = () => Task.FromException<BtState>(new System.Runtime.InteropServices.COMException());
        await Task.Delay(6500);
        check(!words(live).Contains("79%") && Alone(live), "a failed reading shows no old percentage");
        await close(live);

        BluetoothDevices.Read = () => Task.FromResult(state);
        var host = new BoardWindow(new Board { Tiles = { new Tile { Kind = "battery", W = 2, H = 2 } } }, Path.Combine(output, "battery.json")) { Simulating = true };
        host.Show();
        await Task.Delay(300);
        BluetoothDevices.Read = () => new TaskCompletionSource<BtState>().Task;
        host.Rebuild();
        await Task.Delay(100);
        check(words(host.Surface).Contains("79%"), "a board redraw does not blink the devices away");
        host.Retire();

        BluetoothDevices.Read = () => Task.FromResult(state);
        var back = build("battery", 2, 1);
        await Task.Delay(100);
        BluetoothDevices.Read = () => new TaskCompletionSource<BtState>().Task;
        await close(back);
        back.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        check(!words(back).Contains("79%"), "coming back to the screen does not show what was connected before");
        await close(back);
        foreach (var odd in new[] { new BtState(false, new[] { Device("Buds", true, 80) }), new BtState(null, Array.Empty<BtDevice>()) })
        {
            BluetoothDevices.Read = () => Task.FromResult(odd);
            var off = build("battery", 2, 2);
            await Task.Delay(100);
            check(Alone(off), "with Bluetooth off or absent it looks as before");
            await close(off);
        }
        Widgets.Patience = TimeSpan.FromMilliseconds(100);
        BluetoothDevices.Read = () => new TaskCompletionSource<BtState>().Task;
        var mute = build("battery", 2, 1);
        await Task.Delay(300);
        check(Alone(mute), "a Bluetooth that never answers changes nothing");
        await close(mute);
        Widgets.Patience = patienceDefault;
    }

    // The computer's own sound and screen, only read. Values and times; no names.
    private static async Task ReadOnly(Action<bool, string> check)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var first = await Sound.Read();
            var took = clock.ElapsedMilliseconds;
            for (var i = 0; i < 20; i++) await Sound.Read();
            check(first.Current is null || (first.Level is >= 0 and <= 1 && first.Outputs.Any(o => o.Id == first.Current) && first.Outputs.All(o => o.Name.Length > 0)),
                $"real sound: outputs {first.Outputs.Count}, {(first.Current is null ? "none in use" : $"volume {first.Level * 100:0}%, {(first.Muted ? "muted" : "not muted")}")}; first read {took} ms, then {(clock.ElapsedMilliseconds - took) / 20.0:0.0} ms each; switching {(Sound.CanSwitch() ? "offered" : "not offered")}");
        }
        catch (System.Runtime.InteropServices.COMException e) { check(true, $"real sound: unavailable here ({e.HResult:X8})"); }
        clock.Restart();
        try
        {
            var level = await Brightness.Read();
            var took = clock.ElapsedMilliseconds;
            await Brightness.Read();
            var again = clock.ElapsedMilliseconds - took;
            var ready = level is null ? 0 : Brightness.Prepare(level.Value).Count; // built, never sent
            check(level is null or (>= 0 and <= 100) && (level is null || ready > 0),
                $"real brightness: {level?.ToString() ?? "not supported"}; first read {took} ms, next {again} ms; {ready} screen ready to set");
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { check(true, $"real brightness: unavailable here ({e.HResult:X8})"); }
    }

    private static void Picture(FrameworkElement widget, string file)
    {
        widget.UpdateLayout();
        var size = widget.RenderSize;
        var ground = new DrawingVisual();
        using (var paint = ground.RenderOpen())
        {
            paint.DrawRoundedRectangle(Look.Surface, null, new Rect(size), 24, 24);
            paint.DrawRectangle(new VisualBrush(widget) { Stretch = Stretch.None }, null, new Rect(size));
        }
        var picture = new RenderTargetBitmap((int)size.Width * 2, (int)size.Height * 2, 192, 192, PixelFormats.Pbgra32);
        picture.Render(ground);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        using var stream = File.Create(file);
        png.Save(stream);
    }

    private static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) yield return found;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var deeper in All<T>(d)) yield return deeper;
    }
}
