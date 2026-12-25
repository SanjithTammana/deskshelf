using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- photos: the pictures of a folder, one at a time ----

    private static readonly (int Seconds, string Words)[] PhotoPaces = { (10, "10 seconds"), (60, "minute"), (600, "10 minutes"), (3600, "hour") };

    private static string PhotoFolder(Tile t) => FileItems.Full(Option(t, "folder", "")) ?? FileItems.Pictures();

    private static int PhotoPace(Tile t) =>
        int.TryParse(Option(t, "every", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? Math.Clamp(seconds, 1, 86_400) : 60;

    private static FrameworkElement Photos(Tile t, Action changed)
    {
        var picture = new Border { CornerRadius = new CornerRadius(23) };
        var note = Look.Text("", t.W == 1 ? 9 : 10, Look.Dim);
        (note.HorizontalAlignment, note.TextAlignment, note.TextWrapping, note.Margin) = (HorizontalAlignment.Center, TextAlignment.Center, TextWrapping.Wrap, new Thickness(8));
        var root = new Grid { Background = Brushes.Transparent };
        root.Children.Add(picture);
        root.Children.Add(note);

        var folder = PhotoFolder(t);
        var pace = PhotoPace(t) * 1000L;
        // Twice the size on screen, so it stays sharp on a scaled display.
        var (wide, tall) = (2 * (int)(t.W * Look.Cell + (t.W - 1) * Look.Gap), 2 * (int)(t.H * Look.Cell + (t.H - 1) * Look.Gap));
        PhotoScan? scan = null;
        Task<PhotoScan>? scanning = null;
        var pictures = new List<string>();
        string? current = null;
        var (busy, scannedAt, shownAt, checkedAt) = (false, 0L, 0L, 0L);
        var (alive, turned) = (true, Option(t, "turn", ""));
        // A load that ends after the widget was redrawn must not write over what was chosen since.
        bool Stale() => !alive || PhotoFolder(t) != folder || Option(t, "turn", "") != turned;

        void Say(string words)
        {
            (current, picture.Background, root.ToolTip, root.Cursor) = (null, null, null, null);
            note.Text = words;
        }

        async Task Next()
        {
            var saved = Option(t, "_photo", "");
            var skip = current ?? Option(t, "_skip", "");
            for (var tries = 0; tries < 8 && pictures.Count > 0; tries++)
            {
                // The one that was up before a redraw or a restart comes back first.
                var path = current is null && saved.Length > 0 && pictures.Contains(saved) ? saved : pictures[Random.Shared.Next(pictures.Count)];
                if (path == skip && pictures.Count > 1) path = pictures[(pictures.IndexOf(path) + 1) % pictures.Count];
                if (path == current) break; // the only one
                var read = await FileItems.Away(() => PictureFiles.Load(path, wide, tall)).WaitAsync(Patience);
                if (Stale()) return;
                if (read is null) { pictures.Remove(path); saved = ""; continue; }
                (current, shownAt, checkedAt) = (path, Environment.TickCount64, Environment.TickCount64);
                t.Options["_photo"] = path;
                t.Options.Remove("_skip");
                picture.Background = new ImageBrush(read) { Stretch = Stretch.UniformToFill };
                (note.Text, root.ToolTip, root.Cursor) = ("", FileItems.Name(path), System.Windows.Input.Cursors.Hand);
                return;
            }
            shownAt = Environment.TickCount64; // nothing better: wait a turn before trying again
            // With more left to try, the next second carries on without a word.
            if (current is null && pictures.Count == 0) Say("Can't show these pictures");
        }

        async void Turn()
        {
            if (busy) return;
            busy = true;
            try
            {
                var now = Environment.TickCount64;
                // With nothing to show, looked at again soon: a drive may have been plugged back in.
                if (scan is null || now - scannedAt > (pictures.Count == 0 ? 15_000 : 300_000))
                {
                    scanning ??= FileItems.Away(() => PictureFiles.Scan(folder));
                    var read = await scanning.WaitAsync(Patience);
                    (scanning, scan, scannedAt) = (null, read, Environment.TickCount64);
                    pictures = read.Pictures.ToList();
                    if (current is not null && !pictures.Contains(current)) Say("");
                }
                if (scan.Problem is { } problem) Say(problem);
                else if (current is null && pictures.Count == 0)
                    Say(scan.Pictures.Count > 0 ? "Can't show these pictures" : scan.Online > 0 ? "Pictures are online only" : "No pictures here");
                else if (current is null || Environment.TickCount64 - shownAt >= pace) await Next();
                else if (Environment.TickCount64 - checkedAt >= 4000)
                {
                    checkedAt = Environment.TickCount64;
                    var showing = current;
                    if (!await FileItems.Away(() => File.Exists(showing)).WaitAsync(Patience))
                    {
                        pictures.Remove(showing);
                        Say("");
                        scan = null; // the folder may have gone with it
                    }
                }
            }
            catch (TimeoutException)
            {
                scan = null; // ask the folder again, one question at a time, before loading from it
                Say("Not answering");
            }
            catch (Exception e)
            {
                (scanning, scan) = (null, null);
                Say("Can't read folder");
                Log.Write($"photos: {e.GetType().Name} {e.HResult:X8}");
            }
            busy = false;
        }

        // A click opens the picture; a drag still moves the widget.
        root.Tag = (Action)(() => { if (current is not null) _ = FileItems.Open(current); });
        root.Loaded += (_, _) => alive = true;
        root.Unloaded += (_, _) => { if (!root.IsLoaded) alive = false; };
        Live(root, 1, Turn);
        return root;
    }

    private static IEnumerable<(string Text, Action Run)> PhotosMenu(Tile t, Action changed)
    {
        yield return ("Choose folder…", () =>
        {
            if (FileItems.Full(FileItems.PickFolder()) is not { } picked) return;
            t.Options["folder"] = picked;
            t.Options.Remove("_photo");
            changed();
        });
        if (t.Options.ContainsKey("folder"))
            yield return ("Use Pictures", () => { t.Options.Remove("folder"); t.Options.Remove("_photo"); changed(); });
        yield return ("Next picture", () =>
        {
            t.Options["_skip"] = Option(t, "_photo", "");
            t.Options.Remove("_photo");
            // Not a setting, only a way to have the widget drawn again.
            t.Options["turn"] = Option(t, "turn", "") == "a" ? "b" : "a";
            changed();
        });
        foreach (var (seconds, words) in PhotoPaces)
            yield return ($"{(PhotoPace(t) == seconds ? "• " : "")}Change every {words}", () =>
            {
                t.Options["every"] = seconds.ToString(CultureInfo.InvariantCulture);
                changed();
            });
    }
}
