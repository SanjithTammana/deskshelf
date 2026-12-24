using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>
/// Draws the pictures in the README from a made-up desktop: only apps that come with Windows, an
/// invented calendar and canned weather, so nothing of anyone's ends up in them.
/// </summary>
internal static class Demo
{
    public static void Run(Application app, string output)
    {
        Directory.CreateDirectory(output);
        var data = Path.Combine(Path.GetTempPath(), "deskshelf-demo");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Paths.Use(data);

        app.Startup += async (_, _) =>
        {
            try { await Draw(output, data); }
            catch (Exception e) { File.WriteAllText(Path.Combine(output, "demo-error.txt"), e.ToString()); }
            app.Shutdown();
        };
        app.Run();
    }

    private static async Task Draw(string output, string data)
    {
        var installed = Apps.Installed();
        string? Find(string name) => installed.Where(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(a => Board.StorePrefix + a.Id).FirstOrDefault();

        // Search in the pictures lists only these, not whatever else this computer has.
        var generic = new[] { "Notepad", "Calculator", "Paint", "Snipping Tool", "Terminal", "Task Manager", "Settings", "Registry Editor", "Character Map", "Event Viewer", "Microsoft Edge", "File Explorer", "Photos", "Camera", "Clock" };
        Apps.Latest = installed.Where(x => generic.Contains(x.Name, StringComparer.OrdinalIgnoreCase)).ToList();

        var board = new Board();
        Board.Labels = board.Names;
        List<string> Named(params string[] names)
        {
            var found = new List<string>();
            foreach (var name in names)
                if (Find(name) is { } path) { board.Names[path] = name; found.Add(path); }
            return found;
        }

        var today = DateTime.Today;
        string At(int day, int hour, int minute = 0) => today.AddDays(day).AddHours(hour).AddMinutes(minute).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        var calendar = Path.Combine(data, "demo.ics");
        File.WriteAllText(calendar, "BEGIN:VCALENDAR\r\n" + string.Concat(new[]
        {
            ("Design review", "Room 204", At(1, 10), At(1, 11)), ("Lunch with Sam", "", At(1, 12, 30), At(1, 13, 30)),
            ("Algorithms lecture", "Hall B", At(2, 9, 30), At(2, 11)), ("Ship the release", "", At(3, 16), At(3, 17))
        }.Select((e, i) => $"BEGIN:VEVENT\r\nUID:{i}\r\nSUMMARY:{e.Item1}\r\nLOCATION:{e.Item2}\r\nDTSTART:{e.Item3}\r\nDTEND:{e.Item4}\r\nEND:VEVENT\r\n")) + "END:VCALENDAR\r\n");
        var days = string.Join(",", Enumerable.Range(0, 4).Select(i => $"\"{today.AddDays(i):yyyy-MM-dd}\""));
        Feed.Fetch = _ => Task.FromResult("{\"current\":{\"temperature_2m\":18,\"weather_code\":2},\"daily\":{\"time\":[" + days +
            "],\"weather_code\":[2,0,61,3],\"temperature_2m_max\":[21,23,17,19],\"temperature_2m_min\":[12,13,11,10]}}");

        var window = new BoardWindow(board, Path.Combine(data, "board.json")) { Simulating = true };
        window.Show();
        window.Reflow(new Rect(0, 0, 1180, 720));

        Tile Add(Tile tile, int x, int y) => board.Put(tile, x, y);
        Add(new Tile { Kind = "clock", W = 4, H = 2 }, 0, 0);
        var weather = Add(new Tile { Kind = "weather", W = 4, H = 2, Options = { ["unit"] = "C" } }, 4, 0);
        Add(new Tile { Kind = "agenda", W = 3, H = 3, Options = { ["source"] = Widgets.Seal(calendar) } }, 8, 0);
        var work = Add(new Tile { Name = "Work", W = 2, H = 2, Apps = Named("Notepad", "Calculator", "Paint", "Snipping Tool") }, 0, 2);
        var tools = Add(new Tile { Name = "Tools", Apps = Named("Terminal", "Task Manager", "Settings", "Registry Editor", "Character Map", "Event Viewer") }, 2, 2);
        Add(new Tile { Apps = Named("Microsoft Edge") }, 3, 2);
        Add(new Tile { Apps = Named("File Explorer") }, 2, 3);
        Add(new Tile { Apps = Named("Photos") }, 3, 3);
        Add(new Tile { Kind = "system", W = 2, H = 2 }, 4, 2);
        Add(new Tile { Kind = "calendar", W = 2, H = 2 }, 6, 2);
        Add(new Tile { Kind = "notes", W = 3, H = 2, Options = { ["text"] = "water the plants\nbook the train" } }, 0, 4);
        Add(new Tile { Kind = "battery" }, 3, 4);
        board.Tiles.RemoveAll(t => t.Kind == "apps" && t.Apps.Count == 0);
        Add(new Tile { Apps = Named("Calculator"), Page = 1 }, 0, 0);
        window.SetCity(weather, new Widgets.Place("Lisbon", "Portugal", 38.72, -9.14));
        window.Rebuild();
        await Task.Delay(2500);
        Picture(window.Surface, Path.Combine(output, "board.png"));

        window.Expand(tools);
        await Task.Delay(600);
        Picture(window.Surface, Path.Combine(output, "group.png"));
        window.Collapse();

        foreach (var (theme, file) in new[] { ("White & gold", "light.png"), ("Forest", "forest.png") })
        {
            var preset = Theme.Presets().FirstOrDefault(t => t.Name == theme) ?? Theme.Presets()[^1];
            window.SetTheme(preset);
            await Task.Delay(5000);
            Picture(window.Surface, Path.Combine(output, file));
        }
        window.SetTheme(Theme.Presets()[0]);
        await Task.Delay(4000);

        window.SetEditing(true);
        await Task.Delay(1200);
        Picture(window.Surface, Path.Combine(output, "edit.png"));
        window.SetEditing(false);

        var search = window.Search("ca");
        await Task.Delay(1500);
        Picture((FrameworkElement)search.Content, Path.Combine(output, "search.png"));
        search.Dismiss();
        File.WriteAllText(Path.Combine(output, "themes.txt"), string.Join(", ", Theme.Presets().Select(t => t.Name)) + Environment.NewLine + work.Apps.Count + " " + tools.Apps.Count);
    }

    private static void Picture(FrameworkElement element, string file)
    {
        element.UpdateLayout();
        var (width, height) = (element.ActualWidth, element.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, width, height) }, null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap((int)(width * 1.5), (int)(height * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
