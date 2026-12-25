using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>Replays gestures through the real handlers (no mouse) and saves pictures of the result.</summary>
internal static class SelfTest
{
    public static void Run(Application app, string output)
    {
        output = Path.GetFullPath(output); // Windows' shortcut calls refuse forward slashes
        Directory.CreateDirectory(output);
        var lines = new List<string>();
        var failed = 0;
        void Check(bool ok, string what) { lines.Add((ok ? "PASS " : "FAIL ") + what); if (!ok) failed++; }

        // Nothing here may touch the real layout, pins or desktop: data and pins live under the output folder.
        Paths.Use(Path.Combine(output, "data"));
        // Never this computer's own Downloads or Pictures.
        var (downloads, pictured) = (Directory.CreateDirectory(Path.Combine(output, "downloads")).FullName, Directory.CreateDirectory(Path.Combine(output, "pictures")).FullName);
        FileItems.Downloads = () => downloads;
        FileItems.Pictures = () => pictured;
        FakeApps.Make(Path.Combine(output, "apps"), DateTime.Now);
        var shortcuts = MakeShortcuts(Path.Combine(output, "shortcuts"));
        var pinFolder = MakeShortcuts(Path.Combine(output, "taskbar"), "Google Chrome", "Notepad", "Command Prompt");
        Match.TaskbarFolder = Path.GetDirectoryName(pinFolder[0])!;

        app.Startup += async (_, _) =>
        {
            try
            {
                var board = Board.Seed(Array.Empty<string>());
                var window = new BoardWindow(board, Path.Combine(output, "board.json")) { Simulating = true };
                window.Reflow(new Rect(0, 0, 1024, 728)); // fits the smallest screen the test runs on
                board.Tiles.Clear();
                foreach (var t in Board.Seed(shortcuts).Tiles) board.Put(t, t.X, t.Y);
                foreach (var s in shortcuts) board.Seen.Add(s);
                window.Rebuild();
                window.Show();
                await Task.Delay(800);
                Snapshot(window.Surface, Path.Combine(output, "board.png"));

                var group = board.Tiles.First(t => t.Name == "IDEs");
                var single = board.Tiles.First(t => t.Kind == "apps" && t.Apps.Count == 1);

                window.Rest(group, window.Centre(group));
                await Task.Delay(250);
                Check(window.Open is null, "passing over a group does not open it at once");
                await Task.Delay(400);
                Check(window.Open == group, "resting on a group opens it");
                await Task.Delay(200);
                Snapshot(window.Surface, Path.Combine(output, "open.png"));

                var start = window.Centre(group);
                window.Press(group, start, null);
                window.Move(new Point(start.X + 5, start.Y + 3));
                Check(window.Open == group, "a slightly shaky press is not yet a drag");
                var empty = new Point(start.X + 420, start.Y + 330);
                window.Move(new Point(start.X + 20, start.Y + 10));
                window.Rest(group, empty);
                await Task.Delay(400);
                Check(window.Open is null, "no panel while dragging");
                window.Move(empty);
                window.Release(empty);
                window.Rest(group, empty);
                await Task.Delay(400);
                Check(window.Open is null, "no panel right after a drop");
                Check(Vector.Subtract((Vector)window.Centre(group), (Vector)start).Length > 300, "the group moved");

                // the open group covers its tile; where the press lands decides what a drag takes
                async Task<Point> Reopen()
                {
                    window.Away(group);
                    var spot = window.Centre(group);
                    window.Rest(group, spot);
                    await Task.Delay(600);
                    return spot;
                }
                var here = await Reopen();
                var face = new Rect(here.X - (group.W * 104 - 12) / 2.0, here.Y - (group.H * 104 - 12) / 2.0, group.W * 104 - 12, group.H * 104 - 12);
                Check(window.OpenBounds.Contains(face), "an open group covers its tile, leaving nothing underneath it");
                var held = group.Apps.Count;
                window.PressOpen(group, group.Apps[0], here);
                window.Move(start);
                window.Release(start);
                Check(group.Apps.Count == held && (window.Centre(group) - start).Length < 80, "dragging from where the pointer rested moves the whole group");
                here = await Reopen();
                window.PressOpen(group, null, new Point(here.X, window.OpenBounds.Top + 14));
                window.Move(new Point(empty.X, window.OpenBounds.Top + 14));
                Check(window.Open is null, "the open group folds away once a drag starts");
                window.Release(empty);
                Check(group.Apps.Count == held, "dragging by its name moves the group too");
                here = await Reopen();
                var taken = group.Apps[^1];
                var aside = here + new Vector(40, 40);
                window.PressOpen(group, taken, aside);
                window.Move(start);
                window.Release(start);
                Check(!group.Apps.Contains(taken) && board.Tiles.Any(t => t.Apps.SequenceEqual(new[] { taken })), "moving to another app first, then dragging, takes that app out");
                window.Away(group);
                window.Rest(group, window.Centre(group) + new Vector(group.W * 52 - 14, group.H * 52 - 14));
                await Task.Delay(600);
                Check(window.Open is null, "resting on the resize corner does not open the group");

                window.Press(single, window.Centre(single), single.Apps[0]);
                var other = board.Tiles.First(t => t != single && t.Kind == "apps" && t.Apps.Count == 1);
                var over = window.Centre(other);
                window.Press(other, over, other.Apps[0]);
                window.Move(window.Centre(group));
                window.Release(window.Centre(group));
                Check(!board.Tiles.Contains(other) && group.Apps.Count > 1, "dropping a tile on a group joins it");

                var clock = board.Tiles.First(t => t.Kind == "clock");
                var onClock = window.Centre(clock);
                window.Press(single, window.Centre(single), single.Apps[0]);
                window.Move(onClock);
                window.Release(onClock);
                Check(board.Tiles.All(t => board.Free(t, t.X, t.Y, t.W, t.H)), "no tiles overlap");

                var pulled = group.Apps[^1];
                var count = group.Apps.Count;
                window.Pull(group, pulled, window.Centre(group));
                var far = new Point(window.Width - 150, window.Height - 150);
                window.Move(far);
                window.Release(far);
                Check(group.Apps.Count == count - 1 && board.Tiles.Any(t => t.Apps.SequenceEqual(new[] { pulled })), "dragging an app out gives it its own tile");

                // give it somewhere with room to grow, however the small screen arranged the rest
                (group.W, group.H) = (1, 1);
                (group.X, group.Y) = Enumerable.Range(0, board.Columns).SelectMany(x => Enumerable.Range(0, board.Rows).Select(y => (x, y))).First(p => board.Free(group, p.x, p.y, 2, 2));
                window.Rebuild();
                var corner = window.Centre(group) - new Vector(group.W * 52 - 16, group.H * 52 - 16);
                window.Press(group, corner, null, grip: true);
                var bigger = new Point(corner.X + 180, corner.Y + 180);
                window.Move(bigger);
                window.Release(bigger);
                Check(group.W == 2 && group.H == 2 && board.Tiles.All(t => board.Free(t, t.X, t.Y, t.W, t.H)), $"corner resize works without overlap ({group.W}x{group.H})");

                var fake = Path.Combine(output, "Brand New App 2.0.lnk");
                File.Copy(shortcuts[0], fake, true);
                board.Route(new[] { fake });
                Check(board.Tiles.Any(t => t.Name == Board.NewGroup && t.Apps.Contains(fake)), "a new shortcut lands in the New group");
                var newer = Path.Combine(output, "Brand New App 3.0.lnk");
                File.Move(fake, newer, true);
                board.Route(new[] { newer });
                var where = board.Tiles.Where(t => t.Apps.Contains(newer) || t.Apps.Contains(fake)).SelectMany(t => t.Apps).Where(a => a.Contains("Brand New")).ToList();
                Check(where.SequenceEqual(new[] { newer }), "an updated version takes the old one's place");

                window.Rebuild();
                var moving = board.Tiles.First(t => t.Kind == "apps");
                var from = window.Centre(moving);
                window.Press(moving, from, null);
                var frames = 0;
                var watch = Stopwatch.StartNew();
                EventHandler tick = (_, _) => { frames++; window.Move(new Point(from.X + 250 * Math.Sin(frames / 15.0), from.Y + 150 * Math.Sin(frames / 11.0))); };
                CompositionTarget.Rendering += tick;
                await Task.Delay(2000);
                CompositionTarget.Rendering -= tick;
                lines.Add($"INFO drag frame callbacks per second: {frames / watch.Elapsed.TotalSeconds:F0}");
                window.Release(from);

                var pinned = board.Tiles.First(t => t.Name == "Google");
                var link = Pins.Make(PinTarget.Group(pinned), true, Path.Combine(output, "pins"), Path.Combine(output, "pins"));
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                var made = shell.CreateShortcut(link);
                Check(((string)made.Arguments).Contains(pinned.Id) && File.Exists(((string)made.IconLocation).Split(',')[0]), "taskbar shortcut has its group and icon");

                var flyout = Flyout.Body(pinned, true, _ => { });
                flyout.Measure(new Size(800, 800));
                flyout.Arrange(new Rect(flyout.DesiredSize));
                Snapshot(flyout, Path.Combine(output, "flyout.png"));
                Snapshot(Sheet(shortcuts), Path.Combine(output, "sheet.png"));

                // every widget at every size builds and finds a place
                var broken = new List<string>();
                foreach (var kind in Widgets.All)
                    foreach (var (w, h) in kind.Sizes)
                    {
                        board.Tiles.Clear();
                        window.Rebuild();
                        window.AddWidget(kind.Id, w, h);
                        await Task.Delay(30);
                        if (board.Tiles.Count != 1) broken.Add($"{kind.Id} {w}x{h}");
                    }
                Check(broken.Count == 0, "every widget size can be added " + string.Join(", ", broken));

                board.Tiles.Clear();
                void Widget(string kind, int w, int h, int x, int y) => board.Put(new Tile { Kind = kind, W = w, H = h }, x, y);
                Widget("clock", 2, 2, 0, 0);
                Widget("system", 4, 2, 2, 0);
                Widget("tasks", 3, 3, 6, 0);
                Widget("calendar", 2, 2, 9, 0);
                Widget("battery", 1, 1, 0, 2);
                Widget("clock", 1, 1, 1, 2);
                Widget("notes", 2, 2, 2, 2);
                Widget("media", 2, 1, 4, 2);
                foreach (var t in Board.Seed(shortcuts).Tiles.Where(t => t.Kind == "apps")) board.Put(t, t.X - 4, t.Y + 3);
                board.Tiles.First(t => t.Kind == "notes").Options["text"] = "ship the desk\nbuy coffee";

                foreach (var theme in Theme.Presets())
                {
                    window.SetTheme(theme);
                    await Task.Delay(theme.Name == "Nothing" ? 6000 : 3500);
                    Snapshot(window.Surface, Path.Combine(output, $"theme-{theme.Name[..3]}.png"));
                }
                Check(Look.InkColor == Theme.Parse(Theme.Presets()[^1].Ink), "switching themes changes the ink colour");

                window.SetTheme(Theme.Presets()[2]);
                window.Change(t => t with { Ink = "#7A1F3D" });
                Check(board.MyThemes.Count == 1 && board.Theme.Custom && board.Theme.Ink == "#7A1F3D" && Theme.Presets()[2].Ink != "#7A1F3D", "changing a built-in theme makes your own copy");
                window.RenameTheme("Wine");
                window.Change(t => t with { Glass = 0.68 });
                Check(board.MyThemes.Count == 1 && board.MyThemes[0].Name == "Wine" && board.MyThemes[0].Glass == 0.68, "your theme can be renamed and edited in place");
                window.NewTheme();
                window.DeleteTheme();
                Check(board.MyThemes.Count == 1 && board.Theme.Name == "Nothing", "new themes can be added and deleted");

                // preview: the board changes, the saved file does not, until Keep
                var saved = Path.Combine(output, "preview.json");
                window.ShowThemes();
                window.SetTheme(Theme.Presets()[3]);
                window.Change(t => t with { Ink = "#2F6B5E" });
                board.Save(saved);
                Check(window.Previewing && Board.Load(saved)!.Theme.Name == "Nothing" && Board.Load(saved)!.MyThemes.Count == 1 && board.Theme.Ink == "#2F6B5E", "a preview shows on the board but is not saved");
                window.CloseOverlay();
                Check(!window.Previewing && board.Theme.Name == "Nothing" && board.MyThemes.Count == 1 && Look.InkColor == Theme.Parse(board.Theme.Ink), "Cancel puts the old theme back");
                window.ShowThemes();
                window.SetTheme(Theme.Presets()[1]);
                window.Keep();
                board.Save(saved);
                Check(!window.Previewing && Board.Load(saved)!.Theme.Name == "Graphite", "Keep makes it stick");
                window.SetTheme(Theme.Presets()[0]);
                Check(window.Surface.Children.Count > 0 && !window.Editing, "outside editing");

                var onBoard = window.Surface.Children.OfType<Border>().Select(b => new Rect(Canvas.GetLeft(b), Canvas.GetTop(b), b.Width, b.Height)).Where(r => !double.IsNaN(r.Width)).ToList();
                board.Tiles.Add(new Tile { X = 0, Y = 0 });
                board.Tiles.Add(new Tile { X = board.Columns - 1, Y = board.Rows - 1 });
                var (topLeft, bottomRight) = (window.Centre(board.Tiles[^2]), window.Centre(board.Tiles[^1]));
                board.Tiles.RemoveRange(board.Tiles.Count - 2, 2);
                Check(Math.Abs(topLeft.X - (window.Width - bottomRight.X)) <= 1 && Math.Abs(topLeft.Y - (window.Height - bottomRight.Y)) <= 1, $"equal margins left and right ({topLeft.X - 46:F0}/{window.Width - bottomRight.X - 46:F0}), top and bottom ({topLeft.Y - 46:F0}/{window.Height - bottomRight.Y - 46:F0})");
                lines.Add($"INFO editing before panel tests: {window.Editing}");
                window.ShowThemes();
                var at0 = window.PanelBounds;
                window.SetTheme(board.MyThemes[0] with { });
                var at1 = window.PanelBounds;
                window.SetTheme(Theme.Presets()[2]);
                var at2 = window.PanelBounds;
                Check(at0 == at1 && at1 == at2, $"the theme panel stays put when switching themes ({at0.X:F0},{at0.Y:F0} {at0.Height:F0} / {at1.Height:F0} / {at2.Height:F0})");
                window.MovePanel(new Point(300, 40));
                window.SetTheme(Theme.Presets()[4]);
                Check(window.PanelBounds.X == 300, "a dragged panel stays where it was put");
                window.Change(t => t with { Taskbar = "#FFFFFF" });
                Check(board.Theme.Bar == "#FFFFFF" && Theme.Luminance(board.Theme.BarColor) <= 0.5, "a white taskbar is deepened so its text stays readable");
                Check(Theme.Presets().All(t => Theme.Luminance(t.BarColor) <= 0.5) && Theme.Presets().Select(t => t.Bar).Distinct().Count() == Theme.Presets().Length, "every built-in theme has its own taskbar colour");
                window.CloseOverlay();

                // the taskbar identity is set on, and fully removed from, a window of our own
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                RunningIcons.Apply(handle, "DeskShelf.Icon.test", "\"" + Environment.ProcessPath + "\"", "Test", Path.Combine(output, "test.ico"));
                var themed = RunningIcons.Identity(handle);
                RunningIcons.Release(handle, null);
                Check(themed == "DeskShelf.Icon.test" && string.IsNullOrEmpty(RunningIcons.Identity(handle)), "a window's taskbar identity can be set and fully removed");

                var twins = Path.Combine(output, "twins");
                if (Directory.Exists(twins)) Directory.Delete(twins, true);
                var twin = PinTarget.Group(new Tile { Id = "one", Name = "Group", Apps = new() { shortcuts[0] } });
                var twin2 = twin with { Key = "two", Arguments = "--group two" };
                var entry1 = Pins.Make(twin, true, Path.Combine(output, "pins"), twins);
                var entry2 = Pins.Make(twin2, true, Path.Combine(output, "pins"), twins);
                var renamed = Pins.Make(twin with { Name = "Work" }, true, Path.Combine(output, "pins"), twins);
                Check(Path.GetFileName(entry1) == "Group.lnk" && Path.GetFileName(entry2) == "Group 2.lnk", "two groups with one name keep separate Start entries");
                Check(Directory.GetFiles(twins).Length == 2 && !File.Exists(entry1) && File.Exists(renamed), "a renamed group replaces its own Start entry only");

                var layout = Path.Combine(output, "recover.json");
                var kept = new Board { Tiles = { new Tile { Name = "Kept", Apps = { shortcuts[0] } } } };
                kept.Save(layout);
                kept.Save(layout);
                File.WriteAllText(layout, "{ \"Tiles\": [ {");
                Check(Board.Load(layout)?.Tiles is [{ Name: "Kept" }], "a half-written layout file falls back to the copy before it");

                var lostApp = Board.StorePrefix + "Not.Installed_abc!App";
                var ghost = new Board { Columns = 12, Rows = 6, Tiles = { new Tile { Apps = { lostApp } } } };
                var drawn = Look.Icon(lostApp, true, 42);
                Check(drawn.Source is not null, "an app with no readable icon gets a placeholder instead of stopping the app");
                ghost.Discover(new List<(string, string)> { ("Other", "Other!App") });
                Check(!Board.Exists(lostApp) && ghost.Tiles.Count == 1, "an uninstalled app is hidden and its place kept");
                Board.Gone = new(StringComparer.OrdinalIgnoreCase);

                var photo = Path.Combine(output, "broken.jpg");
                File.WriteAllText(photo, "not a picture");
                Check(Wallpaper.Render(new Theme { Pattern = "Photo", Photo = photo }, 320, 200) is not null, "an unreadable background photo falls back to the plain colors");

                var small = new byte[64 * 64 * 4];
                for (var y = 24; y < 40; y++) for (var x = 28; x < 36; x++) small[(y * 64 + x) * 4 + 3] = 255;
                Check(Icons.Fit(small, 64).Size == 19, "a tiny symbol is enlarged to match other icons");

                var edgeTile = window.Board.Tiles.First(x => x.Kind == "apps" && x.W == 1 && x.H == 1);
                if (window.Board.Nearest(edgeTile, window.Board.Columns - 1, window.Board.Rows - 1) is var (ex, ey)) (edgeTile.X, edgeTile.Y) = (ex, ey);
                var (farX, farY) = (edgeTile.X, edgeTile.Y);
                var work = new Rect(window.Left, window.Top, window.Width, window.Height);
                window.Reflow(new Rect(0, 0, 800, 600));
                Check(farX >= window.Board.Columns && edgeTile.Home is not null && window.Board.Tiles.All(x => x.X + x.W <= window.Board.Columns && x.Y + x.H <= window.Board.Rows), "on a smaller screen every tile moves into view");
                window.Reflow(work);
                Check((edgeTile.X, edgeTile.Y) == (farX, farY) && edgeTile.Home is null, "tiles return to their places on the usual screen");

                var none = new List<string>();
                var black = RunningIcons.ButtonId("app", "black", none);
                Check(black != RunningIcons.ButtonId("app", "gold", none) && black == RunningIcons.ButtonId("app", "black", none), "each look gives a running app a new button identity");
                Check(RunningIcons.ButtonId("app", "gold", new List<string> { black }) == black, "a button pinned from a themed one keeps the pin's identity");

                var dropped = Path.Combine(output, "notes-to-drop.txt");
                File.WriteAllText(dropped, "x");
                var had = board.Tiles.Count;
                window.AddFiles(new[] { dropped }, new Point(900, 600));
                Check(board.Tiles.Count == had + 1 && board.Tiles[^1].Apps[0] == dropped, "a file dragged in gets its own tile");
                board.Tiles.RemoveAt(board.Tiles.Count - 1);
                window.Rebuild();

                var tasks = board.Tiles.First(t => t.Kind == "tasks");
                var menu = window.BuildMenu(board.Tiles.First(t => t.Name == "IDEs"), shortcuts.First(x => x.Contains("PyCharm")));
                var headers = menu.Items.OfType<MenuItem>().Select(m => (string)m.Header).ToList();
                Check(headers.Contains("Pin PyCharm to taskbar") && headers.Contains("Pin group to taskbar"), "right-click on an app offers pinning it or its group");
                var sizes = window.BuildMenu(tasks, null).Items.OfType<MenuItem>().First(m => (string)m.Header == "Size").Items.Count;
                Check(sizes == Widgets.Find("tasks")!.Sizes.Length, "widgets offer their sizes on right-click");

                menu.IsOpen = true;
                await Task.Delay(600);
                Snapshot(menu, Path.Combine(output, "menu.png"));
                menu.IsOpen = false;

                // speed: what a click costs, and what the edit-mode animation costs while it runs
                double Cost(Action act) { var clock = Stopwatch.StartNew(); act(); window.UpdateLayout(); return clock.Elapsed.TotalMilliseconds; }
                var themeMs = (Cost(() => window.SetTheme(Theme.Presets()[1])) + Cost(() => window.SetTheme(Theme.Presets()[0]))) / 2;
                var editMs = Cost(() => window.SetEditing(true));
                await Task.Delay(1500);
                var self = Process.GetCurrentProcess();
                var spent = self.TotalProcessorTime;
                await Task.Delay(4000);
                self.Refresh();
                lines.Add($"SPEED theme switch {themeMs:F0} ms, enter edit {editMs:F0} ms, edit mode CPU {(self.TotalProcessorTime - spent).TotalSeconds / 4:P0} of a core");
                window.SetEditing(false);
                window.SetEditing(false);
                await Task.Delay(1000);
                Apps.Installed(); // the running app reads this in the background at start
                foreach (var (what, act) in new (string, Action)[]
                {
                    ("open group", () => window.Expand(board.Tiles.First(t => t.Name == "IDEs"))), ("close group", window.Collapse),
                    ("enter edit", () => window.SetEditing(true)), ("leave edit", () => window.SetEditing(false)),
                    ("widgets", window.ShowGallery), ("apps", window.ShowApps), ("themes", window.ShowThemes), ("close panel", window.CloseOverlay)
                })
                {
                    var first = Cost(act);
                    await Task.Delay(700);
                    lines.Add($"SPEED {what} {first:F0} ms");
                }
                window.SetEditing(true);
                await Task.Delay(2500);
                Snapshot(window.Surface, Path.Combine(output, "edit.png"));
                var before = board.Tiles.Count;
                var still = board.Tiles.First(t => t.Kind == "apps");
                window.Press(still, window.Centre(still), null);
                window.Release(window.Centre(still));
                Check(window.Open is null && board.Tiles.Count == before, "tapping in edit mode opens nothing");

                var battery = board.Tiles.First(t => t.Kind == "battery");
                var grab = window.Centre(battery) + new Vector(34, 34);
                window.Press(battery, grab, null, grip: true);
                window.Move(new Point(grab.X + 100, grab.Y));
                window.Release(new Point(grab.X + 100, grab.Y));
                Check(Widgets.Find("battery")!.Sizes.Contains((battery.W, battery.H)), $"resizing a widget snaps to its sizes ({battery.W}x{battery.H})");

                window.ShowGallery();
                await Task.Delay(2500);
                Snapshot(window.Surface, Path.Combine(output, "gallery.png"));
                window.SetTheme(board.MyThemes[0] with { });
                window.ShowThemes();
                await Task.Delay(500);
                Snapshot(window.Surface, Path.Combine(output, "themes.png"));
                window.ShowApps();
                await Task.Delay(4000);
                Snapshot(window.Surface, Path.Combine(output, "apps.png"));
                window.CloseOverlay();
                window.SetEditing(false);

                var installed = Apps.Installed();
                Check(installed.Count > 20, $"the installed app list is readable ({installed.Count})");
                board.Installed.Clear();
                var tiles = board.Tiles.Count;
                board.Discover(installed);
                Check(board.Tiles.Count == tiles, "the first scan only takes note");
                board.Discover(installed.Append(("Freshly Installed", "Vendor.Fresh_1!App")).ToList());
                Check(board.Tiles.Any(t => t.Name == Board.NewGroup && t.Apps.Any(a => a.EndsWith("Vendor.Fresh_1!App"))), "a newly installed app lands in the New group");
                // taskbar icons, rehearsed on copies of the real pins
                var copies = Path.Combine(output, "taskbar-copy");
                var store = Path.Combine(output, "taskbar-data");
                foreach (var old in new[] { copies, store }) if (Directory.Exists(old)) Directory.Delete(old, true);
                Directory.CreateDirectory(copies);
                foreach (var f in pinFolder) File.Copy(f, Path.Combine(copies, Path.GetFileName(f)));
                var originals = Directory.GetFiles(copies).ToDictionary(f => f, File.ReadAllBytes);
                var targets = originals.Keys.ToDictionary(f => f, f => Native.ReadLink(f).Target);
                var looks = originals.Keys.ToDictionary(f => f, f => (Native.ReadLink(f), Native.IconOf(f)));
                var real = Match.TaskbarFolder;
                Match.TaskbarFolder = copies;
                Check(originals.Count == pinFolder.Count, "the taskbar rehearsal has pins to work on");
                Match.ThemeTaskbar(board, store);
                var changed = originals.Keys.Count(f => Native.ReadLink(f).Icon.StartsWith(store, StringComparison.OrdinalIgnoreCase));
                Check(changed > 0 && originals.Keys.All(f => Native.ReadLink(f).Target == targets[f]), $"taskbar pins get themed icons and keep their target ({changed} of {originals.Count})");
                Match.RestoreTaskbar(store);
                Check(looks.All(o => (Native.ReadLink(o.Key), Native.IconOf(o.Key)) == o.Value), "restore puts every pin's icon back and leaves the rest alone");
                Match.TaskbarFolder = real;
                lines.Add($"INFO desktop icon switch found: {Match.DesktopView() != IntPtr.Zero}, wallpaper readable: {File.Exists(Wallpaper.Current())}");

                // moving house: an earlier copy kept everything beside itself
                var oldHome = Path.Combine(output, "old-copy");
                var newHome = Path.Combine(output, "new-data");
                foreach (var old in new[] { oldHome, newHome }) if (Directory.Exists(old)) Directory.Delete(old, true);
                Directory.CreateDirectory(Path.Combine(oldHome, "taskbar-original"));
                File.WriteAllText(Path.Combine(oldHome, "old-wallpaper.jpg"), "picture");
                File.WriteAllText(Path.Combine(oldHome, "taskbar-original", "Chrome.lnk"), "original");
                File.WriteAllText(Path.Combine(oldHome, "DeskShelf.log"), "not wanted");
                new Board { Match = { OldWallpaper = Path.Combine(oldHome, "old-wallpaper.jpg") }, Tiles = { new Tile { Name = "Mine", Apps = { shortcuts[0] } } } }.Save(Path.Combine(oldHome, "board.json"));
                var movedOk = Installer.MigrateFrom(oldHome, newHome);
                var carried = Board.Load(Path.Combine(newHome, "board.json"));
                Check(movedOk && carried?.Tiles is [{ Name: "Mine" }] && carried.Match.OldWallpaper == Path.Combine(newHome, "old-wallpaper.jpg")
                    && File.Exists(Path.Combine(newHome, "taskbar-original", "Chrome.lnk")) && !File.Exists(Path.Combine(newHome, "DeskShelf.log")), "an earlier copy's layout and originals move to the data folder");
                new Board { Tiles = { new Tile { Name = "Newer", Apps = { shortcuts[0] } } } }.Save(Path.Combine(newHome, "board.json"));
                Check(!Installer.MigrateFrom(oldHome, newHome) && Board.Load(Path.Combine(newHome, "board.json"))!.Tiles[0].Name == "Newer", "a later start never overwrites the layout with the old one");

                // a pin themed by the earlier copy is still known as ours, and restores to the person's own icon
                var oldStore = Path.Combine(output, "old-copy");
                var newStore = Path.Combine(output, "new-data");
                var again = Path.Combine(output, "taskbar-move");
                if (Directory.Exists(again)) Directory.Delete(again, true);
                Directory.CreateDirectory(again);
                foreach (var f in pinFolder) File.Copy(f, Path.Combine(again, Path.GetFileName(f)));
                var firstPin = Path.Combine(again, Path.GetFileName(pinFolder[0]));
                var original = (Native.ReadLink(firstPin), Native.IconOf(firstPin));
                Match.TaskbarFolder = again;
                Match.ThemeTaskbar(board, oldStore);
                Directory.Delete(Path.Combine(newStore, "taskbar-original"), true);
                Directory.CreateDirectory(Path.Combine(newStore, "taskbar-original"));
                foreach (var f in Directory.GetFiles(Path.Combine(oldStore, "taskbar-original"))) File.Copy(f, Path.Combine(newStore, "taskbar-original", Path.GetFileName(f)));
                Match.ThemeTaskbar(board, newStore);
                Check(Native.ReadLink(firstPin).Icon.StartsWith(newStore, StringComparison.OrdinalIgnoreCase), "themed pins follow the data folder");
                Match.RestoreTaskbar(newStore);
                Check((Native.ReadLink(firstPin), Native.IconOf(firstPin)) == original, "and still restore");
                Match.TaskbarFolder = real;

                // pages
                board.Tiles.Clear();
                board.Page = 0;
                var one = board.Put(new Tile { Apps = { shortcuts[0] } }, 0, 0);
                var two = board.Put(new Tile { Apps = { shortcuts[1] } }, 2, 0);
                window.Rebuild();
                Check(board.Pages == 1, "one page to begin with");
                window.MoveToPage(two, 1);
                Check(board.Pages == 2 && board.Page == 1 && two.Page == 1, "a tile can be sent to a new page");
                two.X = one.X; two.Y = one.Y;
                Check(board.Free(one, one.X, one.Y, 1, 1) && board.Free(two, two.X, two.Y, 1, 1), "tiles on different pages do not collide");
                window.GoTo(0);
                window.GoTo(7);
                Check(board.Page == 1, "turning past the last page stays on it");
                window.GoTo(0);
                window.Press(one, window.Centre(one), null);
                window.Move(new Point(window.Width - 5, 300));
                window.CarryOver(1);
                Check(board.Page == 1 && one.Page == 1, "a tile held at the edge is carried to the next page");
                window.Move(new Point(600, 400));
                window.Release(new Point(600, 400));
                Check(one.Page == 1 && board.Pages == 2 && board.Tiles.All(t => board.Free(t, t.X, t.Y, t.W, t.H)), "and lands there without overlapping");
                board.Compact();
                Check(one.Page == 0 && two.Page == 0 && board.Page == 0 && board.Pages == 1, "a page left empty disappears");
                window.AddPage();
                Check(board.Page == 1 && board.Pages == 2 && window.Editing, "a new page opens in edit mode");
                window.SetEditing(false);
                Check(board.Page == 0 && board.Pages == 1, "leaving it empty removes it again");
                window.AddPage();
                window.AddWidget("clock", 2, 2);
                window.SetEditing(false);
                Check(board.Pages == 2 && board.Tiles.Any(t => t.Kind == "clock" && t.Page == 1), "what is added on a new page stays there");
                Snapshot(window.Surface, Path.Combine(output, "page2.png"));
                window.Scrolled(-120);
                await Task.Delay(500);
                Check(board.Page == 0, "a swipe turns one page");

                var full = new Board { Columns = 2, Rows = 1 };
                for (var i = 0; i < 5; i++) full.Put(new Tile { Apps = { shortcuts[0] } }, 0, 0);
                Check(full.Pages == 3 && full.Tiles.All(t => full.Free(t, t.X, t.Y, 1, 1)), "when a page is full the next tile starts a new one, never a stack");

                var small2 = new Rect(0, 0, 500, 300);
                var area = new Rect(window.Left, window.Top, window.Width, window.Height);
                board.Tiles.Clear();
                for (var i = 0; i < 9; i++) board.Put(new Tile { Apps = { shortcuts[0] } }, i, 0);
                var places = board.Tiles.Select(t => (t.X, t.Y, t.Page)).ToList();
                window.Reflow(small2);
                Check(board.Pages > 1 && board.Tiles.All(t => t.X < board.Columns && t.Y < board.Rows && board.Free(t, t.X, t.Y, 1, 1)), "a much smaller screen spills onto more pages");
                window.Reflow(area);
                Check(board.Tiles.Select(t => (t.X, t.Y, t.Page)).SequenceEqual(places), "and everything returns afterwards");

                // turning the page, or losing the tile, in the middle of a drag
                board.Tiles.Clear();
                board.Page = 0;
                var grabbed = board.Put(new Tile { Apps = { shortcuts[0] } }, 0, 0);
                var under = board.Put(new Tile { Apps = { shortcuts[1] } }, 3, 0);
                board.Put(new Tile { Page = 1, Apps = { shortcuts[2] } }, 0, 0);
                window.Rebuild();
                window.Press(grabbed, window.Centre(grabbed), null);
                window.Move(window.Centre(under));
                window.GoTo(1);
                window.Move(new Point(600, 400));
                window.Release(new Point(600, 400));
                Check(grabbed.Page == 0 && (grabbed.X, grabbed.Y) == (0, 0) && under.Apps.Count == 1 && board.Tiles.Count == 3, "turning the page mid-drag lets go without moving or merging anything");
                window.GoTo(0);
                window.Press(grabbed, window.Centre(grabbed), null);
                window.Move(new Point(600, 400));
                board.Tiles.Remove(grabbed);
                window.Rebuild();
                window.Move(new Point(620, 420));
                window.Release(new Point(620, 420));
                Check(!board.Tiles.Contains(grabbed) && board.Tiles.Count == 2, "a tile that disappears mid-drag stays gone");

                var crowded = new Board { Columns = 1, Rows = 1 };
                for (var i = 0; i < Board.MostPages - 1; i++) crowded.Put(new Tile { Page = i + 1, Apps = { shortcuts[0] } }, 0, 0);
                var last = crowded.Put(new Tile { Page = Board.MostPages - 1, Apps = { shortcuts[0] } }, 0, 0);
                var extra = crowded.Put(new Tile { W = 6, H = 5, Apps = { shortcuts[0] } }, 0, 0);
                Check(last.Page == 0 && extra is { W: 1, H: 1 } && crowded.Tiles.All(t => t.Page < Board.MostPages), "with the last page full a tile goes where it can be reached");

                board.Tiles.Clear();
                board.Page = 0;
                var big = board.Put(new Tile { Kind = "clock", W = 4, H = 4 }, 0, 0);
                window.Rebuild();
                window.Reflow(small2);
                var shrunk = big.W <= board.Columns && big.H <= board.Rows && (big.W < 4 || big.H < 4);
                window.Reflow(area);
                Check(shrunk && big is { W: 4, H: 4, Home: null }, "a widget too big for a small screen shrinks to it, and grows back");

                await SystemTests.Run(Check, output, shortcuts);
                ScreenTests.Run(Check, output, shortcuts);
                await AppTests.Run(Check, output);
                await StressTests.Run(Check, output, shortcuts[0]);
                await BreakTests.Run(Check, output, shortcuts);
                await ControlsTests.Run(Check, output);
                await FilesTests.Run(Check, output);
                await FocusTests.Run(Check, output);
                await LibraryTests.Run(Check, output);
                StackTests.Run(Check, output);
                await EveryTests.Run(Check, output);
                await HardeningTests.Run(Check, output, shortcuts);

                // while the person works: nothing of the test is on screen, and an app is never covered
                var shown = Application.Current.Windows.OfType<Window>().Select(w => new System.Windows.Interop.WindowInteropHelper(w).Handle).Where(h => h != IntPtr.Zero).ToList();
                Check(shown.Count > 0 && shown.All(Offstage.Unseen), "the test's own windows are never seen");
                Check(DesktopLevel.MayCover("Progman", false) && DesktopLevel.MayCover("Shell_TrayWnd", false) && DesktopLevel.MayCover("Anything", true)
                    && !DesktopLevel.MayCover("Chrome_WidgetWin_1", false) && !DesktopLevel.MayCover("CabinetWClass", false),
                    "the board comes forward only over the desktop, never over an app in use");

                // search
                Check(Ranker.Score("py", "PyCharm") > Ranker.Score("py", "Spyder") && Ranker.Score("charm", "PyCharm") > 0, "a beginning beats a middle, and words inside names count");
                Check(Ranker.Score("vsc", "Visual Studio Code") >= 70 && Ranker.Score("ij", "IntelliJ IDEA") > 0 && Ranker.Score("pchm", "PyCharm") > 0, "initials and skipped letters find things");
                Check(Ranker.Score("zzz", "PyCharm") == 0 && Ranker.Score("", "PyCharm") == 0 && Ranker.Score("   ", "PyCharm") == 0 && Ranker.Score("a", "") == 0, "nothing typed, or no match, finds nothing");
                Check(Ranker.Rank("no", new[] { "Snow", "Notepad", "OneNote" }, x => x, _ => 0, 3)[0] == "Notepad", "the closest name comes first");
                Check(Ranker.Rank("go", new[] { "Google Docs", "Google Chrome" }, x => x, x => x.EndsWith("Docs") ? 6 : 0, 2)[0] == "Google Docs", "what is used more comes first");

                board.Tiles.Clear();
                board.Page = 0;
                board.Put(new Tile { Apps = { shortcuts[0] } }, 0, 0);
                window.Rebuild();
                var box = window.Search("comm");
                await Task.Delay(400);
                Check(box.Results.Count > 0 && box.Results[0].Title == "Command Prompt", $"typing finds an app on the screen ({string.Join(", ", box.Results.Take(3).Select(r => r.Title))})");
                Snapshot((FrameworkElement)box.Content, Path.Combine(output, "search.png"));
                box.Typed = "add wid";
                Check(box.Results.Count > 0 && box.Results[0].Title == "Add widget", "typing finds DeskShelf's own commands");
                box.Accept(0);
                await Task.Delay(1500);
                Check(window.PanelBounds != Rect.Empty, "Enter runs what was picked");
                _ = window.OpenGallery();
                window.CloseOverlay();
                await Task.Delay(1500);
                Check(window.PanelBounds == Rect.Empty, "a gallery still loading does not open over what was done since");
                window.CloseOverlay();
                box = window.Search("");
                box.Typed = "no such thing 123";
                Check(box.Results.Count == 0, "an unknown name shows nothing");
                box.Accept(0);
                box.Dismiss();
                box.Dismiss();
                Check(true, "Enter on nothing and closing twice are harmless");

                await WidgetTests.Run(Check, window, output, (element, file) => Snapshot(element, file));

                // a layout nobody sensible would write still opens
                var odd = Path.Combine(output, "odd.json");
                File.WriteAllText(odd, """{"Tiles":[null,{"Kind":null,"Apps":null},{"Name":null,"Apps":["",null,"C:\\x.exe"],"W":99,"H":-3,"X":-5,"Y":100000,"Page":500,"Options":null,"Home":[1]},{"Kind":"from-the-future","W":2,"H":2}],"Theme":{"Ink":"not a colour","Tile":null},"MyThemes":null,"Seen":null,"Page":77,"Match":null}""");
                var mended = Board.Load(odd)!;
                var m = mended.Tiles.FirstOrDefault(t => t.Kind == "apps");
                Check(mended.Tiles.Count == 2 && m is { W: 6, H: 1, X: 0, Page: 11, Home: null } && m.Apps.Count == 1 && mended.Page <= 11, "nonsense values in the layout are put back in range");
                Check(Theme.Parse(mended.Theme.Ink) == System.Windows.Media.Colors.Gray && Theme.Parse(mended.Theme.Tile) == System.Windows.Media.Colors.Gray, "a bad colour turns grey instead of stopping the app");
                File.WriteAllText(odd, "null");
                Check(Board.Load(odd) is null, "an empty layout file starts afresh");
                File.WriteAllText(odd, "{}");
                Check(Board.Load(odd) is { Tiles.Count: 0 }, "and an empty object is an empty board");
                var before2 = window.Board.Theme;
                window.Board.Theme = mended.Theme;
                Look.Apply(mended.Theme);
                board.Tiles.Clear();
                board.Put(new Tile { Kind = "from-the-future", W = 2, H = 2 }, 0, 0);
                window.Rebuild();
                Check(window.BuildMenu(board.Tiles[0], null).Items.Count > 0, "a widget this version does not know can still be moved and removed");
                window.SetTheme(before2);

                // typing on the bare desktop starts a search
                board.Tiles.Clear();
                window.Rebuild();
                window.RaiseEvent(new System.Windows.Input.TextCompositionEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    new System.Windows.Input.TextComposition(System.Windows.Input.InputManager.Current, window, "n")) { RoutedEvent = System.Windows.Input.TextCompositionManager.TextInputEvent });
                await Task.Delay(300);
                var typed = Application.Current.Windows.OfType<SearchWindow>().ToList();
                Check(typed.Count == 1 && typed[0].Typed == "n", "typing on the desktop opens search with that letter");
                foreach (var s in typed) s.Dismiss();

                // recolouring: a notched outline is the symbol; a smooth tile behind a symbol is background
                static byte[] Draw(Func<double, double> edge)
                {
                    var pixels = new byte[128 * 128 * 4];
                    for (var y = 0; y < 128; y++)
                    for (var x = 0; x < 128; x++)
                    {
                        var (dx, dy) = (x - 63.5, y - 63.5);
                        var r = Math.Sqrt(dx * dx + dy * dy);
                        if (r > edge(Math.Atan2(dy, dx))) continue;
                        var white = r is > 20 and < 28;
                        var p = (y * 128 + x) * 4;
                        (pixels[p], pixels[p + 1], pixels[p + 2], pixels[p + 3]) = (white ? (byte)255 : (byte)140, white ? (byte)255 : (byte)128, white ? (byte)255 : (byte)120, (byte)255);
                    }
                    return pixels;
                }
                static int Alpha(byte[] pixels, int x, int y) => pixels[(y * 128 + x) * 4 + 3];
                var gear = Icons.Mono(Draw(a => Math.Cos(8 * a) > 0 ? 60 : 46), 128, System.Windows.Media.Colors.White);
                var plate = Icons.Mono(Draw(_ => 60), 128, System.Windows.Media.Colors.White);
                Check(Alpha(gear, 64 + 50, 64) > 200, "a gear keeps its shape when recoloured");
                Check(Alpha(plate, 64 + 45, 64) < 40 && Alpha(plate, 64 + 24, 64) > 200, "a symbol on a round plate still loses the plate");

                var group2 = PinTarget.App(shortcuts.First(x => x.Contains("PyCharm")));
                var single2 = Pins.Make(group2, true, Path.Combine(output, "pins"), Path.Combine(output, "pins"));
                var read = Native.ReadLink(single2);
                Check(read.Target.EndsWith("DeskShelf.exe") && File.Exists(read.Icon), "a single app can be given its own themed pin");
            }
            catch (Exception e)
            {
                Check(false, "crashed: " + e);
            }
            lines.Add(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
            File.WriteAllLines(Path.Combine(output, "selftest.txt"), lines);
            app.Shutdown();
        };
        app.Run();
    }

    /// <summary>Stand-in shortcuts to programs every Windows has, so the test does not depend on this machine.</summary>
    private static List<string> MakeShortcuts(string folder, params string[] only)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var made = new List<string>();
        foreach (var (name, target) in new[]
        {
            ("Command Prompt", Path.Combine(system, "cmd.exe")), ("GitHub Desktop", Path.Combine(system, "charmap.exe")),
            ("Google Chrome", Path.Combine(windows, "explorer.exe")), ("Google Docs", Path.Combine(system, "notepad.exe")),
            ("Google Slides", Path.Combine(system, "msinfo32.exe")), ("IntelliJ IDEA 2025.1", Path.Combine(system, "mmc.exe")),
            ("Notepad", Path.Combine(system, "notepad.exe")), ("PyCharm", Path.Combine(system, "Taskmgr.exe")),
            ("Registry", Path.Combine(windows, "regedit.exe")), ("Visual Studio Code", Path.Combine(system, "control.exe"))
        }.Where(a => only.Length == 0 || only.Contains(a.Item1)))
        {
            var link = Path.Combine(folder, name + ".lnk");
            Native.WriteLink(link, target, "", null, "DeskShelf.Test." + made.Count);
            made.Add(link);
        }
        return made;
    }

    // Original beside recoloured, for every shortcut.
    private static FrameworkElement Sheet(List<string> shortcuts)
    {
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Width = 800, Background = new SolidColorBrush(Color.FromRgb(70, 70, 76)) };
        foreach (var s in shortcuts)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
            foreach (var mono in new[] { false, true })
            {
                var box = Look.Panel(18);
                box.Width = box.Height = 80;
                box.Margin = new Thickness(4);
                box.Child = Look.Icon(s, mono, 56);
                row.Children.Add(box);
            }
            grid.Children.Add(row);
        }
        grid.Measure(new Size(800, double.PositiveInfinity));
        grid.Arrange(new Rect(grid.DesiredSize));
        return grid;
    }

    private static void Snapshot(FrameworkElement element, string file, BitmapSource? wall = null)
    {
        element.UpdateLayout();
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(30, 70, 90)), null, new Rect(0, 0, width, height));
            if (wall is not null)
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
                dc.DrawImage(wall, new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight));
                dc.Pop();
            }
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, width, height) }, null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap((int)(width * 1.5), (int)(height * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
