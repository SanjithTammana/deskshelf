using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>Faults found by setting out to break the app, each kept fixed.</summary>
internal static class HardeningTests
{
    public static async Task Run(Action<bool, string> check, string output, IReadOnlyList<string> shortcuts)
    {
        var folder = Path.Combine(output, "hardening");
        Directory.CreateDirectory(folder);

        // ---- the layout file ----
        var file = Path.Combine(folder, "board.json");
        var saved = new Board { Tiles = { new Tile { Kind = "clock", W = 2 } } };
        saved.Save(file);
        saved.Save(file);
        File.Delete(file);
        check(Board.Load(file)?.Tiles.Count == 1, "a layout file that has gone is read from its copy");

        var full = new Board { Columns = 1, Rows = 1 };
        for (var i = 0; i < Board.MostPages; i++) full.Put(new Tile { Page = i, Apps = { shortcuts[0] } }, 0, 0);
        var big = new Tile { Kind = "clock", W = 4, H = 2 };
        check(!full.Settle(big, 0, 0) && big is { W: 4, H: 2 }, "a tile with nowhere to go keeps its size");

        // ---- apps on a second screen ----
        var two = new Board { Screens = { ["desk"] = new ScreenLayout { Tiles = { new Tile { Apps = { shortcuts[0] } } } } } };
        two.Route(new[] { shortcuts[0] });
        check(two.Tiles.Count == 0, "an app already on a second screen is not added again to the first");

        // ---- words from elsewhere ----
        var day = DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var calendar = $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nDTSTART:{day}T120000\r\nSUMMARY:Lunch\u202E\\nnow {new string('x', 5000)}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var title = Ics.Read(calendar, DateTime.Today, DateTime.Today.AddDays(1)).Single().Title;
        check(title.StartsWith("Lunch now x", StringComparison.Ordinal) && title.Length is > 290 and <= 301, "an invitation's title is one plain line of a sensible length");

        var sliver = Path.Combine(folder, "sliver.png");
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 5000, 96, 96, PixelFormats.Bgr32, null, new byte[20_000], 4)));
        using (var stream = File.Create(sliver)) png.Save(stream);
        check(Palette.FromFile(sliver) is null, "a picture a pixel wide is turned away before it is opened out");

        // ---- a driver that hangs ----
        var lane = new Lane();
        using var gate = new ManualResetEventSlim();
        var held = Enumerable.Range(0, 8).Select(_ => lane.Run(() => { gate.Wait(); return 1; })).ToList();
        var ninth = lane.Run(() => 1);
        check(ninth.IsFaulted && held.All(t => !t.IsCompleted), "behind a hung driver the queue stops growing");
        gate.Set();
        await Task.WhenAll(held);
        await Task.Delay(50);
        check(await lane.Run(() => 2) == 2, "and works again when it lets go");

        // ---- stopping before anything was themed ----
        var notes = Path.Combine(Paths.Data, "running-icons");
        if (!Directory.Exists(notes))
        {
            var threw = false;
            try { new RunningIcons().Stop(); }
            catch (IOException) { threw = true; }
            check(!threw, "stopping with nothing ever themed is not an error");
        }

        // ---- the board ----
        var board = new Board
        {
            Tiles =
            {
                new Tile { Id = "carried", Apps = { shortcuts[0] } },
                new Tile { Id = "stays", Apps = { shortcuts[1] }, X = 3 },
                new Tile { Id = "under", Apps = { shortcuts[2] }, Page = 1 }
            }
        };
        var window = new BoardWindow(board, Path.Combine(folder, "window.json")) { Simulating = true };
        var removed = new List<string>();
        _ = new ScreenManager(window, () => new List<Display>()) { Removed = removed.AddRange };
        try
        {
            window.Show();
            window.Reflow(new Rect(0, 0, 1440, 852));
            var carried = board.Tiles[0];
            window.Press(carried, window.Centre(carried), null);
            window.Move(new Point(900, 500));
            window.CarryOver(1);
            var there = carried.Page;
            window.GoTo(0);
            check(there == 1 && carried.Page == 0, "a tile carried to another page and never dropped goes back");

            window.RemoveTile(carried);
            var atOnce = removed.Count;
            window.UndoRemoval();
            check(atOnce == 0 && removed.Count == 0 && board.Tiles.Contains(carried), "a pin is not dropped while its removal can be undone");
            window.RemoveTile(carried);
            await Task.Delay(8600);
            check(removed.SequenceEqual(new[] { "carried" }), "and is once it cannot");

            var made = new Tile { Kind = "custom", W = 4, H = 4, Blocks = new() { new Block { Source = "text", Text = "a", W = 2, H = 2 }, new Block { Source = "text", Text = "b", X = 6, Y = 6, W = 2, H = 2 } } };
            board.Tiles.Add(made);
            window.Rebuild();
            window.BuildWidget(made);
            window.Resize(1, 1);
            window.SaveWidget();
            check(made is { W: 1, H: 1, Blocks.Count: 2 }, "saving a widget smaller keeps the pieces that do not fit");
            window.BuildWidget(made);
            window.SaveWidget();
            check(made.Blocks!.Any(b => (b.X, b.Y) == (6, 6)), "and saving it again leaves them where they were");
            var (copy, problem) = (BoardWindow.WriteClipboard, "");
            BoardWindow.WriteClipboard = text => problem = text;
            window.ShareWidget(made);
            BoardWindow.WriteClipboard = copy;
            check(Library.Read(problem).Item is { Blocks.Count: 1 }, "what is shared is what is on show");

            check(!Opening.Allowed(@"\\?\C:\x\MACROS~1.DOC", null), "a device path is not opened");

            window.Close();
            var pinned = new Board { Tiles = { new Tile { Id = "gone", Apps = { shortcuts[0] } } } };
            var closing = new BoardWindow(pinned, Path.Combine(folder, "closing.json")) { Simulating = true };
            var dropped = new List<string>();
            _ = new ScreenManager(closing, () => new List<Display>()) { Removed = dropped.AddRange };
            closing.Show();
            closing.RemoveTile(pinned.Tiles[0]);
            closing.Close();
            check(dropped.SequenceEqual(new[] { "gone" }), "closing inside the undo window still drops the pin");
        }
        finally { window.Close(); }
    }
}
