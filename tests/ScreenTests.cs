using System.Windows;

namespace DeskShelf;

/// <summary>Several monitors, made up: plugging in and out, keeping layouts, and moving tiles between them.</summary>
internal static class ScreenTests
{
    public static void Run(Action<bool, string> check, string output, List<string> shortcuts)
    {
        static Display Monitor(string id, double x, double width, double height, double scale = 1, bool primary = false, string? model = null) =>
            new(id, model ?? id.Split('#')[0], new Rect(x, 0, width, height), new Rect(x, 0, width, height - 40 * scale), scale, primary);

        var laptop = Monitor("LAPTOP#1", 0, 2880, 1800, 2, primary: true);
        var desk = Monitor("DELL#A", 2880, 1920, 1080);
        var tall = Monitor("LG#B", -1080, 1080, 1920);
        var there = new List<Display> { laptop };

        var file = Path.Combine(output, "screens.json");
        var board = new Board { Tiles = { new Tile { Kind = "clock", W = 2 }, new Tile { Id = "tools", Name = "Tools", Apps = { shortcuts[0], shortcuts[1] } } } };
        board.Tiles[1].Y = 2;
        var main = new BoardWindow(board, file) { Simulating = true };
        main.Show();
        var removed = new List<string>();
        var screens = new ScreenManager(main, () => there.ToList()) { Removed = removed.AddRange };

        screens.Sync();
        check(!screens.Others.Any() && screens.Extra.Count == 0 && main.ScreensMenu() is null, "one screen: nothing changes and no Screens menu");

        there.AddRange(new[] { desk, tall });
        screens.Sync();
        var second = screens.On(desk.Id)!;
        check(screens.Others.Count() == 2 && board.Screens.Count == 2 && second.Board.Tiles.Count == 1 && second.Board.Tiles[0].Kind == "clock",
            "each new screen gets its own board, starting with a clock");
        // The grid, not the window's size: Windows holds a window to the screens that are really there.
        var upright = screens.On(tall.Id)!.Board;
        check((second.Board.Columns, second.Board.Rows) == (18, 9) && (upright.Columns, upright.Rows) == (10, 17),
            $"each board is laid out for its own screen ({second.Board.Columns}x{second.Board.Rows} and {upright.Columns}x{upright.Rows})");
        check(screens.Extra.Select(e => e.Number).SequenceEqual(new[] { 2, 3 }) && main.ScreensMenu()!.Items.Count == 2, "the menu lists the other screens");

        var tools = board.Tiles[1];
        screens.Send(tools, main, second);
        check(!board.Tiles.Contains(tools) && second.Board.Tiles.Contains(tools) && second.Board.Tiles.All(t => second.Board.Free(t, t.X, t.Y, t.W, t.H)),
            "a folder moves to another screen without overlapping");
        check(removed.Count == 0, "moving a tile between screens keeps its pin");
        check(main.Searchable().Any(f => f.Title == Board.Stem(shortcuts[0])), "search finds apps on every screen");

        second.Board.Tiles.First(t => t.Kind == "clock").X = 4;
        second.Board.Page = 0;
        var placed = second.Board.Tiles.Select(t => (t.Id, t.X, t.Y)).OrderBy(t => t.Id).ToList();
        there.Remove(desk);
        screens.Sync();
        check(screens.On(desk.Id) is null && board.Screens[desk.Id].Tiles.Count == 2 && screens.Away == 1, "unplugging a screen keeps its layout");

        board.Save(file);
        var loaded = Board.Load(file)!;
        check(loaded.Screens.Count == 2 && loaded.Screens[desk.Id].Tiles.Count == 2 && loaded.AllTiles.Count() == board.AllTiles.Count(), "layouts of every screen survive a restart");

        there.Add(desk);
        screens.Sync();
        check(screens.On(desk.Id)!.Board.Tiles.Select(t => (t.Id, t.X, t.Y)).OrderBy(t => t.Id).SequenceEqual(placed), "plugging it back in puts everything where it was");

        // the same monitor in another socket
        var moved = Monitor("DELL#C", 2880, 1920, 1080, model: desk.Model);
        there.Remove(desk);
        there.Add(moved);
        screens.Sync();
        check(!board.Screens.ContainsKey(desk.Id) && screens.On(moved.Id)!.Board.Tiles.Count == 2, "a monitor moved to another socket keeps its layout");

        screens.Turn(moved.Id, false);
        check(screens.On(moved.Id) is null && board.Screens[moved.Id].Tiles.Count == 2 && !screens.Extra.First(e => e.Display.Id == moved.Id).On, "a screen can be turned off");
        screens.Sync();
        check(screens.On(moved.Id) is null, "and stays off");
        screens.Turn(moved.Id, true);
        check(screens.On(moved.Id)!.Board.Tiles.Count == 2, "turning it on brings its layout back");

        var before = main.Board.Theme;
        var other = screens.On(moved.Id)!;
        var redrawn = 0;
        other.Rebuilt += () => redrawn++;
        main.SetTheme(Theme.Presets()[2]);
        check(redrawn >= 1, "a theme chosen on the main screen shows on the others");
        main.CloseOverlay();
        main.SetTheme(before);
        main.Keep();

        there.Remove(moved);
        screens.Sync();
        screens.BringHere();
        check(board.Tiles.Any(t => t.Id == "tools") && board.Tiles.All(t => board.Free(t, t.X, t.Y, t.W, t.H)) && screens.Away == 0,
            "apps on an unplugged screen can be brought to the main one");

        var group = board.Tiles.First(t => t.Id == "tools");
        board.Tiles.Remove(group);
        main.Rebuild();
        main.SetEditing(true);
        main.SetEditing(false);
        main.AddWidget("clock", 1, 1);
        check(removed.Contains("tools"), "a folder removed from every screen has its pins removed");

        check(Display.ModelOf(@"\\?\DISPLAY#DEL40F4#5&2a9b&0&UID4352#{e6f07b5f}") == "DEL40F4", "a monitor's make and model is read from its path");
        var real = Display.Connected();
        check(real.Count >= 1 && real.Count(d => d.Primary) == 1 && real.All(d => d.Work.Width > 0 && d.Scale >= 1 && d.Id.Length > 0), $"the real monitors are read ({real.Count})");

        foreach (var window in screens.Others.ToList()) window.Retire();
        main.Retire();
        var narrow = new Rect(2880, 0, 1920, 1032);
        check(Flyout.Above(new Point(4795, 1050), narrow, new System.Windows.Size(300, 200), 8) == new Point(4492, 824)
            && Flyout.Above(new Point(2881, 1050), narrow, new System.Windows.Size(300, 200), 8) == new Point(2888, 824)
            && Flyout.Above(new Point(3000, 1050), narrow, new System.Windows.Size(3000, 2000), 8) == new Point(2888, 0), "a group's flyout stays on the screen it was opened on");
        OnRealMonitors(check, output, real);
    }

    // With more than one monitor plugged in, boards are made on the real ones, unseen, and measured:
    // monitors scaled differently from each other are where placing a window goes wrong.
    private static void OnRealMonitors(Action<bool, string> check, string output, IReadOnlyList<Display> real)
    {
        foreach (var (d, i) in real.Where(d => !d.Primary).Select((d, i) => (d, i)))
        {
            var window = new BoardWindow(new Board { Tiles = { new Tile { Kind = "clock", W = 2, H = 1 } } }, Path.Combine(output, "real.json"), d) { Simulating = true };
            window.Show();
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            string Where()
            {
                window.UpdateLayout();
                GetWindowRect(handle, out var r);
                var canvas = (FrameworkElement)window.Surface;
                return $"window {r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top} at {GetDpiForWindow(handle)} dpi, drawn {canvas.ActualWidth * GetDpiForWindow(handle) / 96.0:F0}x{canvas.ActualHeight * GetDpiForWindow(handle) / 96.0:F0}; monitor work {d.Work.X},{d.Work.Y} {d.Work.Width}x{d.Work.Height} at {d.Scale * 96:F0} dpi";
            }
            bool Right()
            {
                window.UpdateLayout();
                GetWindowRect(handle, out var r);
                var (dpi, canvas) = (GetDpiForWindow(handle), (FrameworkElement)window.Surface);
                return r.Left == (int)d.Work.X && r.Top == (int)d.Work.Y && r.Right - r.Left == (int)d.Work.Width && r.Bottom - r.Top == (int)d.Work.Height
                    && dpi == (uint)Math.Round(d.Scale * 96) && Math.Abs(canvas.ActualWidth * dpi / 96.0 - d.Work.Width) <= 2 && Math.Abs(canvas.ActualHeight * dpi / 96.0 - d.Work.Height) <= 2;
            }
            var first = Right();
            check(first, $"real monitor {i + 2}: the board covers its work area at its scale ({Where()})");
            // Sleep, unplugging and scaling changes make Windows move windows about on its own.
            SetWindowPos(handle, IntPtr.Zero, 100, 100, 800, 600, 0x4 | 0x10);
            window.MoveTo(d);
            var back = Right();
            check(back, $"real monitor {i + 2}: a board Windows moved is put back ({Where()})");
            window.Retire();

            var popup = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight, ShowActivated = false, ShowInTaskbar = false, Left = -10000,
                Content = new System.Windows.Controls.Border { Width = 300, Height = 200 }
            };
            popup.Show();
            var click = new Point(d.Work.Right - 5, Math.Min(d.Work.Bottom + 5, d.Bounds.Bottom - 1)); // on that taskbar
            Display.Place(popup, click, (work, size, scale) => Flyout.Above(click, work, size, 8 * scale));
            GetWindowRect(new System.Windows.Interop.WindowInteropHelper(popup).Handle, out var p);
            check(p.Left >= d.Work.X && p.Right <= d.Work.Right && p.Top >= d.Work.Y && p.Bottom <= d.Work.Bottom && Math.Abs(p.Right - p.Left - 300 * d.Scale) <= 2,
                $"real monitor {i + 2}: a group opens above its own taskbar, sized for that screen ({p.Left},{p.Top} {p.Right - p.Left}x{p.Bottom - p.Top})");
            popup.Close();
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Box r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
