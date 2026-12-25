using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- shelf: files parked for later. It holds where they are, never the files ----

    internal const int ShelfMost = 500;

    internal static List<string> ShelfPaths(Tile t)
    {
        var paths = new List<string>();
        try
        {
            using var saved = JsonDocument.Parse(Option(t, "_items", "[]"));
            if (saved.RootElement.ValueKind != JsonValueKind.Array) return paths;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in saved.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && FileItems.Full(item.GetString()) is { } path && seen.Add(path))
                {
                    paths.Add(path);
                    if (paths.Count == ShelfMost) break;
                }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { } // half a character in the text gives either of the last two
        return paths;
    }

    /// <summary>Parks what was dropped, and says how many of them were new.</summary>
    internal static int ShelfAdd(Tile t, IEnumerable<string> dropped)
    {
        var paths = ShelfPaths(t);
        var seen = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var before = paths.Count;
        foreach (var one in dropped)
            if (paths.Count < ShelfMost && FileItems.Full(one) is { } path && seen.Add(path)) paths.Add(path);
        if (paths.Count > before) t.Options["_items"] = JsonSerializer.Serialize(paths);
        return paths.Count - before;
    }

    // Link first: whatever is dragged here stays where it is, so the source is never asked to move it.
    private static DragDropEffects ShelfTakes(Tile t, IDataObject data, DragDropEffects allowed)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop) || (data.GetDataPresent(OwnDrag) && data.GetData(OwnDrag) as string == t.Id)) return DragDropEffects.None;
        return (allowed & DragDropEffects.Link) != 0 ? DragDropEffects.Link : allowed & DragDropEffects.Copy;
    }

    private static FrameworkElement Shelf(Tile t, Action changed)
    {
        var root = new Border { Background = Brushes.Transparent, AllowDrop = true, Padding = new Thickness(8, 7, 8, 5) };
        var (wide, tall) = (t.W * Look.Cell + (t.W - 1) * Look.Gap - 18, t.H * Look.Cell + (t.H - 1) * Look.Gap - 32);
        var across = Math.Max(1, (int)((wide - 8) / 56)); // 8 is the scrollbar's
        var down = Math.Max(1, (int)(tall / 52));
        var (cellW, cellH) = (Math.Floor((wide - 8) / across), Math.Floor(tall / down));

        var head = new DockPanel { Height = 18 };
        var title = Look.Text("SHELF", 9, Look.Dim);
        var cells = new WrapPanel();
        var scroll = new ScrollViewer { Content = cells, Height = down * cellH, VerticalAlignment = VerticalAlignment.Top, Focusable = false };
        // Beside a single row a scrollbar is only a stray dot; the wheel still turns it.
        scroll.VerticalScrollBarVisibility = down > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = Look.ScrollStyle();
        var wheel = 0;
        // Whole rows at a time, so none is left cut in half.
        scroll.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            wheel += e.Delta;
            var rows = wheel / 120; // a touchpad sends many small steps
            if (rows == 0) return;
            wheel -= rows * 120;
            scroll.ScrollToVerticalOffset((Math.Round(scroll.VerticalOffset / cellH) - rows) * cellH);
        };
        var empty = Look.Text("Drop files here", 10, Look.Dim);
        empty.HorizontalAlignment = HorizontalAlignment.Center;

        var (armed, armedAt, alive, takenAt) = (false, 0L, true, -1_000_000L);
        var made = new Dictionary<string, FileCell>(StringComparer.OrdinalIgnoreCase);
        var shown = new List<string>();
        var asking = new Dictionary<string, Task<List<(string, FileState)>>>(StringComparer.OrdinalIgnoreCase); // by drive or share
        var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Action draw = () => { };
        Button clear = null!;

        clear = Look.Button("Clear", () =>
        {
            if (!armed) { (armed, armedAt) = (true, Environment.TickCount64); draw(); return; }
            if (Environment.TickCount64 - armedAt < SureAfter) return;
            armed = false;
            t.Options.Remove("_items");
            changed();
            draw();
        }, radius: 8);
        clear.Padding = new Thickness(6, 0, 6, 0);
        clear.ToolTip = "Empties the shelf. The files stay where they are.";
        DockPanel.SetDock(clear, Dock.Right);
        head.Children.Add(clear);
        head.Children.Add(title);

        void Forget(string path)
        {
            // The next one slides under the pointer: the second half of a double-click is not meant for it.
            if (Environment.TickCount64 - takenAt < SureAfter) return;
            takenAt = Environment.TickCount64;
            var paths = ShelfPaths(t);
            paths.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            armed = false;
            t.Options["_items"] = JsonSerializer.Serialize(paths);
            changed();
            draw();
        }

        draw = () =>
        {
            var paths = ShelfPaths(t);
            if (paths.Count == 0) armed = false;
            title.Text = paths.Count == 0 ? "SHELF" : paths.Count >= ShelfMost ? $"SHELF · {paths.Count} FULL" : $"SHELF · {paths.Count}";
            ((TextBlock)clear.Content).Text = armed ? "CLEAR ALL?" : "CLEAR";
            clear.Visibility = paths.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            empty.Visibility = paths.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (paths.SequenceEqual(shown)) return;
            shown = paths;
            foreach (var gone in made.Keys.Except(paths, StringComparer.OrdinalIgnoreCase).ToList()) made.Remove(gone);
            cells.Children.Clear();
            foreach (var path in paths)
            {
                if (!made.TryGetValue(path, out var cell)) made[path] = cell = new FileCell(path, t.Id, cellW, cellH, Forget);
                cells.Children.Add(cell.View);
            }
        };

        // One question at a time to each drive or share, so a dead one holds up nothing else.
        async void Ask(string drive, List<string> paths)
        {
            if (!waiting.Add(drive)) return;
            try
            {
                if (!asking.TryGetValue(drive, out var answer)) asking[drive] = answer = FileItems.Away(() => paths.Select(p => (p, FileItems.State(p))).ToList());
                var states = await answer.WaitAsync(Patience);
                asking.Remove(drive);
                foreach (var (path, state) in states)
                    if (made.TryGetValue(path, out var cell))
                    {
                        cell.Show(state);
                        if (state == FileState.File) _ = cell.LoadPicture(() => alive);
                    }
            }
            catch (TimeoutException)
            {
                foreach (var path in paths)
                    if (made.TryGetValue(path, out var cell)) cell.Show(FileState.Silent);
            }
            catch (Exception e) { asking.Remove(drive); Log.Write($"shelf: {e.GetType().Name} {e.HResult:X8}"); }
            finally { waiting.Remove(drive); }
        }

        void Check()
        {
            draw();
            foreach (var drive in shown.GroupBy(p => Path.GetPathRoot(p) ?? "", StringComparer.OrdinalIgnoreCase)) Ask(drive.Key, drive.ToList());
        }

        void Over(object sender, DragEventArgs e)
        {
            e.Effects = ShelfTakes(t, e.Data, e.AllowedEffects);
            e.Handled = true; // or the board would add what is dropped as apps
        }
        root.DragEnter += Over;
        root.DragOver += Over;
        root.Drop += (sender, e) =>
        {
            Over(sender, e);
            if (e.Effects == DragDropEffects.None) return;
            try
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || ShelfAdd(t, files) == 0) return;
            }
            catch (Exception x) { Log.Write($"shelf drop: {x.GetType().Name} {x.HResult:X8}"); return; }
            armed = false; // "Clear all?" was asked about what was there before
            changed();
            Check();
            scroll.ScrollToBottom();
        };
        root.MouseLeave += (_, _) => { if (!armed) return; armed = false; draw(); };
        root.Loaded += (_, _) => alive = true;
        root.Unloaded += (_, _) => { if (!root.IsLoaded) alive = false; };

        var body = new Grid();
        body.Children.Add(scroll);
        body.Children.Add(empty);
        var all = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        all.Children.Add(head);
        all.Children.Add(body);
        root.Child = all;
        Live(root, 5, Check);
        return root;
    }

    private static IEnumerable<(string Text, Action Run)> ShelfMenu(Tile t, Action changed) => Array.Empty<(string, Action)>();
}
