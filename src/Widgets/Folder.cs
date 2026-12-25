using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- folder: what arrived last, one drag from where it is needed ----

    private static string FolderShown(Tile t) => FileItems.Full(Option(t, "folder", "")) ?? FileItems.Downloads();

    private static FrameworkElement Folder(Tile t, Action changed)
    {
        var root = new Border { Background = Brushes.Transparent, Padding = new Thickness(8, 7, 8, 5) };
        var (wide, tall) = (t.W * Look.Cell + (t.W - 1) * Look.Gap - 18, t.H * Look.Cell + (t.H - 1) * Look.Gap - 32);
        var (across, down) = (Math.Max(1, (int)(wide / 56)), Math.Max(1, (int)(tall / 52)));
        var (cellW, cellH) = (Math.Floor(wide / across), Math.Floor(tall / down));
        var folder = FolderShown(t);

        var title = Look.Text(FileItems.Name(folder).ToUpperInvariant(), 9, Look.Dim);
        var open = Look.Button(title, () => _ = FileItems.Open(folder), radius: 6);
        (open.Height, open.Padding, open.BorderThickness, open.HorizontalAlignment, open.ToolTip) = (18, new Thickness(2, 0, 4, 0), new Thickness(0), HorizontalAlignment.Left, "Open folder");
        var cells = new WrapPanel { VerticalAlignment = VerticalAlignment.Top };
        var note = Look.Text("", 10, Look.Dim);
        note.HorizontalAlignment = HorizontalAlignment.Center;

        var made = new Dictionary<string, FileCell>(StringComparer.OrdinalIgnoreCase);
        FolderRead? latest = null;
        Task<FolderRead?>? reading = null;
        var (busy, alive, listedAt) = (false, true, 0L);
        string? shown = null;

        void Draw()
        {
            if (latest is null) return;
            // Nothing moves under a pointer that is about to click: the new order waits until it has left.
            if (latest.Problem is null && root.IsMouseOver && cells.Children.Count > 0) return;
            var now = latest.Problem ?? string.Join("\n", latest.Newest.Select(f => $"{f.Path}|{f.When}"));
            if (now == shown) return;
            shown = now;
            note.Text = latest.Problem ?? (latest.Newest.Count == 0 ? "No files" : "");
            var keys = latest.Newest.Select(f => $"{f.Path}|{f.When}").ToHashSet(); // written again, its picture is read again
            foreach (var gone in made.Keys.Where(k => !keys.Contains(k)).ToList()) made.Remove(gone);
            cells.Children.Clear();
            foreach (var file in latest.Newest)
            {
                var key = $"{file.Path}|{file.When}";
                if (!made.TryGetValue(key, out var cell))
                {
                    made[key] = cell = new FileCell(file.Path, t.Id, cellW, cellH);
                    cell.Show(FileState.File);
                    _ = cell.LoadPicture(() => alive);
                }
                cells.Children.Add(cell.View);
            }
        }

        async void Read()
        {
            if (busy) return;
            busy = true;
            try
            {
                // The whole list is read again now and then, for shares that do not keep the folder's date.
                long? known = latest is { Problem: null } && Environment.TickCount64 - listedAt < 30_000 ? latest.Stamp : null;
                reading ??= FileItems.Away(() => FileItems.Newest(folder, across * down, known));
                var read = await reading.WaitAsync(Patience);
                reading = null;
                if (read is not null) (latest, listedAt) = (read, Environment.TickCount64);
            }
            catch (TimeoutException) { latest = new FolderRead("Not answering", Array.Empty<FolderFile>(), 0); }
            catch (Exception e)
            {
                reading = null;
                latest = new FolderRead("Can't read folder", Array.Empty<FolderFile>(), 0);
                Log.Write($"folder: {e.GetType().Name} {e.HResult:X8}");
            }
            busy = false;
            Draw();
        }

        root.MouseLeave += (_, _) => Draw();
        root.Loaded += (_, _) => alive = true;
        root.Unloaded += (_, _) => { if (!root.IsLoaded) alive = false; };

        var body = new Grid();
        body.Children.Add(cells);
        body.Children.Add(note);
        var all = new DockPanel();
        DockPanel.SetDock(open, Dock.Top);
        all.Children.Add(open);
        all.Children.Add(body);
        root.Child = all;
        Live(root, 3, Read);
        return root;
    }

    private static IEnumerable<(string Text, Action Run)> FolderMenu(Tile t, Action changed)
    {
        yield return ("Choose folder…", () =>
        {
            if (FileItems.Full(FileItems.PickFolder()) is not { } picked) return;
            t.Options["folder"] = picked;
            changed();
        });
        yield return ("Open folder", () => _ = FileItems.Open(FolderShown(t)));
        if (t.Options.ContainsKey("folder"))
            yield return ("Show Downloads", () => { t.Options.Remove("folder"); changed(); });
    }
}
