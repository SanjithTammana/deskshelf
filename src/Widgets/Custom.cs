using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>A widget a person built: blocks on a grid of half tiles, each showing one piece of a source.</summary>
internal static partial class Widgets
{
    internal static (long Idle, long Busy) ProcessorTimes()
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        return (idle, kernel + user);
    }

    internal static int MemoryLoad()
    {
        var memory = new MemoryStatus { Length = 64 };
        return GlobalMemoryStatusEx(ref memory) ? (int)memory.Load : 0;
    }

    internal static int? BatteryLevel() =>
        GetSystemPowerStatus(out var power) && (power.Flag & 128) == 0 && power.Percent <= 100 ? power.Percent : null;

    /// <summary>A grid with two columns and rows to the tile, the units blocks are placed in.</summary>
    internal static Grid Units(int w, int h)
    {
        var grid = new Grid { Background = Brushes.Transparent };
        for (var i = 0; i < w * 2; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < h * 2; i++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    // Kept inside the widget, however small it has been made since the block was placed.
    internal static void Seat(FrameworkElement element, Block b, int w, int h)
    {
        var (columns, rows) = (w * 2, h * 2);
        var (bw, bh) = (Math.Clamp(b.W, 1, columns), Math.Clamp(b.H, 1, rows));
        Grid.SetColumn(element, Math.Clamp(b.X, 0, columns - bw));
        Grid.SetRow(element, Math.Clamp(b.Y, 0, rows - bh));
        Grid.SetColumnSpan(element, bw);
        Grid.SetRowSpan(element, bh);
    }

    // Made smaller on the desktop, a widget shows what still has a place; the rest returns with the size.
    internal static List<(Block Block, Int32Rect At)> Seated(Tile t)
    {
        var seated = new List<(Block Block, Int32Rect At)>();
        foreach (var b in (t.Blocks ?? new()).Take(40))
        {
            var probe = new Border();
            Seat(probe, b, t.W, t.H);
            var at = new Int32Rect(Grid.GetColumn(probe), Grid.GetRow(probe), Grid.GetColumnSpan(probe), Grid.GetRowSpan(probe));
            if (!seated.Any(o => at.X < o.At.X + o.At.Width && o.At.X < at.X + at.Width && at.Y < o.At.Y + o.At.Height && o.At.Y < at.Y + at.Height))
                seated.Add((b, at));
        }
        return seated;
    }

    private static FrameworkElement CustomWidget(Tile t)
    {
        var root = Units(t.W, t.H);
        root.Margin = new Thickness(5);
        var blocks = (t.Blocks ?? new()).Take(40).ToList();
        if (blocks.Count == 0)
        {
            var hint = Look.Text("Right-click, then Edit widget", 10, Look.Dim);
            (hint.HorizontalAlignment, hint.TextWrapping) = (HorizontalAlignment.Center, TextWrapping.Wrap);
            Grid.SetColumnSpan(hint, t.W * 2);
            Grid.SetRowSpan(hint, t.H * 2);
            root.Children.Add(hint);
            return root;
        }
        blocks = Seated(t).Select(p => p.Block).ToList();
        var hosts = blocks.Select(b =>
        {
            var host = new Border { Margin = new Thickness(3), ClipToBounds = true, Background = Brushes.Transparent };
            Seat(host, b, t.W, t.H);
            root.Children.Add(host);
            return (Block: b, Host: host, Shown: new string[1]);
        }).ToList();

        void Draw(IReadOnlyDictionary<string, Content?> data)
        {
            foreach (var (b, host, shown) in hosts)
            {
                var content = data.GetValueOrDefault(b.Source);
                var gone = content is null && data.ContainsKey(b.Source); // read, and nothing there
                var now = gone ? "gone" : Signature(b, content);
                if (now == shown[0]) continue; // a block that has not changed keeps its place under the pointer
                shown[0] = now;
                host.Child = BlockView(b, gone ? new Content("Not found", "—", "not found") : content);
            }
        }

        var busy = false;
        var sources = blocks.Select(b => b.Source).Where(s => s is not (Sources.Button or Sources.Text)).Distinct().ToList();
        Draw(new Dictionary<string, Content?>());
        if (sources.Count > 0)
            Live(root, sources.All(s => s == Sources.System) ? 2 : 5, async () =>
            {
                if (busy) return;
                busy = true;
                try { Draw(await AppProbe.Aside(() => sources.ToDictionary(s => s, s => Sources.Read(s, DateTime.Now)))); }
                catch (Exception e) { Log.Write($"widget: {e.GetType().Name} {e.HResult:X8}"); }
                finally { busy = false; }
            });
        return root;
    }

    private static string Signature(Block b, Content? c) => c is null ? "-"
        : string.Join("|", c.Title, c.Value, c.Caption, c.Tap, string.Join(";", c.Rows), string.Join(";", c.Figures));

    /// <summary>One block, drawn to fit the units it covers.</summary>
    internal static FrameworkElement BlockView(Block b, Content? content)
    {
        var centre = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
        void Add(string text, double size, Brush colour)
        {
            var line = Look.Text(text, size, colour);
            line.HorizontalAlignment = HorizontalAlignment.Center;
            centre.Children.Add(line);
        }

        if (b.Source == Sources.Text)
        {
            var words = Look.Text(b.Text, b.H > 1 ? 14 : 11);
            (words.TextWrapping, words.HorizontalAlignment, words.TextAlignment) = (TextWrapping.Wrap, HorizontalAlignment.Center, TextAlignment.Center);
            centre.Children.Add(words);
            return centre;
        }

        if (b.Source == Sources.Button || b.Piece == "open")
        {
            var app = b.Source.StartsWith(Sources.App, StringComparison.Ordinal) ? b.Source[Sources.App.Length..] : null;
            var icon = app ?? b.Target;
            var label = b.Source == Sources.Button ? b.Text : content?.Title ?? Board.Stem(app ?? "");
            if (icon.Length > 0 && Board.Exists(icon)) centre.Children.Add(Look.Icon(icon, Look.Theme.Recolor, b.H > 1 ? 30 : 18));
            Add(label, 10, Look.Ink);
            var face = new Border { CornerRadius = new CornerRadius(12), Background = Look.Hover, Child = centre };
            if (b.Source == Sources.Button && b.Target.Length > 0)
            {
                face.ToolTip = b.Target; // where a button goes can always be seen
                Click(face, () => Start(b.Target));
            }
            else if (content?.Tap is { } open) Click(face, () => Do(open));
            return face;
        }

        if (content is null) { Add("…", 11, Look.Dim); return centre; }

        if (b.Piece == "headline")
        {
            if (b.H > 2) Add(content.Title.ToUpperInvariant(), 9, Look.Dim);
            Add(content.Value, b.H > 1 && b.W > 2 ? 24 : 15, Look.Ink);
            if (b.H > 1) Add(content.Caption, 9, Look.Dim);
            return centre;
        }

        if (b.Piece == "list")
        {
            var list = new StackPanel { Background = Brushes.Transparent };
            var room = (b.H * 44.0 - 8) / 19;
            foreach (var row in content.Rows)
            {
                room -= row.Progress is null ? 1 : 1.6;
                if (room < 0) break;
                list.Children.Add(ItemRow(row, b.W > 3 ? 3 : 1));
                if (row.Progress is { } share) list.Children.Add(Bar(share));
            }
            if (content.Rows.Count == 0) list.Children.Add(Look.Text(content.Caption.Length > 0 ? content.Caption : "Nothing yet", 10, Look.Dim));
            return list;
        }

        var figure = content.Figures.FirstOrDefault(f => b.Piece == "stat:" + f.Key);
        if (figure is null) { Add("—", 14, Look.Dim); return centre; }
        Add(figure.Value, b.H > 1 && b.W > 2 ? 22 : figure.Value.Length > 7 || (b.W == 1 && figure.Value.Length > 3) ? 10 : 15, Look.Ink);
        if (b.H > 1) Add(figure.Label, 9, Look.Dim);
        if (figure.Progress is { } part)
        {
            var bar = Bar(part);
            bar.Margin = new Thickness(6, 3, 6, 0);
            centre.Children.Add(bar);
        }
        centre.ToolTip = figure.Label;
        if (figure.Tap is { } tap) Click(centre, () => Do(tap));
        return centre;
    }
}
