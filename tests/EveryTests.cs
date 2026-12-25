using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>Every widget there is, at every size, as it starts and with saved settings no one would write.</summary>
internal static class EveryTests
{
    // Every key a widget reads from the layout file.
    private static readonly string[] Keys =
    {
        "city", "countDate", "countEditor", "countName", "face", "hours", "lat", "lon", "sort", "source", "stack",
        "text", "timerMode", "unit", "app", "file", "name", "every", "folder", "turn", "_items", "_photo", "_skip",
        "_countDate", "_countEditing", "_countName", "_reminderDraft", "_reminderScroll", "_reminderUndo", "_reminders",
        "_timerDone", "_timerEnd", "_timerLeft", "_timerMinutes", "_timerPhase"
    };

    private static readonly string[] Junk =
    {
        "", "-1", "0", "999999999999999999999", "NaN", "Infinity", "-1e308", "yes", "[", "[null]", "{}", "[\"\"]",
        null!, "9999-12-31T23:59:59.9999999+00:00", "0001-01-01", "\u202E\0\r\n\t\uD800", new string('x', 100_000)
    };

    public static async Task Run(Action<bool, string> check, string output)
    {
        var sheets = Path.Combine(output, "widgets");
        Directory.CreateDirectory(sheets);
        var (fetch, sound, brightness, bluetooth, bell) = (Feed.Fetch, Sound.Read, Brightness.Read, BluetoothDevices.Read, Widgets.FocusBell);
        Feed.Fetch = _ => Task.FromResult("{}");
        Sound.Read = () => Task.FromResult(new SoundState("a", 0.4, false, new SoundOutput[] { new("a", "Speakers"), new("b", new string('y', 500)) }));
        Brightness.Read = () => Task.FromResult<int?>(70);
        BluetoothDevices.Read = () => Task.FromResult(new BtState(true, new BtDevice[] { new("a", "Headphones", true, 8) }));
        Widgets.FocusBell = () => { };

        var thrown = new List<string>();
        void Unhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            thrown.Add($"{e.Exception.GetType().Name} {e.Exception.Message} {e.Exception.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
            e.Handled = true;
        }
        Application.Current.DispatcherUnhandledException += Unhandled;

        var board = new Board();
        var window = new BoardWindow(board, Path.Combine(output, "every.json")) { Simulating = true };
        try
        {
            window.Show();
            window.Reflow(new Rect(0, 0, 1440, 852));

            // ---- built from junk, one setting at a time and all at once ----
            var built = 0;
            foreach (var kind in Widgets.All)
                foreach (var junk in Junk)
                    foreach (var (w, h) in new[] { kind.Sizes[0], kind.Sizes[^1] })
                    {
                        var t = new Tile { Kind = kind.Id, W = w, H = h };
                        foreach (var key in Keys) t.Options[key] = junk;
                        try
                        {
                            Widgets.Build(t, () => { }, () => { });
                            _ = Widgets.Menu(t, () => { }).ToList();
                            built++;
                        }
                        catch (Exception e) { thrown.Add($"{kind.Id} {w}x{h} junk of {junk?.Length}: {e.GetType().Name} {e.Message}"); }
                    }
            var odd = new Board { Tiles = { new Tile { Kind = "notes", Options = { ["text"] = Junk[^2], ["name"] = "\uDC00" } } } };
            var file = Path.Combine(output, "odd.json");
            try { odd.Save(file); built += Board.Load(file)?.Tiles.Count == 1 ? 0 : throw new InvalidDataException("layout not read back"); }
            catch (Exception e) { thrown.Add($"saving broken text: {e.GetType().Name} {e.Message}"); }
            check(thrown.Count == 0 && built > 0, $"no widget fails on saved settings no one would write ({built} built) {string.Join("; ", thrown.Distinct().Take(4))}");

            // ---- on screen at every size, redrawn, and pictured for a person to look at ----
            var tiles = Widgets.All.SelectMany(k => k.Sizes.Select(s => new Tile { Kind = k.Id, W = s.W, H = s.H })).ToList();
            thrown.Clear();
            var sheet = 0;
            var theme = board.Theme;
            while (tiles.Count > 0 && sheet < 30)
            {
                board.Tiles.Clear();
                board.Page = 0;
                foreach (var t in tiles.ToList())
                {
                    if (!Enumerable.Range(0, board.Rows).Any(y => Enumerable.Range(0, board.Columns).Any(x => board.Free(t, x, y, t.W, t.H)))) continue;
                    var spot = (from y in Enumerable.Range(0, board.Rows) from x in Enumerable.Range(0, board.Columns) where board.Free(t, x, y, t.W, t.H) select (x, y)).First();
                    (t.X, t.Y) = spot;
                    board.Tiles.Add(t);
                    tiles.Remove(t);
                }
                if (board.Tiles.Count == 0) break;
                window.Rebuild();
                window.Rebuild();
                await Task.Delay(900);
                Picture(window.Surface, Path.Combine(sheets, $"sheet{sheet++}.png"));
                window.SetEditing(true);
                await Task.Delay(100);
                window.SetEditing(false);
            }
            check(tiles.Count == 0 && thrown.Count == 0,
                $"every widget shows at every size and survives redraws ({sheet} sheets, {tiles.Count} not placed) {string.Join("; ", thrown.Distinct().Take(4))}");
        }
        finally
        {
            window.Retire();
            Application.Current.DispatcherUnhandledException -= Unhandled;
            (Feed.Fetch, Sound.Read, Brightness.Read, BluetoothDevices.Read, Widgets.FocusBell) = (fetch, sound, brightness, bluetooth, bell);
        }
    }

    private static void Picture(FrameworkElement element, string file)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
