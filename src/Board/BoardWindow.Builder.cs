using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>The widget builder: a blank grid of the chosen size, filled with pieces of apps, this computer and files.</summary>
internal sealed partial class BoardWindow
{
    private sealed class Draft
    {
        public required Tile Tile;            // what is being built; the board is not touched until Save
        public Tile? Existing;                // the widget being edited, if it is not a new one
        public string Source = "";            // the source whose pieces are listed
        public string Find = "";
        public readonly Dictionary<string, Content?> Data = new();
        public List<Block> Spare = new();     // set aside by a smaller size, back when there is room again
        // Where each piece pulled inside a smaller size really is, and where it was pulled to.
        public readonly Dictionary<Block, (Int32Rect Really, Int32Rect Shown)> Was = new(ReferenceEqualityComparer.Instance);
        public int Round;                     // the app list on show; icons still loading for an older one stop
        public Grid Canvas = null!;
        public StackPanel Pieces = null!;
    }

    private Draft? _draft;

    internal Tile? Drafting => _draft?.Tile;

    public void BuildWidget(Tile? existing = null)
    {
        _draft = new Draft
        {
            Existing = existing,
            Tile = new Tile
            {
                Kind = "custom", W = existing?.W ?? 2, H = existing?.H ?? 2,
                Blocks = (existing?.Blocks ?? new()).Select(Copy).ToList()
            }
        };
        SetAside(); // made smaller on the desktop, some pieces have no place until there is room
        Sheet(BuilderSheet);
        foreach (var source in _draft.Tile.Blocks!.Select(b => b.Source).Distinct().ToList()) _ = Load(source);
    }

    private static Block Copy(Block b) => new() { Source = b.Source, Piece = b.Piece, Text = b.Text, Target = b.Target, X = b.X, Y = b.Y, W = b.W, H = b.H };

    // Reads a source aside, then redraws what shows it.
    private async Task Load(string source)
    {
        var draft = _draft;
        if (draft is null || source is "" or Sources.Button or Sources.Text) return;
        try
        {
            var content = await AppProbe.Aside(() => Sources.Read(source, DateTime.Now));
            if (_draft != draft) return;
            draft.Data[source] = content;
            DrawCanvas();
            if (draft.Source == source) DrawPieces();
        }
        catch (Exception e) { Log.Write($"builder: {e.GetType().Name} {e.HResult:X8}"); }
    }

    internal Task Pick(string source)
    {
        if (_draft is null) return Task.CompletedTask;
        _draft.Source = source;
        DrawPieces();
        return Load(source);
    }

    // ---- the blocks ----

    private bool FreeAt(Block self, int x, int y, int w, int h)
    {
        var tile = _draft!.Tile;
        if (x < 0 || y < 0 || w < 1 || h < 1 || x + w > tile.W * 2 || y + h > tile.H * 2) return false;
        return tile.Blocks!.All(b => b == self || x >= b.X + b.W || b.X >= x + w || y >= b.Y + b.H || b.Y >= y + h);
    }

    /// <summary>Moves or resizes a block, if it fits there without covering another.</summary>
    internal bool Reshape(Block b, int x, int y, int w, int h)
    {
        if (_draft is null || !FreeAt(b, x, y, w, h)) return false;
        (b.X, b.Y, b.W, b.H) = (x, y, w, h);
        return true;
    }

    /// <summary>Puts a new block in the first gap that takes it, smaller if it has to be.</summary>
    internal Block? AddBlock(string source, string piece, int w, int h, string text = "", string target = "")
    {
        if (_draft is null || _draft.Tile.Blocks!.Count >= 40) return null;
        var tile = _draft.Tile;
        var block = new Block { Source = source, Piece = piece, Text = text, Target = target };
        var sizes = new[] { (w, h), (Math.Min(w, 2), Math.Min(h, 2)), (2, 1), (1, 1) };
        foreach (var (bw, bh) in sizes.Select(s => (Math.Min(s.Item1, tile.W * 2), Math.Min(s.Item2, tile.H * 2))))
            for (var y = 0; y <= tile.H * 2 - bh; y++)
                for (var x = 0; x <= tile.W * 2 - bw; x++)
                {
                    if (!FreeAt(block, x, y, bw, bh)) continue;
                    (block.X, block.Y, block.W, block.H) = (x, y, bw, bh);
                    tile.Blocks.Add(block);
                    DrawCanvas();
                    return block;
                }
        Notify("No room left. Shrink or remove a piece, or choose a bigger size.");
        return null;
    }

    internal void RemoveBlock(Block b)
    {
        _draft?.Tile.Blocks!.Remove(b);
        DrawCanvas();
    }

    internal void Resize(int w, int h)
    {
        if (_draft is null) return;
        var tile = _draft.Tile;
        (tile.W, tile.H) = (w, h);
        SetAside();
        ShowOverlay();
    }

    private void SetAside()
    {
        if (_draft is null) return;
        var tile = _draft.Tile;
        var (w, h) = (tile.W, tile.H);
        // Blocks are pulled inside; one that then has no room of its own waits for a size that has.
        var blocks = tile.Blocks!.Select(Unpulled).Concat(_draft.Spare).ToList();
        tile.Blocks!.Clear();
        _draft.Spare = new();
        foreach (var b in blocks)
        {
            var c = Copy(b);
            (c.W, c.H) = (Math.Min(c.W, w * 2), Math.Min(c.H, h * 2));
            (c.X, c.Y) = (Math.Min(c.X, w * 2 - c.W), Math.Min(c.Y, h * 2 - c.H));
            if (FreeAt(c, c.X, c.Y, c.W, c.H))
            {
                tile.Blocks.Add(c);
                _draft.Was[c] = (At(b), At(c));
            }
            else _draft.Spare.Add(b);
        }
    }

    private static Int32Rect At(Block b) => new(b.X, b.Y, b.W, b.H);

    // A piece left where it was pulled to goes back to where it really is; one the person moved stays moved.
    private Block Unpulled(Block b)
    {
        if (_draft is null || !_draft.Was.TryGetValue(b, out var was) || was.Shown != At(b)) return b;
        var real = Copy(b);
        (real.X, real.Y, real.W, real.H) = (was.Really.X, was.Really.Y, was.Really.Width, was.Really.Height);
        return real;
    }

    // Where the widget cannot go at its size, the builder stays open with everything in it.
    internal void SaveWidget()
    {
        if (_draft is not { } draft) return;
        var (made, existing) = (draft.Tile, draft.Existing);
        // Pieces with no place at this size are kept with the widget, as they are when it is shrunk on the desktop.
        var kept = made.Blocks!.Select(Unpulled).Concat(draft.Spare).ToList();
        if (existing is null || !Board.Tiles.Contains(existing))
        {
            if (Board.Nearest(new Tile { W = made.W, H = made.H, Page = Board.Page }, (Board.Columns - made.W) / 2.0, 0) is null)
            {
                Notify("No room for that size on this page. Choose a smaller one.");
                return;
            }
            _draft = null;
            AddWidget("custom", made.W, made.H, blocks: kept);
            return;
        }
        if ((existing.W, existing.H) != (made.W, made.H) && !Resize(existing, made.W, made.H))
        {
            Notify("No room here for that size. Choose another, or cancel and move the widget first.");
            return;
        }
        CloseOverlay();
        existing.Blocks = kept;
        Rebuild();
        Changed();
    }

    // ---- the panel ----

    private (string, FrameworkElement, FrameworkElement?) BuilderSheet()
    {
        var draft = _draft!;
        var left = new StackPanel { Width = 360 };
        var sizes = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var (w, h) in Widgets.Find("custom")!.Sizes)
        {
            var chip = Look.Button($"{w}×{h}", () => Resize(w, h), draft.Tile.W == w && draft.Tile.H == h, 9);
            (chip.Padding, chip.Margin) = (new Thickness(8, 3, 8, 3), new Thickness(2));
            sizes.Children.Add(chip);
        }
        left.Children.Add(sizes);

        draft.Canvas = Widgets.Units(draft.Tile.W, draft.Tile.H);
        var (width, height) = (Size(draft.Tile.W), Size(draft.Tile.H));
        var frame = Look.Panel();
        (frame.Width, frame.Height, frame.Background, frame.Padding) = (width, height, Look.Surface, new Thickness(5));
        frame.Child = draft.Canvas;
        // Small widgets are shown larger while they are being built.
        var scale = Math.Min(2.2, Math.Min(350 / width, 300 / height));
        frame.LayoutTransform = new ScaleTransform(scale, scale);
        frame.HorizontalAlignment = HorizontalAlignment.Center;
        left.Children.Add(frame);
        var hint = Look.Text("Drag a piece to move it, its corner to resize it.", 9.5, Look.Dim);
        (hint.HorizontalAlignment, hint.Margin) = (HorizontalAlignment.Center, new Thickness(0, 10, 0, 0));
        left.Children.Add(hint);

        var right = new StackPanel { Width = 250, Margin = new Thickness(18, 0, 0, 0) };
        draft.Pieces = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        right.Children.Add(draft.Pieces);
        right.Children.Add(SourceList());

        var body = new StackPanel { Orientation = Orientation.Horizontal };
        body.Children.Add(left);
        body.Children.Add(right);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(Look.Button("Cancel", () => { _draft = null; CloseOverlay(); }));
        var save = Look.Button(draft.Existing is null ? "Add to screen" : "Save", SaveWidget, filled: true);
        save.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(save);

        DrawCanvas();
        DrawPieces();
        return (draft.Existing is null ? "Build a widget" : "Edit widget", body, footer);
    }

    private void DrawCanvas()
    {
        if (_draft is not { Canvas: { } canvas } draft) return;
        var tile = draft.Tile;
        canvas.Children.Clear();
        foreach (var block in tile.Blocks!)
        {
            var view = Widgets.BlockView(block, draft.Data.GetValueOrDefault(block.Source));
            view.IsHitTestVisible = false; // in the builder a press moves the block; it does not use it
            var holder = new Grid { Background = Brushes.Transparent };
            holder.Children.Add(new Border { Child = view, ClipToBounds = true, Margin = new Thickness(2) });
            var box = new Border
            {
                Child = holder, Margin = new Thickness(1), CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1), BorderBrush = Look.Faint, Cursor = Cursors.SizeAll, Background = Brushes.Transparent
            };
            var remove = Look.Button("×", () => RemoveBlock(block), radius: 8);
            (remove.Width, remove.Height, remove.Padding) = (15, 15, new Thickness(0));
            (remove.FontSize, remove.Background) = (10, Look.Surface);
            (remove.HorizontalAlignment, remove.VerticalAlignment) = (HorizontalAlignment.Right, VerticalAlignment.Top);
            holder.Children.Add(remove);
            var grip = new Border
            {
                Width = 12, Height = 12, Background = Brushes.Transparent, Cursor = Cursors.SizeNWSE,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Child = new System.Windows.Shapes.Path { Data = Geometry.Parse("M 9,2 A 7,7 0 0 1 2,9"), Stroke = Look.Ink, StrokeThickness = 2 }
            };
            holder.Children.Add(grip);
            Widgets.Seat(box, block, tile.W, tile.H);
            Dragging(box, grip, block, canvas);
            canvas.Children.Add(box);
        }
        if (tile.Blocks.Count > 0) return;
        var empty = Look.Text("Pick something on the right", 10, Look.Dim);
        (empty.HorizontalAlignment, empty.TextWrapping) = (HorizontalAlignment.Center, TextWrapping.Wrap);
        Grid.SetColumnSpan(empty, tile.W * 2);
        Grid.SetRowSpan(empty, tile.H * 2);
        canvas.Children.Add(empty);
    }

    private void Dragging(Border box, FrameworkElement grip, Block block, Grid canvas)
    {
        Point start = default;
        (int X, int Y, int W, int H) from = default;
        var sizing = false;
        box.MouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(canvas);
            from = (block.X, block.Y, block.W, block.H);
            sizing = grip.IsMouseOver;
            box.CaptureMouse();
            e.Handled = true;
        };
        box.MouseMove += (_, e) =>
        {
            if (!box.IsMouseCaptured || _draft is null) return;
            var moved = e.GetPosition(canvas) - start;
            var dx = (int)Math.Round(moved.X / (canvas.ActualWidth / (_draft.Tile.W * 2)));
            var dy = (int)Math.Round(moved.Y / (canvas.ActualHeight / (_draft.Tile.H * 2)));
            var changed = sizing ? Reshape(block, from.X, from.Y, from.W + dx, from.H + dy) : Reshape(block, from.X + dx, from.Y + dy, from.W, from.H);
            if (changed) Widgets.Seat(box, block, _draft.Tile.W, _draft.Tile.H);
        };
        box.MouseLeftButtonUp += (_, e) =>
        {
            box.ReleaseMouseCapture();
            e.Handled = true;
            DrawCanvas(); // drawn again at its new size
        };
    }

    // ---- what can be put on it ----

    private FrameworkElement SourceList()
    {
        var draft = _draft!;
        var panel = new StackPanel();
        var label = Look.Text("ADD FROM", 9.5, Look.Dim);
        label.Margin = new Thickness(2, 0, 0, 6);
        panel.Children.Add(label);
        var search = Field(draft.Find, "Search apps");
        var placeholder = Look.Text("Search apps…", 11, Look.Dim);
        (placeholder.Margin, placeholder.IsHitTestVisible) = (new Thickness(10, 0, 0, 0), false);
        placeholder.Visibility = draft.Find.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Add(new Grid { Children = { search, placeholder } });
        var list = new StackPanel();
        var waiting = new List<(string Path, Image Picture)>();

        void Entry(string source, string name, string? icon, string note = "")
        {
            var line = new DockPanel();
            if (note.Length > 0)
            {
                var mark = Look.Text(note, 9, Look.Red);
                DockPanel.SetDock(mark, Dock.Right);
                line.Children.Add(mark);
            }
            if (icon is not null && Board.Exists(icon))
            {
                var picture = new Image { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) };
                waiting.Add((icon, picture));
                line.Children.Add(picture);
            }
            line.Children.Add(Look.Text(name, 10.5));
            var button = Look.Button(line, () => _ = Pick(source), radius: 9);
            (button.BorderThickness, button.HorizontalContentAlignment, button.Padding) = (new Thickness(0), HorizontalAlignment.Stretch, new Thickness(8, 4, 8, 4));
            list.Children.Add(button);
        }

        void Fill()
        {
            var mine = ++draft.Round;
            list.Children.Clear();
            waiting.Clear();
            var find = draft.Find.Trim();
            bool Matches(string name) => name.Contains(find, StringComparison.CurrentCultureIgnoreCase);
            if (find.Length == 0)
            {
                Entry(Sources.System, "This computer", null);
                Entry(Sources.Button, "Button that opens something", null);
                Entry(Sources.Text, "Your own words", null);
                foreach (var file in WidgetFile.Names())
                    Entry(Sources.File + file, WidgetFile.Read(file, DateTime.Now)?.Title ?? Path.GetFileNameWithoutExtension(file), null);
            }
            // Every app on the computer, the newly installed first, then those already on a screen.
            var apps = new List<string>(Board.Root.Newest.Where(Board.Exists));
            apps.AddRange(Board.Root.AllTiles.SelectMany(t => t.Apps).Where(Board.Exists));
            foreach (var (name, id) in (Apps.Latest ?? new()).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Board.Names.TryAdd(Board.StorePrefix + id, name);
                apps.Add(Board.StorePrefix + id);
            }
            var seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var path in apps.Where(p => Matches(Board.Stem(p))))
            {
                if (!seen.Add(Board.Stem(path))) continue;
                Entry(Sources.App + path, Board.Stem(path), path, Board.Root.Newest.Contains(path) ? "new" : "");
                if (seen.Count >= 40) break;
            }
            var wanted = waiting.ToList();
            var (mono, size) = (Look.Theme.Recolor, (int)Math.Round(16 * Icons.Scale));
            var loader = new Thread(() =>
            {
                foreach (var (path, picture) in wanted)
                {
                    if (mine != draft.Round) return;
                    try
                    {
                        var source = Icons.Get(path, mono, size, keep: false);
                        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => picture.Source = source);
                    }
                    catch (Exception e) { Log.Write($"icon: {e.GetType().Name}"); }
                }
            }) { IsBackground = true };
            loader.SetApartmentState(ApartmentState.STA);
            loader.Start();
        }

        search.TextChanged += (_, _) =>
        {
            draft.Find = search.Text;
            placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Fill();
        };
        Fill();
        var scroll = new ScrollViewer { Content = list, Height = Math.Max(120, Math.Min(300, Height - 480)), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 0) };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = Look.ScrollStyle();
        panel.Children.Add(scroll);
        return panel;
    }

    private static TextBox Field(string text, string hint) => new()
    {
        Text = text, ToolTip = hint, FontFamily = Look.Mono, FontSize = 11, Foreground = Look.Ink, CaretBrush = Look.Ink,
        Background = Look.Hover, BorderThickness = new Thickness(0), Padding = new Thickness(8, 5, 8, 5)
    };

    // The pieces of the chosen source, or the few words a button or text needs.
    private void DrawPieces()
    {
        if (_draft is not { Pieces: { } panel } draft) return;
        panel.Children.Clear();
        var source = draft.Source;
        if (source.Length == 0) return;

        void Heading(string text)
        {
            var label = Look.Text(text.ToUpperInvariant(), 9.5, Look.Dim);
            label.Margin = new Thickness(2, 0, 0, 6);
            panel.Children.Add(label);
        }

        if (source is Sources.Text or Sources.Button)
        {
            Heading(source == Sources.Text ? "Your words" : "Button");
            var words = Field("", source == Sources.Text ? "Words to show" : "Button label");
            panel.Children.Add(words);
            TextBox? target = null;
            if (source == Sources.Button)
            {
                var opens = Look.Text("Opens (a web address, file, folder or program)", 9, Look.Dim);
                opens.Margin = new Thickness(2, 6, 0, 3);
                panel.Children.Add(opens);
                target = Field("", "What it opens");
                panel.Children.Add(target);
                var choose = Look.Button("Choose a file…", () =>
                {
                    var dialog = new Microsoft.Win32.OpenFileDialog { Title = "What the button opens", DereferenceLinks = false };
                    if (dialog.ShowDialog(this) == true) target.Text = dialog.FileName;
                }, radius: 9);
                (choose.HorizontalAlignment, choose.Margin) = (HorizontalAlignment.Left, new Thickness(0, 6, 0, 0));
                panel.Children.Add(choose);
            }
            var add = Look.Button("Add", () =>
            {
                var text = words.Text.Trim();
                var opens = target?.Text.Trim() ?? "";
                if (source == Sources.Text && text.Length == 0) return;
                if (source == Sources.Button && opens.Length == 0) return;
                if (text.Length == 0) text = Uri.TryCreate(opens, UriKind.Absolute, out var web) && web.Host.Length > 0 && !web.IsFile ? web.Host
                    : Path.GetFileNameWithoutExtension(opens.TrimEnd('\\', '/')) is { Length: > 0 } stem ? stem : opens;
                AddBlock(source, source, source == Sources.Text ? 4 : 2, source == Sources.Text ? 1 : 2, text, opens);
            }, filled: true, radius: 9);
            (add.HorizontalAlignment, add.Margin) = (HorizontalAlignment.Left, new Thickness(0, 8, 0, 0));
            panel.Children.Add(add);
            return;
        }

        var app = source.StartsWith(Sources.App, StringComparison.Ordinal) ? source[Sources.App.Length..] : null;
        Heading(app is not null ? Board.Stem(app) : draft.Data.GetValueOrDefault(source)?.Title ?? "Pieces");
        if (!draft.Data.TryGetValue(source, out var content)) { panel.Children.Add(Look.Text("Reading…", 10, Look.Dim)); return; }
        var chips = new WrapPanel();
        foreach (var piece in Sources.Pieces(source, content))
        {
            var figure = content!.Figures.FirstOrDefault(f => piece.Id == "stat:" + f.Key);
            var chip = Look.Button(figure is null ? piece.Label : $"{piece.Label}  {figure.Value}", () => AddBlock(source, piece.Id, piece.W, piece.H), radius: 9);
            (chip.Padding, chip.Margin) = (new Thickness(8, 4, 8, 4), new Thickness(0, 0, 5, 5));
            chips.Children.Add(chip);
        }
        panel.Children.Add(chips);
        if (chips.Children.Count == 0) panel.Children.Add(Look.Text("Nothing to show from this yet", 10, Look.Dim));
    }

    // ---- an assistant as the author ----

    internal const string AssistantRequest = """
        Make me a widget for DeskShelf (my Windows desktop app). Ask me what it should show first.

        A widget is one JSON file in %LOCALAPPDATA%\DeskShelf\widgets; DeskShelf redraws it whenever it changes.
        Shape (every field optional, under 64 KB):
        {"title": "", "value": "the big figure", "caption": "", "link": "https://…",
         "rows": [{"label": "", "value": "", "progress": 0.5}],
         "timeline": [{"date": "2027-01-01T09:00:00", "value": "", "caption": ""}]}
        It is data only: DeskShelf runs nothing from it, and "link" must be http or https.

        To keep it current, write a small script that rewrites the file, show it to me, and tell me how to
        schedule it. Do not put passwords, keys or other secrets in the file or the script.
        """;

    internal void CopyAssistantRequest()
    {
        CloseOverlay();
        try
        {
            if (!Simulating) Clipboard.SetText(AssistantRequest);
            Notify("Copied. Paste it to Claude, Codex or another assistant on this computer.");
        }
        catch (System.Runtime.InteropServices.ExternalException) { Notify("The clipboard is busy. Try again."); }
    }
}
