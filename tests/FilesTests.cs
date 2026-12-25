using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>The shelf, folder and photos widgets, with files made here and nothing really opened or dragged.</summary>
internal static class FilesTests
{
    public static async Task Run(Action<bool, string> check, string output)
    {
        var real = (FileItems.State, FileItems.Newest, FileItems.Launch, FileItems.Drag, FileItems.PickFolder, FileItems.Downloads, FileItems.Pictures, PictureFiles.Scan);
        var (patience, sure) = (Widgets.Patience, Widgets.SureAfter);
        var stages = new List<Window>();
        var held = new ManualResetEventSlim();
        try { await Attack(check, Path.Combine(output, "files"), stages, held); }
        catch (Exception e) { check(false, $"files: {e.GetType().Name} {e.Message} {e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"); }
        finally
        {
            held.Set();
            foreach (var stage in stages) { stage.Content = null; stage.Close(); }
            (FileItems.State, FileItems.Newest, FileItems.Launch, FileItems.Drag, FileItems.PickFolder, FileItems.Downloads, FileItems.Pictures, PictureFiles.Scan) = real;
            (Widgets.Patience, Widgets.SureAfter) = (patience, sure);
        }
    }

    private static async Task Attack(Action<bool, string> check, string home, List<Window> stages, ManualResetEventSlim held)
    {
        if (Directory.Exists(home)) Directory.Delete(home, true);
        Directory.CreateDirectory(home);
        string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine(parts.Prepend(home).ToArray())).FullName;
        static string Put(string folder, string name, string text = "x")
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, text);
            return path;
        }

        var launched = new List<string>();
        var dragged = new List<(DataObject Data, DragDropEffects Effects)>();
        FileItems.Launch = path => { lock (launched) launched.Add(path); };
        FileItems.Drag = (_, data, effects) => { dragged.Add((data, effects)); return DragDropEffects.Copy; };
        var downloads = Folder("downloads");
        var pictures = Folder("pictures");
        FileItems.Downloads = () => downloads;
        FileItems.Pictures = () => pictures;

        Border Stage(FrameworkElement widget, int w, int h)
        {
            var tile = new Border { Width = w * 104 - 12, Height = h * 104 - 12, Child = widget, Background = Look.Surface, CornerRadius = new CornerRadius(24) };
            var window = new Window { Content = tile, SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None };
            window.Show();
            stages.Add(window);
            return tile;
        }
        FrameworkElement Build(Tile t, Action? changed = null) => Widgets.Build(t, changed ?? (() => { }));
        List<FileCell> Cells(DependencyObject root) => All<Border>(root).Select(b => b.Tag).OfType<FileCell>().ToList();
        string Words(DependencyObject root) => string.Join("|", All<TextBlock>(root).Where(Shown).Select(t => t.Text).Where(t => t.Length > 0));
        static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Button Named(DependencyObject root, string text) => All<Button>(root).First(b => b.Content is TextBlock t && t.Text == text);
        // A widget stops looking while a maximized window hides it, and the person running this may well have one
        // up. So the one waited on is told to look, the way it is when it comes back on screen.
        static async Task<bool> Until(Func<bool> done, int ms = 8000, FrameworkElement? look = null)
        {
            var clock = Stopwatch.StartNew();
            for (var i = 0; !done() && clock.ElapsedMilliseconds < ms; i++)
            {
                if (i % 6 == 0) look?.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                await Task.Delay(50);
            }
            return done();
        }
        static DragDropEffects Send(UIElement target, RoutedEvent what, IDataObject data, DragDropEffects allowed)
        {
            var make = typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)[0];
            var e = (DragEventArgs)make.Invoke(new object[] { data, DragDropKeyStates.None, allowed, target, new Point() });
            e.RoutedEvent = what;
            e.Effects = allowed;
            target.RaiseEvent(e);
            return e.Handled ? e.Effects : (DragDropEffects)(-1);
        }
        static DataObject Files(params string[] paths) => new(DataFormats.FileDrop, paths);
        const DragDropEffects anything = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;

        // ---- shelf: what may be parked ----
        var stuff = Folder("stuff");
        var note = Put(stuff, "note.txt");
        var inner = Folder("stuff", "inner");
        var reversed = Put(stuff, "invoice\u202Egnp.exe");
        var deep = stuff;
        while (deep.Length < 300) deep = Directory.CreateDirectory(Path.Combine(deep, new string('d', 40))).FullName;
        var far = Put(deep, new string('n', 60) + ".txt");
        var gone = Path.Combine(stuff, "never-there.txt");

        var changes = 0;
        var shelf = new Tile { Kind = "shelf", W = 2, H = 2 };
        var widget = (Border)Build(shelf, () => changes++);
        var reached = 0;
        var tile = Stage(widget, 2, 2);
        tile.AllowDrop = true;
        tile.Drop += (_, _) => reached++;
        check(Words(widget).Contains("Drop files here") && !Words(widget).Contains("CLEAR"), $"an empty shelf says what it is for ({Words(widget)})");

        check(Send(widget, DragDrop.DragOverEvent, Files(note), anything) == DragDropEffects.Link
            && Send(widget, DragDrop.DragOverEvent, Files(note), DragDropEffects.Copy | DragDropEffects.Move) == DragDropEffects.Copy
            && Send(widget, DragDrop.DragOverEvent, Files(note), DragDropEffects.Move) == DragDropEffects.None
            && Send(widget, DragDrop.DragEnterEvent, new DataObject("words"), anything) == DragDropEffects.None,
            "the shelf never asks whatever is dragged onto it to move the file");

        var odd = new[] { note, note.ToUpperInvariant(), inner, inner + "\\", "relative.txt", "", "   ", "http://example.com/a.pdf", "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}",
            note + ":hidden.txt", @"\\?\C:\x.txt", @"\\.\PhysicalDrive0", "C:\\bad\0name", "C:\\half\ud800.txt", gone, far, reversed, Path.Combine(stuff, ".", "note.txt") };
        var took = Send(widget, DragDrop.DropEvent, Files(odd), anything);
        check(took == DragDropEffects.Link && reached == 0, $"a drop on the shelf stops there, so the board adds no app for it ({took}, {reached})");
        check(Widgets.ShelfPaths(shelf).SequenceEqual(new[] { note, inner, gone, far, reversed }) && changes == 1,
            $"only full paths are parked, each once, however spelled ({Widgets.ShelfPaths(shelf).Count}: {string.Join(", ", Widgets.ShelfPaths(shelf).Select(Path.GetFileName))})");
        check(Cells(widget).Count == 5 && far.Length > 300, "each gets its own place, the long one too");
        var cell = Cells(widget).ToDictionary(c => c.Path);
        await Until(() => cell[note].State == FileState.File && cell[gone].State == FileState.Gone && cell[inner].State == FileState.Folder && cell[far].State == FileState.File);
        check(cell[note].State == FileState.File && cell[inner].State == FileState.Folder && cell[gone].State == FileState.Gone && cell[far].State == FileState.File,
            $"each is found to be a file, a folder or missing ({string.Join(", ", cell.Values.Select(c => c.State))})");
        check(!Words(widget).Contains('\u202E') && All<TextBlock>(widget).All(t => !t.Text.Contains('\u202E')) && !((string)cell[reversed].View.ToolTip).Contains('\u202E'),
            "a name cannot reverse its letters to look like a picture");

        var spelled = Path.Combine(stuff, "LONGFI~1.TXT");
        Put(stuff, "longfilename-here.txt");
        check(FileItems.Full(spelled) == spelled && FileItems.Full(@"\\dead\share\~$report.docx") == @"\\dead\share\~$report.docx",
            "a path is tidied without looking it up on the disk");

        // ---- out again: a copy or a link, and only that ----
        dragged.Clear();
        cell[note].DragOut();
        cell[gone].DragOut(); // there is nothing to carry
        check(dragged.Count == 1 && dragged[0].Effects == (DragDropEffects.Copy | DragDropEffects.Link)
            && dragged[0].Data.GetData(DataFormats.FileDrop) is string[] carried && carried.SequenceEqual(new[] { note })
            && dragged[0].Data.GetData(Widgets.OwnDrag) as string == shelf.Id,
            "dragged out it offers a copy or a link, never a move, and says it came from DeskShelf");
        check(Send(widget, DragDrop.DragOverEvent, dragged[0].Data, FileItems.Given) == DragDropEffects.None
            && Send(widget, DragDrop.DropEvent, dragged[0].Data, FileItems.Given) == DragDropEffects.None && changes == 1 && Widgets.ShelfPaths(shelf).Count == 5,
            "dragged back onto the same shelf it changes nothing");
        var second = new Tile { Kind = "shelf", W = 2, H = 1 };
        var other = Build(second);
        Stage(other, 2, 1);
        check(Send(other, DragDrop.DropEvent, dragged[0].Data, FileItems.Given) == DragDropEffects.Link && Widgets.ShelfPaths(second).SequenceEqual(new[] { note }),
            "but another shelf takes it");

        // ---- opening ----
        async Task<bool> Opens(string path)
        {
            lock (launched) launched.Clear();
            await new FileCell(path, "t", 56, 52).Open();
            lock (launched) return launched.Count > 0;
        }
        var programs = new[] { "a.exe", "b.bat", "c.cmd", "d.lnk", "e.ps1", "f.url", "g.vbs", "h.msi", "noextension", "i.scr", "j.exe.", "k.hta" }.Select(n => Put(stuff, n)).ToList();
        var ran = new List<string>();
        foreach (var program in programs.Append(reversed))
            if (await Opens(program)) ran.Add(Path.GetFileName(program));
        check(ran.Count == 0, $"no program or script is opened by a click ({string.Join(", ", ran)})");
        check(await Opens(far) && launched[0] == far, "a document is");
        var tool = Folder("stuff", "tool");
        Put(stuff, "tool.exe");
        check(await Opens(tool) && launched[0] == tool + "\\", $"a folder is opened as a folder, not as the program of the same name beside it ({string.Join(", ", launched)})");
        var twice = Put(stuff, "twice.txt");
        lock (launched) launched.Clear();
        await Task.WhenAll(new FileCell(twice, "t", 56, 52).Open(), new FileCell(twice, "t", 56, 52).Open());
        check(launched.Count == 1, $"a double click opens one ({launched.Count})");
        await cell[gone].Open();
        check(Words(cell[gone].View).Contains("Missing"), $"a click on a missing file says so ({Words(cell[gone].View)})");
        await Task.Delay(2800);
        check(Words(cell[gone].View).Contains("never-there.txt"), "and then the name comes back");

        // ---- files that go away, one at a time and all at once ----
        File.Move(note, note + ".renamed");
        Directory.Delete(inner);
        await Until(() => cell[note].State == FileState.Gone && cell[inner].State == FileState.Gone, look: widget);
        check(cell[note].State == FileState.Gone && cell[inner].State == FileState.Gone && Widgets.ShelfPaths(shelf).Count == 5,
            "a renamed or deleted one is marked missing and stays until taken off");
        File.Move(note + ".renamed", note);

        // ---- taking off ----
        Press(cell[far].Remove!);
        Press(cell[reversed].Remove!);
        check(Widgets.ShelfPaths(shelf).Contains(reversed), "the second half of a double-click does not take the one that slid into place");
        check(!Widgets.ShelfPaths(shelf).Contains(far) && Cells(widget).Count == 4 && File.Exists(far), "taking one off leaves the file where it was");
        check(ReferenceEquals(Cells(widget).First(c => c.Path == note), cell[note]), "and the others stay the same things under the pointer");

        Widgets.SureAfter = 300;
        Press(Named(widget, "CLEAR"));
        check(Widgets.ShelfPaths(shelf).Count == 4 && Words(widget).Contains("CLEAR ALL?"), "one press does not clear the shelf");
        Press(Named(widget, "CLEAR ALL?"));
        check(Widgets.ShelfPaths(shelf).Count == 4, "nor does a double-click");
        widget.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
        check(Words(widget).Contains("CLEAR") && !Words(widget).Contains("CLEAR ALL?"), "and the question goes when the pointer leaves");
        Press(Named(widget, "CLEAR"));
        Send(widget, DragDrop.DropEvent, Files(far), anything);
        check(!Words(widget).Contains("CLEAR ALL?"), "or when something new is dropped");
        Press(Named(widget, "CLEAR"));
        await Task.Delay(400);
        Press(Named(widget, "CLEAR ALL?"));
        check(Widgets.ShelfPaths(shelf).Count == 0 && Cells(widget).Count == 0 && Words(widget).Contains("Drop files here") && File.Exists(note) && File.Exists(reversed),
            "asked and answered, it empties the shelf and no file");

        // ---- redrawn, damaged, huge ----
        Widgets.ShelfAdd(shelf, new[] { note, reversed });
        check(Cells(Build(shelf)).Select(c => c.Path).SequenceEqual(new[] { note, reversed }), "a widget made again shows the same files");
        var damage = new[] { "garbage", "", "{}", "\"C:\\\\a\"", "[1,null,{},[]]", "[\"relative\",\"http://example.com\",\"\",null]", "[\"\\ud800\"]", new string('[', 5000), "null" };
        var broke = new List<string>();
        foreach (var bad in damage)
            try
            {
                var damaged = new Tile { Kind = "shelf", W = 2, H = 2, Options = { ["_items"] = bad } };
                if (Cells(Build(damaged)).Count != 0) broke.Add("showed " + bad);
                if (Widgets.ShelfAdd(damaged, new[] { note }) != 1) broke.Add("could not add after " + bad);
            }
            catch (Exception e) { broke.Add($"{bad[..Math.Min(20, bad.Length)]}: {e.GetType().Name}"); }
        check(broke.Count == 0, $"a damaged list is an empty shelf that still works ({string.Join(", ", broke)})");

        var crowd = new Tile { Kind = "shelf", W = 4, H = 4 };
        var busiest = Stopwatch.StartNew();
        var added = Widgets.ShelfAdd(crowd, Enumerable.Range(0, 700).Select(i => Path.Combine(stuff, $"many-{i}.txt")));
        var full = Build(crowd);
        Stage(full, 4, 4);
        var building = busiest.ElapsedMilliseconds;
        check(added == Widgets.ShelfMost && Cells(full).Count == Widgets.ShelfMost && Words(full).Contains("500 FULL") && building < 3000,
            $"700 dropped keeps 500, says it is full, and draws in {building} ms");
        check(Widgets.ShelfAdd(crowd, new[] { note }) == 0, "and takes no more");

        // ---- a drive that never answers ----
        Widgets.Patience = TimeSpan.FromMilliseconds(400);
        var realState = FileItems.State;
        FileItems.State = path => { if (path.StartsWith(@"\\dead", StringComparison.Ordinal)) held.Wait(); return realState(path); };
        var stuck = new Tile { Kind = "shelf", W = 3, H = 2 };
        var clock = Stopwatch.StartNew();
        Widgets.ShelfAdd(stuck, new[] { @"\\dead\share\report.pdf", note });
        var waiting = (Border)Build(stuck);
        Stage(waiting, 3, 2);
        check(clock.ElapsedMilliseconds < 1000, $"a dead share holds up nothing on screen ({clock.ElapsedMilliseconds} ms)");
        var both = Cells(waiting);
        await Until(() => both[0].State == FileState.Silent && both[1].State == FileState.File);
        check(both[0].State == FileState.Silent && both[1].State == FileState.File, $"it is marked as not answering while the rest are checked ({both[0].State}, {both[1].State})");
        dragged.Clear();
        both[0].DragOut();
        check(dragged.Count == 0, "and is not dragged out meanwhile");
        var closing = Build(stuck);
        var shut = Stage(closing, 3, 2);
        shut.Child = null; // removed while the question is out
        FileItems.State = realState;
        Widgets.Patience = TimeSpan.FromSeconds(20);

        // ---- folder ----
        var old = DateTime.Now.AddDays(-30);
        string Aged(string name, int days, string? folder = null)
        {
            var path = Put(folder ?? downloads, name);
            File.SetCreationTime(path, old.AddDays(days));
            File.SetLastWriteTime(path, old.AddDays(days));
            return path;
        }
        var first = Aged("first.pdf", 1);
        var third = Aged("third.zip", 3);
        var middle = Aged("second.docx", 2);
        File.SetAttributes(Aged("secret.txt", 9), FileAttributes.Hidden);
        Aged("half.zip.crdownload", 9);
        Aged("~$second.docx", 9);
        Aged("film.part", 9);
        Folder("downloads", "a-folder");

        var stack = new Tile { Kind = "folder", W = 2, H = 2 };
        var latest = (Border)Build(stack);
        Stage(latest, 2, 2);
        await Until(() => Cells(latest).Count > 0);
        check(Cells(latest).Select(c => c.Path).SequenceEqual(new[] { third, middle, first }),
            $"the folder shows its files newest first, without hidden or half-downloaded ones ({string.Join(", ", Cells(latest).Select(c => Path.GetFileName(c.Path)))})");
        check(Words(latest).Contains("DOWNLOADS"), "under its name");
        dragged.Clear();
        Cells(latest)[0].DragOut();
        check(dragged is [{ Effects: DragDropEffects.Copy | DragDropEffects.Link }] && Send(widget, DragDrop.DropEvent, dragged[0].Data, FileItems.Given) == DragDropEffects.Link,
            "one can be dragged onto the shelf, as a copy or a link only");

        var kept = Cells(latest).First(c => c.Path == middle);
        using (new FileStream(middle, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var arrived = Put(downloads, "just-arrived.txt");
            await Until(() => Cells(latest).FirstOrDefault()?.Path == arrived, look: latest);
            check(Cells(latest).FirstOrDefault()?.Path == arrived && ReferenceEquals(Cells(latest).First(c => c.Path == middle), kept),
                "a file that arrives comes first; the rest, a locked one among them, stay as they were");
            File.Delete(arrived);
            await Until(() => Cells(latest).Count == 3, look: latest);
            check(Cells(latest).Count == 3, "and one that is deleted leaves");
        }

        var moved = downloads + "-away";
        Directory.Move(downloads, moved);
        await Until(() => Words(latest).Contains("Folder not found"), look: latest);
        check(Words(latest).Contains("Folder not found") && Cells(latest).Count == 0, $"a folder that is gone says so, and shows nothing from before ({Words(latest)})");
        Directory.Move(moved, downloads);
        await Until(() => Cells(latest).Count == 3, look: latest);
        check(Cells(latest).Count == 3, "and is back when the folder is");

        var bare = new Tile { Kind = "folder", W = 3, H = 2, Options = { ["folder"] = Folder("bare") } };
        var none = Build(bare);
        check(await Until(() => Words(none).Contains("No files")), $"an empty folder says so ({Words(none)})");

        var heap = Folder("heap");
        for (var i = 0; i < 5000; i++) File.Create(Path.Combine(heap, $"{i:00000}-{new string('h', 40)}.dat")).Dispose();
        var last = Path.Combine(heap, "zz-last.dat");
        File.Create(last).Dispose();
        File.SetLastWriteTime(last, DateTime.Now.AddMinutes(1));
        var listing = Stopwatch.StartNew();
        var found = FileItems.Newest(heap, 42, null)!;
        check(found.Newest.Count == 42 && found.Newest[0].Path == last, $"the newest 42 of 5000 files are found in {listing.ElapsedMilliseconds} ms");
        listing.Restart();
        check(FileItems.Newest(heap, 42, found.Stamp) is null, $"and not listed again while nothing changes ({listing.ElapsedMilliseconds} ms)");

        var newest = FileItems.Newest;
        Widgets.Patience = TimeSpan.FromMilliseconds(300);
        var answer = new ManualResetEventSlim();
        FileItems.Newest = (f, most, known) => { answer.Wait(); return newest(f, most, known); };
        clock.Restart();
        var slow = Build(new Tile { Kind = "folder", W = 2, H = 2 });
        Stage(slow, 2, 2);
        check(clock.ElapsedMilliseconds < 1000, $"a slow folder holds up nothing on screen ({clock.ElapsedMilliseconds} ms)");
        check(await Until(() => Words(slow).Contains("Not answering")), $"and is said not to answer ({Words(slow)})");
        answer.Set();
        check(await Until(() => Cells(slow).Count == 3, look: slow), "until it does");
        FileItems.Newest = (_, _, _) => throw new InvalidOperationException();
        var throwing = Build(new Tile { Kind = "folder", W = 2, H = 2 });
        check(await Until(() => Words(throwing).Contains("Can't read folder")), $"a listing that fails says so ({Words(throwing)})");
        FileItems.Newest = newest;
        Widgets.Patience = TimeSpan.FromSeconds(20);

        var chosen = new Tile { Kind = "folder", W = 2, H = 2 };
        var redraws = 0;
        (string Text, Action Run) Item(Tile t, string text) => Widgets.Menu(t, () => redraws++).First(m => m.Text.Contains(text));
        FileItems.PickFolder = () => null;
        Item(chosen, "Choose folder").Run();
        FileItems.PickFolder = () => "not a path";
        Item(chosen, "Choose folder").Run();
        check(redraws == 0 && !chosen.Options.ContainsKey("folder"), "a cancelled or useless choice of folder changes nothing");
        FileItems.PickFolder = () => heap;
        Item(chosen, "Choose folder").Run();
        check(redraws == 1 && chosen.Options["folder"] == heap, "a chosen folder is kept");
        Item(chosen, "Show Downloads").Run();
        check(redraws == 2 && !chosen.Options.ContainsKey("folder"), "and Downloads can be had back");

        // ---- photos ----
        static void Save(string path, BitmapEncoder encoder, BitmapSource image, BitmapMetadata? data = null)
        {
            encoder.Frames.Add(BitmapFrame.Create(image, null, data, null));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }
        static BitmapSource Plain(int w, int h, byte shade)
        {
            var pixels = new byte[w * h * 3];
            for (var i = 0; i < pixels.Length; i += 3) (pixels[i], pixels[i + 1], pixels[i + 2]) = (shade, (byte)(shade + 60), shade);
            return BitmapSource.Create(w, h, 96, 96, PixelFormats.Rgb24, null, pixels, w * 3);
        }
        var odds = Folder("odds");
        var zero = Put(odds, "zero.jpg", "");
        var corrupt = Put(odds, "corrupt.jpg", "this is not a picture");
        var cloud = Path.Combine(odds, "cloud.png");
        Save(cloud, new PngBitmapEncoder(), Plain(40, 40, 90));
        File.SetAttributes(cloud, FileAttributes.Offline);
        var cut = Path.Combine(odds, "cut.png");
        Save(cut, new PngBitmapEncoder(), Plain(400, 300, 90));
        File.WriteAllBytes(cut, File.ReadAllBytes(cut)[..40]);
        var sliver = Path.Combine(odds, "sliver.png");
        Save(sliver, new PngBitmapEncoder(), Plain(20000, 2, 90));
        var locked = Path.Combine(odds, "locked.png");
        Save(locked, new PngBitmapEncoder(), Plain(40, 40, 90));
        var vast = Path.Combine(home, "vast.png");
        Save(vast, new PngBitmapEncoder(), BitmapSource.Create(20000, 20000, 96, 96, PixelFormats.BlackWhite, null, new byte[2500 * 20000], 2500));
        var sideways = Path.Combine(home, "sideways.jpg");
        var way = new BitmapMetadata("jpg");
        way.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        Save(sideways, new JpegBitmapEncoder(), Plain(1200, 800, 80), way);

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var unread = new[] { zero, corrupt, cloud, cut, sliver, locked }.Where(p => PictureFiles.Load(p, 400, 400) is not null).Select(Path.GetFileName).ToList();
            check(unread.Count == 0, $"empty, broken, cloud-only, locked and absurdly shaped pictures are passed over ({string.Join(", ", unread)})");

            var only = new Tile { Kind = "photos", W = 2, H = 2, Options = { ["folder"] = odds } };
            var none2 = Build(only);
            check(await Until(() => Words(none2).Contains("Can't show these pictures")), $"a folder of nothing but those says so ({Words(none2)})");
        }
        var decoding = Stopwatch.StartNew();
        var huge = await Task.Run(() => PictureFiles.Load(vast, 392, 392));
        check(huge is { PixelWidth: >= 392 and <= 400 }, $"a 20000 by 20000 picture is read small, in {decoding.ElapsedMilliseconds} ms ({huge?.PixelWidth}x{huge?.PixelHeight})");
        var upright = PictureFiles.Load(sideways, 200, 300);
        check(upright is not null && upright.PixelHeight > upright.PixelWidth && upright.PixelHeight >= 300 && upright.PixelWidth >= 200,
            $"a picture a phone stored sideways stands up, and still covers its space ({upright?.PixelWidth}x{upright?.PixelHeight})");

        var clouds = Folder("clouds");
        File.Copy(cloud, Path.Combine(clouds, "a.png"));
        File.SetAttributes(Path.Combine(clouds, "a.png"), FileAttributes.Offline);
        var online = Build(new Tile { Kind = "photos", W = 2, H = 2, Options = { ["folder"] = clouds } });
        check(await Until(() => Words(online).Contains("online only")), $"cloud-only pictures are not fetched ({Words(online)})");
        var empty = Build(new Tile { Kind = "photos", W = 1, H = 1, Options = { ["folder"] = Folder("no-pictures") } });
        var nowhere = Build(new Tile { Kind = "photos", W = 2, H = 2, Options = { ["folder"] = @"Q:\no\such\folder" } });
        check(await Until(() => Words(empty).Contains("No pictures here") && Words(nowhere).Contains("Folder not found")), $"an empty or missing folder says so ({Words(empty)}; {Words(nowhere)})");

        // good ones, among bad, one a folder down
        foreach (var bad in new[] { zero, corrupt }) File.Copy(bad, Path.Combine(pictures, Path.GetFileName(bad)));
        for (var i = 0; i < 12; i++) Put(pictures, $"broken-{i}.jpg", "no");
        var one = Path.Combine(pictures, "one.png");
        var two = Path.Combine(Folder("pictures", "2026"), "two.jpg");
        Save(one, new PngBitmapEncoder(), Plain(900, 500, 60));
        Save(two, new JpegBitmapEncoder(), Plain(500, 900, 120));
        var album = new Tile { Kind = "photos", W = 2, H = 2 };
        var frame = (Grid)Build(album);
        Stage(frame, 2, 2);
        var background = (Border)frame.Children[0];
        var sawFailure = false;
        await Until(() => { sawFailure |= Words(frame).Contains("Can't"); return background.Background is not null; }, look: frame);
        var showing = album.Options.GetValueOrDefault("_photo");
        check(background.Background is ImageBrush { Stretch: Stretch.UniformToFill } && (showing == one || showing == two) && !sawFailure,
            $"the good pictures are found among fourteen bad ones, with no passing complaint, and fill the widget ({Path.GetFileName(showing)})");
        lock (launched) launched.Clear();
        ((Action)frame.Tag)();
        check(await Until(() => launched.Count == 1) && launched[0] == showing, "a click opens the one shown");
        var again = (Grid)Build(album);
        await Until(() => ((Border)again.Children[0]).Background is not null);
        check(album.Options["_photo"] == showing, "made again it shows the same picture, not another");

        File.Delete(showing!);
        var next = showing == one ? two : one;
        await Until(() => album.Options.GetValueOrDefault("_photo") == next && background.Background is not null, look: frame);
        check(album.Options.GetValueOrDefault("_photo") == next && background.Background is not null, "a picture that is deleted gives way to another");
        File.Delete(next);
        await Until(() => Words(frame).Length > 0, look: frame);
        check(background.Background is null && (Words(frame).Contains("Can't show") || Words(frame).Contains("No pictures")), $"and the last one leaves words, not itself ({Words(frame)})");
        ((Action)frame.Tag)();

        var turning = Folder("turning");
        Save(Path.Combine(turning, "a.png"), new PngBitmapEncoder(), Plain(300, 300, 40));
        Save(Path.Combine(turning, "b.png"), new PngBitmapEncoder(), Plain(300, 300, 140));
        var quick = new Tile { Kind = "photos", W = 2, H = 2, Options = { ["folder"] = turning, ["every"] = "1" } };
        var rotating = Build(quick);
        Stage(rotating, 2, 2);
        var seen = new HashSet<string>();
        await Until(() => { if (quick.Options.TryGetValue("_photo", out var p)) seen.Add(p); return seen.Count == 2; }, look: rotating);
        check(seen.Count == 2, "it moves from one picture to the next");

        var scan = PictureFiles.Scan;
        Widgets.Patience = TimeSpan.FromMilliseconds(300);
        PictureFiles.Scan = f => { held.Wait(); return scan(f); };
        clock.Restart();
        var silent = Build(new Tile { Kind = "photos", W = 2, H = 2 });
        Stage(silent, 2, 2);
        check(clock.ElapsedMilliseconds < 1000 && await Until(() => Words(silent).Contains("Not answering")), $"a picture folder that never answers holds up nothing and says so ({Words(silent)})");
        PictureFiles.Scan = _ => throw new InvalidOperationException();
        var failing = Build(new Tile { Kind = "photos", W = 2, H = 2 });
        check(await Until(() => Words(failing).Contains("Can't read folder")), $"and one that fails says that ({Words(failing)})");
        PictureFiles.Scan = scan;
        Widgets.Patience = TimeSpan.FromSeconds(20);

        var junk = new List<string>();
        foreach (var value in new[] { "", "-5", "0", "banana", "99999999999999999999", "2147483647", "1,5", new string('9', 500) })
            try { Build(new Tile { Kind = "photos", W = 2, H = 2, Options = { ["every"] = value, ["folder"] = value, ["_photo"] = value, ["turn"] = value } }); Widgets.Menu(new Tile { Kind = "photos", Options = { ["every"] = value } }, () => { }).ToList(); }
            catch (Exception e) { junk.Add($"{value}: {e.GetType().Name}"); }
        check(junk.Count == 0, $"nonsense settings build anyway ({string.Join(", ", junk)})");
        Item(quick, "10 minutes").Run();
        Item(quick, "Next picture").Run();
        check(quick.Options["every"] == "600" && !quick.Options.ContainsKey("_photo") && Widgets.Menu(quick, () => { }).Any(m => m.Text == "• Change every 10 minutes"),
            "the pace is chosen from the menu, and the next picture asked for");

        // ---- every size, drawn, with nothing hanging over the edge ----
        var gallery = Folder("gallery");
        foreach (var name in new[] { "Quarterly report.pdf", "notes.txt", "holiday photos.zip", "budget.xlsx", "a very long name that goes on and on.docx", "setup.exe", "README" }) Put(gallery, name);
        for (var i = 0; i < 40; i++) Put(gallery, $"file {i}.md");
        Save(Path.Combine(gallery, "hills.png"), new PngBitmapEncoder(), Plain(300, 200, 70));
        Folder("gallery", "Projects");
        var album2 = Folder("gallery-pictures");
        Save(Path.Combine(album2, "hills.png"), new PngBitmapEncoder(), Plain(900, 700, 70));
        var over = new List<string>();
        var shots = Folder("shots");
        var wordy = Folder("a folder with a name much too long for any widget to show in one line " + new string('w', 60));
        foreach (var name in new[] { "a.txt", "b.txt" }) Put(wordy, name);
        var samples = new[] { "Projects", "hills.png", "Quarterly report.pdf", "notes.txt", "setup.exe", "holiday photos.zip", "gone.txt", "a very long name that goes on and on.docx", "README" }.Select(n => Path.Combine(gallery, n)).ToList();
        foreach (var kind in new[] { "shelf", "folder", "photos" })
            foreach (var (w, h) in Widgets.Find(kind)!.Sizes)
            {
                var t = new Tile { Kind = kind, W = w, H = h, Options = { ["folder"] = kind == "photos" ? album2 : gallery } };
                if (kind == "shelf") Widgets.ShelfAdd(t, samples.Concat(Enumerable.Range(0, 30).Select(i => Path.Combine(gallery, $"file {i}.md"))));
                var made = Build(t);
                var at = Stage(made, w, h);
                if (kind == "photos") await Until(() => ((Border)((Grid)made).Children[0]).Background is not null);
                else await Until(() => Cells(made).Count > 0 && Cells(made).All(c => c.State != FileState.Unknown));
                await Task.Delay(150);
                at.UpdateLayout();
                var room = new Rect(0, 0, at.ActualWidth, at.ActualHeight);
                var view = All<ScrollViewer>(made).FirstOrDefault();
                foreach (var part in Cells(made).Select(c => (FrameworkElement)c.View).Concat(All<Button>(made).Where(Shown)))
                {
                    var box = part.TransformToAncestor(at).TransformBounds(new Rect(part.RenderSize));
                    // What is further down a shelf is scrolled to; it may only be out of sight below.
                    if (box.Left < -0.5 || box.Right > room.Right + 0.5 || view is null && box.Bottom > room.Bottom + 0.5) { over.Add($"{kind} {w}x{h} {box}"); break; }
                }
                if (view is not null && view.TransformToAncestor(at).TransformBounds(new Rect(view.RenderSize)).Bottom > room.Bottom + 0.5) over.Add($"{kind} {w}x{h} list too tall");
                if (view is not null && view.ExtentWidth > view.ViewportWidth + 0.5) over.Add($"{kind} {w}x{h} list too wide");
                if (kind != "photos" && Cells(made).Count == 0) over.Add($"{kind} {w}x{h} empty");
                var picture = new RenderTargetBitmap((int)room.Width * 2, (int)room.Height * 2, 192, 192, PixelFormats.Pbgra32);
                picture.Render(at);
                Save(Path.Combine(shots, $"{kind}-{w}x{h}.png"), new PngBitmapEncoder(), picture);
                at.Child = null;
            }
        foreach (var (w, h) in Widgets.Find("folder")!.Sizes)
        {
            var made = Build(new Tile { Kind = "folder", W = w, H = h, Options = { ["folder"] = wordy } });
            var at = Stage(made, w, h);
            at.UpdateLayout();
            var name = All<Button>(made).First();
            if (name.TransformToAncestor(at).TransformBounds(new Rect(name.RenderSize)).Right > at.ActualWidth + 0.5) over.Add($"folder {w}x{h} long name");
        }
        check(over.Count == 0, $"every size of all three keeps to its box ({string.Join("; ", over.Take(4))})");

        var rows = new Tile { Kind = "shelf", W = 2, H = 2 };
        Widgets.ShelfAdd(rows, samples.Concat(Enumerable.Range(0, 30).Select(i => Path.Combine(gallery, $"file {i}.md"))));
        var rolled = Build(rows);
        Stage(rolled, 2, 2).UpdateLayout();
        var list = All<ScrollViewer>(rolled).First();
        void Wheel(int by) => list.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, by) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        for (var i = 0; i < 3; i++) Wheel(-30);
        list.UpdateLayout();
        var before = list.VerticalOffset;
        Wheel(-30);
        list.UpdateLayout();
        var row = Cells(rolled)[0].View.Height;
        check(before == 0 && row > 0 && Math.Abs(list.VerticalOffset - row) < 1, $"a touchpad's small steps add up to one whole row ({before}, {list.VerticalOffset}, {row})");
    }

    private static bool Shown(FrameworkElement element)
    {
        for (var at = element; at is not null; at = at.Parent as FrameworkElement)
            if (at.Visibility != Visibility.Visible) return false;
        return true;
    }

    private static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) yield return found;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var deeper in All<T>(d)) yield return deeper;
    }
}
