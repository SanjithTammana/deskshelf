using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

/// <summary>Monitors and Bluetooth used as badly as they can be.</summary>
internal static class BreakTests
{
    public static async Task Run(Action<bool, string> check, string output, List<string> shortcuts)
    {
        static Display Monitor(string id, double x, double y, double width, double height, double scale = 1, bool primary = false, string? model = null) =>
            new(id, model ?? id.Split('#')[0], new Rect(x, y, width, height), new Rect(x, y, width, Math.Max(0, height - 48 * scale)), scale, primary);

        var threw = new List<string>();
        void Try(string what, Action run)
        {
            try { run(); }
            catch (Exception e) { threw.Add($"{what}: {e.GetType().Name} {e.Message} {e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"); }
        }

        // ---- the main screen becomes a monitor with another scale (lid closed, "second screen only") ----
        var solo = new BoardWindow(new Board { Tiles = { new Tile { Kind = "clock", W = 2 } } }, Path.Combine(output, "solo.json")) { Simulating = true };
        solo.Show();
        solo.Follow(Monitor("LAPTOP#1", 0, 0, 2880, 1800, 2, primary: true));
        var onLaptop = (solo.Board.Columns, solo.Board.Rows, solo.Width);
        solo.Follow(Monitor("DELL#A", 0, 0, 1920, 1080, 1, primary: true));
        var onDesk = (solo.Board.Columns, solo.Board.Rows, solo.Width);
        check(onLaptop.Width == 1440 && onDesk.Width == 1920 && onDesk.Columns > onLaptop.Columns,
            $"the main board is measured by the main screen's own scale, not the one at sign-in ({onLaptop.Columns}x{onLaptop.Rows} then {onDesk.Columns}x{onDesk.Rows})");
        solo.Retire();

        // ---- two screens at once: each has its own margins ----
        Tile Clock() => new() { Kind = "clock", W = 2 };
        var (small, large) = (Clock(), Clock());
        var near = new BoardWindow(new Board { Tiles = { small } }, Path.Combine(output, "near.json")) { Simulating = true };
        near.Show();
        near.Reflow(new Rect(0, 0, 1440, 852));
        var stood = near.Centre(small);
        var far = new BoardWindow(new Board { Tiles = { large } }, Path.Combine(output, "far.json")) { Simulating = true };
        far.Show();
        far.Reflow(new Rect(0, 0, 1920, 1032));
        near.Rebuild();
        check(near.Centre(small) == stood && far.Centre(large) != stood, $"laying out a second screen moves nothing on the first ({stood} and {near.Centre(small)}; the other {far.Centre(large)})");

        // ---- a redraw from outside keeps what is being typed ----
        var agenda = new Tile { Kind = "agenda", W = 3, H = 3 };
        near.Board.Put(agenda, 4, 2);
        near.ChooseCalendar(agenda);
        var link = All<TextBox>(near.Surface).Last();
        link.Text = "https://example.com/half-a-li";
        near.Reflow(new Rect(0, 0, 1440, 860));
        check(All<TextBox>(near.Surface).Last().Text == "https://example.com/half-a-li", "a screen change keeps what was half typed in a panel");
        near.CloseOverlay();
        near.Retire();
        far.Retire();

        var pair = new[] { Monitor("A#1", 0, 0, 2880, 1800, 2, true), Monitor("B#2", 2880, 0, 1920, 1080) };
        check(Display.Under(pair, new Point(2880, 500))!.Id == "B#2" && Display.Under(pair, new Point(2879, 500))!.Id == "A#1" && Display.Under(pair, new Point(-50, -50))!.Id == "A#1",
            "the first column of the second screen belongs to the second screen");

        // ---- cables pulled, screens turned off and tiles moved, at random ----
        var random = new Random(11);
        var board = new Board();
        foreach (var kind in new[] { "clock", "notes", "calendar", "battery", "system", "media" })
            board.Put(new Tile { Kind = kind, W = 2, H = 2 }, random.Next(6), random.Next(3));
        var main = new BoardWindow(board, Path.Combine(output, "chaos.json")) { Simulating = true };
        main.Show();
        var there = new List<Display> { Monitor("LAPTOP#1", 0, 0, 2880, 1800, 2, true) };
        var screens = new ScreenManager(main, () => there.ToList());
        var pool = new[]
        {
            Monitor("DELL#A", 2880, 0, 1920, 1080), Monitor("DELL#B", 4800, 0, 1920, 1080, model: "DELL"), Monitor("LG#C", -1080, -400, 1080, 1920),
            Monitor("TINY#D", 0, 1800, 800, 600, 2.5), Monitor("WIDE#E", -5120, 0, 5120, 1440, 1.25), Monitor("GONE#F", 9000, 0, 0, 0)
        };
        var lost = new List<string>();
        var stacked = new List<string>();
        var known = board.AllTiles.Select(t => t.Id).ToHashSet();
        for (var step = 0; step < 400; step++)
        {
            var doing = random.Next(10);
            var other = pool[random.Next(pool.Length)];
            var boards = new[] { main }.Concat(screens.Others).ToList();
            var from = boards[random.Next(boards.Count)];
            var what = $"step {step} act {doing}";
            Try(what, () =>
            {
                switch (doing)
                {
                    case 0: if (there.All(d => d.Id != other.Id)) there.Add(other); screens.Sync(); break;
                    case 1: there.RemoveAll(d => d.Id == other.Id); screens.Sync(); break;
                    case 2: if (boards.Count > 1 && from.Board.Tiles.Count > 0) screens.Send(from.Board.Tiles[random.Next(from.Board.Tiles.Count)], from, boards.First(b => b != from)); break;
                    case 3: screens.Turn(other.Id, random.Next(2) == 0); break;
                    case 4: screens.BringHere(); break;
                    case 5: from.AddWidget("clock", 2, 1); break;
                    case 6: from.SetEditing(!from.Editing); break;
                    case 7: if (from.Board.Tiles.Count > 0 && random.Next(2) == 0) from.ShowThemes(); else from.ShowDevices(); break;
                    case 8: if (there.Count > 1) { there.RemoveAt(1 + random.Next(there.Count - 1)); screens.Sync(); } break;
                    default: from.CloseOverlay(); from.Rebuild(); break;
                }
            });
            var now = board.AllTiles.Select(t => t.Id).ToList();
            lost.AddRange(known.Where(id => !now.Contains(id)).Select(id => $"{what}: {id}"));
            known = now.ToHashSet();
            if (now.Count != known.Count) lost.Add($"{what}: the same tile twice");
            foreach (var b in new[] { main }.Concat(screens.Others))
                if (b.Board.Columns > 0 && b.Board.Rows > 0)
                    stacked.AddRange(b.Board.Tiles.Where(t => t.Page == b.Board.Page && !b.Board.Free(t, t.X, t.Y, t.W, t.H))
                        .Select(t => $"{what}: {t.Kind} at {t.X},{t.Y} {t.W}x{t.H} in {b.Board.Columns}x{b.Board.Rows}"));
            if (threw.Count + lost.Count + stacked.Count > 6) break;
        }
        check(threw.Count == 0, $"400 random monitor changes fail nowhere ({string.Join("; ", threw.Take(3))})");
        check(lost.Count == 0, $"and lose or copy no tile ({string.Join("; ", lost.Take(3))})");
        check(stacked.Count == 0, $"and leave no tile off its screen or on another ({string.Join("; ", stacked.Take(3))})");
        foreach (var window in screens.Others.ToList()) window.Retire();
        main.Retire();
        threw.Clear();

        // ---- Bluetooth that lies, stalls and fails ----
        var radio = (BluetoothDevices.Read, BluetoothDevices.Turn, BluetoothDevices.Search, BluetoothDevices.Pair, BluetoothDevices.OpenSettings);
        var patience = Widgets.Patience;
        var (searching, opened) = (0, 0);
        BluetoothDevices.Search = tell => { searching++; return new Stop(() => searching--); };
        BluetoothDevices.OpenSettings = () => opened++;
        string Words(DependencyObject root) => string.Join("|", All<TextBlock>(root).Select(t => t.Text));
        void Press(DependencyObject root, string text) => All<Button>(root).First(b => b.Content is TextBlock t && t.Text == text)
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        FrameworkElement Widget() => Widgets.Build(new Tile { Kind = "bluetooth", W = 2, H = 2 }, () => { });

        BluetoothDevices.Read = () => Task.FromException<BtState>(new System.Runtime.InteropServices.COMException());
        var broken = Widget();
        await Task.Delay(50);
        check(Words(broken).Contains("Unavailable"), $"a Bluetooth that cannot be read says so ({Words(broken)})");

        Widgets.Patience = TimeSpan.FromMilliseconds(100);
        BluetoothDevices.Read = () => new TaskCompletionSource<BtState>().Task;
        var stalled = Widget();
        await Task.Delay(400);
        check(Words(stalled).Contains("Unavailable"), $"one that never answers is given up on ({Words(stalled)})");
        Widgets.Patience = patience;

        BluetoothDevices.Read = () => Task.FromResult(new BtState(false, Array.Empty<BtDevice>()));
        BluetoothDevices.Turn = _ => Task.FromResult(false);
        var refused = Widget();
        await Task.Delay(50);
        Press(refused, "OFF");
        await Task.Delay(50);
        check(opened == 1, "if Windows will not switch the radio, its settings are opened");

        check(BluetoothDevices.Clean("Ear\nbuds\u202Egnp.exe\0") == "Ear buds gnp.exe" && BluetoothDevices.Clean(new string('x', 500)).Length <= 61
              && BluetoothDevices.Clean("  \t ") == "" && BluetoothDevices.Clean(new string('a', 59) + "😀😀") == new string('a', 59) + "…",
            "a nearby device cannot name itself into new lines, reversed text or a wall of letters");

        BluetoothDevices.Read = () => Task.FromResult(new BtState(true, Array.Empty<BtDevice>()));
        var panel = new PairingView();
        await Task.Delay(50);
        var answers = new List<string?>();
        BluetoothDevices.Pair = async (_, ask, _) =>
        {
            var first = ask(new BtAsk(BtStep.MatchPin, "111111"));
            var second = ask(new BtAsk(BtStep.MatchPin, "222222"));
            answers.Add(await first);
            answers.Add(await second);
            return true;
        };
        panel.Seen(new[] { new BtDevice("n", "Speaker", false, null) }, pointed: false);
        Press(panel.View, "PAIR");
        await Task.Delay(50);
        check(answers is [null], "asked twice, the first question is turned down, not left waiting for ever");
        Press(panel.View, "YES, PAIR");
        await Task.Delay(100);
        check(answers is [null, ""], "and the second is answered");
        panel.Dispose();

        var (again, wait) = (PairingView.Again, Widgets.Patience);
        PairingView.Again = TimeSpan.FromMilliseconds(100);
        var power = true;
        BluetoothDevices.Read = () => Task.FromResult(new BtState(power, Array.Empty<BtDevice>()));
        var watching = new PairingView();
        await Task.Delay(50);
        watching.Seen(new[] { new BtDevice("n", "Speaker", false, null) }, pointed: false);
        power = false;
        await Task.Delay(500);
        check(Words(watching.View).Contains("Bluetooth is off.") && !Words(watching.View).Contains("Speaker"), "an open panel notices the radio going off");
        power = true;
        var before = searching;
        await Task.Delay(500);
        check(!Words(watching.View).Contains("Bluetooth is off.") && searching == before, "and looks again when it returns, with one search, not two");

        CancellationToken held = default;
        BluetoothDevices.Pair = async (_, ask, closed) =>
        {
            held = closed;
            await ask(new BtAsk(BtStep.ShowPin, "424242"));
            closed.ThrowIfCancellationRequested();
            return true;
        };
        watching.Seen(new[] { new BtDevice("k", "Keyboard", false, null) }, pointed: false);
        Press(watching.View, "PAIR");
        await Task.Delay(50);
        Press(watching.View, "CANCEL");
        await Task.Delay(300);
        check(held.IsCancellationRequested && Words(watching.View).Contains("Stopped pairing"), "a PIN to type on the device can be cancelled");

        var replies = new List<string?>();
        BluetoothDevices.Pair = async (_, ask, _) => { replies.Add(await ask(new BtAsk(BtStep.EnterPin, ""))); return true; };
        watching.Seen(new[] { new BtDevice("p", "Printer", false, null) }, pointed: false);
        Press(watching.View, "PAIR");
        await Task.Delay(50);
        Press(watching.View, "PAIR");
        check(replies.Count == 0 && All<TextBox>(watching.View).Any(), "an empty PIN is not an answer");
        watching.Dispose();

        Widgets.Patience = TimeSpan.FromMilliseconds(100);
        BluetoothDevices.Read = () => new TaskCompletionSource<BtState>().Task;
        var silent = new PairingView();
        await Task.Delay(600);
        check(Words(silent.View).Contains("could not list") && !Words(silent.View).Contains("Looking"), "a panel Windows never answers says so");
        silent.Dispose();
        (PairingView.Again, Widgets.Patience) = (again, wait);
        BluetoothDevices.Read = () => Task.FromResult(new BtState(true, Array.Empty<BtDevice>()));

        var host = new BoardWindow(new Board { Tiles = { new Tile { Kind = "bluetooth", W = 2, H = 2 } } }, Path.Combine(output, "bt.json")) { Simulating = true };
        host.Show();
        for (var i = 0; i < 25; i++)
        {
            Try($"panel {i}", () =>
            {
                host.ShowDevices();
                host.Rebuild();
                if (i % 5 == 0) host.SetTheme(Theme.Presets()[i % Theme.Presets().Count()]);
                host.Rebuild();
                if (i % 3 == 0) host.ShowThemes();
                else if (i % 3 == 1) host.SetEditing(!host.Editing);
                host.CloseOverlay();
            });
        }
        check(threw.Count == 0 && searching == 0, $"the panel opened, redrawn and closed 25 times leaves nothing looking ({searching}; {string.Join("; ", threw.Take(2))})");
        host.ShowDevices();
        host.Retire();
        check(searching == 0, "a board taken off its screen stops looking too");

        (BluetoothDevices.Read, BluetoothDevices.Turn, BluetoothDevices.Search, BluetoothDevices.Pair, BluetoothDevices.OpenSettings) = radio;

        // ---- the computer's real Bluetooth, only read and watched: counts and times, never names ----
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var actual = await BluetoothDevices.Read();
            var first = clock.ElapsedMilliseconds;
            for (var i = 0; i < 5; i++) await BluetoothDevices.Read();
            var seen = -1;
            using (BluetoothDevices.Search(list => seen = list.Count)) await Task.Delay(6000);
            for (var i = 0; i < 5; i++) BluetoothDevices.Search(_ => { }).Dispose();
            check(true, $"real Bluetooth: {actual.Paired.Count} paired, {actual.Paired.Count(d => d.Connected)} connected, {actual.Paired.Count(d => d.Battery is not null)} with battery; first read {first} ms, six in {clock.ElapsedMilliseconds} ms; {Math.Max(0, seen)} nearby ready to pair");
        }
        catch (Exception e) { check(false, $"real Bluetooth: {e.GetType().Name} {e.HResult:X8} {e.Message}"); }
    }

    private sealed class Stop(Action run) : IDisposable { public void Dispose() => run(); }

    private static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) yield return found;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var deeper in All<T>(d)) yield return deeper;
    }
}
