using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>The sheets that open over the board: widget gallery, app picker, themes.</summary>
internal sealed partial class BoardWindow
{
    private Border? _overlay, _toolbar;
    private Func<(string Title, FrameworkElement Body, FrameworkElement? Footer)>? _sheet;
    private ScrollViewer? _scroller;
    private bool _side; // docked at one edge, so the board stays visible behind it
    private Point? _spot, _sideMoved, _centreMoved; // where the open panel is; where the person put each kind
    private double _scroll;
    private string _part = "Icons & text";

    // Shown only while editing.
    private void AddToolbar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        void Add(string text, Action run, bool filled = false)
        {
            var button = Look.Button(text, run, filled, 14);
            (button.Padding, button.Margin) = (new Thickness(14, 6, 14, 6), new Thickness(3, 0, 3, 0));
            row.Children.Add(button);
        }
        var help = Look.Text("Drag to move  ·  pull a corner to resize  ·  − removes", 10, Look.Dim);
        if (Width < 1100) help.Visibility = Visibility.Collapsed;
        help.Margin = new Thickness(10, 0, 12, 0);
        row.Children.Add(help);
        Add("+ Widget", ShowGallery);
        Add("+ App", ShowApps);
        Add("+ Page", AddPage);
        Add("Themes", ShowThemes);
        Add("Done", () => { CloseOverlay(); SetEditing(false); }, true);
        _toolbar = Look.Panel(20);
        _toolbar.Padding = new Thickness(6);
        _toolbar.Child = row;
        _toolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var (w, h) = (_toolbar.DesiredSize.Width, _toolbar.DesiredSize.Height);
        var (x, y) = ((Width - w) / 2, Height - h - 10);
        Canvas.SetLeft(_toolbar, x);
        Canvas.SetTop(_toolbar, y);
        System.Windows.Controls.Panel.SetZIndex(_toolbar, 70);
        Frost(_toolbar, x, y, w, h);
        _canvas.Children.Add(_toolbar);
    }

    /// <summary>Files, programs and folders dragged in from Explorer.</summary>
    public void AddFiles(IEnumerable<string> files, Point at)
    {
        var added = false;
        foreach (var file in files.Where(f => Board.Exists(f) && !Board.Tiles.Any(t => t.Apps.Contains(f, StringComparer.OrdinalIgnoreCase))))
        {
            var tile = new Tile { Apps = { file }, Page = Board.Page };
            if (Board.Nearest(tile, (at.X - _padX) / P - 0.5, (at.Y - _padY) / P - 0.5) is null) { Notify("This page is full. Add a page, or drag it to another."); break; }
            Board.Put(tile, (at.X - _padX) / P - 0.5, (at.Y - _padY) / P - 0.5);
            added = true;
        }
        if (!added) return;
        Rebuild();
        Changed();
    }

    private void Sheet(Func<(string, FrameworkElement, FrameworkElement?)> make, bool side = false)
    {
        _asked++;
        EndPairing();
        Collapse();
        if (!side) CloseOverlay(); // moving on to another panel drops an unkept preview
        (_sheet, _side, _scroller, _spot, _scroll) = (make, side, null, null, 0);
        if (side) Rebuild();
        else ShowOverlay();
        if (!Simulating) Activate();
    }

    private int _asked; // a panel opened or closed since a slower one was asked for wins over it

    public void CloseOverlay()
    {
        _asked++;
        var was = Board.Held;
        if (was is { } held)
        {
            Board.Held = null;
            Board.Restore(held);
            Look.Apply(Board.Theme);
        }
        if (_overlay is not null) _canvas.Children.Remove(_overlay);
        (_overlay, _sheet, _scroller) = (null, null, null);
        EndPairing();
        if (was is null) return;
        Rebuild();
        if (Board.Match.Applied && !Simulating) MatchRequested?.Invoke();
    }

    /// <summary>Makes the previewed theme the real one, here and in Windows.</summary>
    public void Keep(bool apply = false)
    {
        Board.Held = null;
        CloseOverlay();
        Rebuild();
        Changed();
        Control.ControlWindow.ActiveInstance?.RefreshTheme();
        if (Simulating) return;
        Pins.SetStartup(Board.Match.Startup); // whether or not the rest of Windows is being matched
        if (apply || Board.Match.Applied) MatchRequested?.Invoke();
    }

    private void ShowOverlay()
    {
        if (_overlay is not null) _canvas.Children.Remove(_overlay);
        _overlay = null;
        if (_sheet is null) return;
        var (title, body, footer) = _sheet();
        // The title bar drags the panel.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.SizeAll };
        Point? held = null;
        head.MouseLeftButtonDown += (_, e) => { held = e.GetPosition(_overlay); head.CaptureMouse(); e.Handled = true; };
        head.MouseMove += (_, e) => { if (held is { } grab && head.IsMouseCaptured) MovePanel((Point)(e.GetPosition(_canvas) - grab)); };
        head.MouseLeftButtonUp += (_, e) => { held = null; head.ReleaseMouseCapture(); e.Handled = true; };
        var close = Look.Button("×", CloseOverlay, radius: 12);
        (close.Width, close.Height, close.Padding) = (26, 26, new Thickness(0, 0, 0, 2));
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(Look.Text("⠿  " + title.ToUpperInvariant(), 13));
        _scroller = new ScrollViewer { Content = body, VerticalScrollBarVisibility = _side ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto };
        _scroller.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = Look.ScrollStyle();
        var stack = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        stack.Children.Add(head);
        if (footer is not null)
        {
            DockPanel.SetDock(footer, Dock.Bottom);
            stack.Children.Add(footer);
        }
        stack.Children.Add(_scroller);
        _overlay = Look.Panel(28);
        _overlay.Padding = new Thickness(18, 16, 18, 16);
        _overlay.Child = stack;
        _overlay.MaxHeight = Height - (_side ? 16 : 80);
        _overlay.Measure(new System.Windows.Size(double.PositiveInfinity, _overlay.MaxHeight));
        var (w, h) = (_overlay.DesiredSize.Width, _overlay.DesiredSize.Height);
        // Placed once per opening: redrawing for a new theme must not make it jump.
        _spot ??= (_side ? _sideMoved : _centreMoved) ?? (_side ? SideSpot(w) : new Point((Width - w) / 2, (Height - h) / 2 - 20));
        var x = Math.Clamp(_spot.Value.X, 8, Math.Max(8, Width - w - 8));
        var y = Math.Clamp(_spot.Value.Y, 8, Math.Max(8, Height - h - 8));
        Canvas.SetLeft(_overlay, x);
        Canvas.SetTop(_overlay, y);
        System.Windows.Controls.Panel.SetZIndex(_overlay, 80);
        Frost(_overlay, x, y, w, h);
        _canvas.Children.Add(_overlay);
        _scroller.ScrollToVerticalOffset(_scroll);
        _scroller.ScrollChanged += (_, e) => { if (e.VerticalChange != 0) _scroll = e.VerticalOffset; };
    }

    // Dock on whichever side hides fewer tiles.
    private Point SideSpot(double w)
    {
        var left = Board.Tiles.Count(t => t.Page == Board.Page && _padX + t.X * P < w + 8);
        var right = Board.Tiles.Count(t => t.Page == Board.Page && _padX + t.X * P + Size(t.W) > Width - w - 8);
        return new Point(left <= right ? 8 : Width - w - 8, 8);
    }

    public Rect PanelBounds => _overlay is null ? Rect.Empty : new Rect(Canvas.GetLeft(_overlay), Canvas.GetTop(_overlay), _overlay.DesiredSize.Width, _overlay.DesiredSize.Height);

    public void MovePanel(Point to)
    {
        if (_overlay is null) return;
        var (w, h) = (_overlay.DesiredSize.Width, _overlay.DesiredSize.Height);
        var x = Math.Clamp(to.X, 8, Math.Max(8, Width - w - 8));
        var y = Math.Clamp(to.Y, 8, Math.Max(8, Height - h - 8));
        _spot = new Point(x, y);
        if (_side) _sideMoved = _spot;
        else _centreMoved = _spot;
        Canvas.SetLeft(_overlay, x);
        Canvas.SetTop(_overlay, y);
        Look.Aim(_overlay.Background, _place.X + x, _place.Y + y, w, h, _monitor);
    }

    // ---- widget gallery ----

    public void ShowGallery() => _ = OpenGallery();

    // The apps are looked up first, away from the screen's thread, so nothing stutters while Windows answers.
    internal async Task OpenGallery()
    {
        var mine = ++_asked;
        var offered = new List<string>();
        try { offered = await OfferedApps(16); }
        catch (Exception e) { Log.Write($"gallery: {e.GetType().Name} {e.HResult:X8}"); }
        if (mine == _asked) Sheet(() => Gallery(offered)); // unless something else was opened or closed meanwhile
    }

    private (string, FrameworkElement, FrameworkElement?) Gallery(List<string> offered)
    {
        var apps = new WrapPanel { Width = 4 * 208 };
        foreach (var path in offered.Take(4)) Card(apps, "app", Board.Stem(path), new() { ["app"] = path });
        foreach (var file in WidgetFile.Names())
            Card(apps, "feed", WidgetFile.Read(file, DateTime.Now)?.Title ?? Path.GetFileNameWithoutExtension(file), new() { ["file"] = file });

        var own = new WrapPanel { Width = 4 * 208 };
        foreach (var kind in Widgets.All.Where(k => k.Id is not ("app" or "feed" or "custom"))) Card(own, kind.Id, kind.Title, new());

        // The other apps take a line each rather than a whole preview, so the gallery stays short.
        var more = new WrapPanel { Width = 4 * 208, Margin = new Thickness(0, 0, 0, 16) };
        void Chip(FrameworkElement content, Action run)
        {
            var chip = Look.Button(content, run, radius: 12);
            (chip.Padding, chip.Margin) = (new Thickness(10, 5, 10, 5), new Thickness(0, 0, 8, 8));
            more.Children.Add(chip);
        }
        foreach (var path in offered.Skip(4))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var picture = Look.Icon(path, Look.Theme.Recolor, 16);
            picture.Margin = new Thickness(0, 0, 7, 0);
            line.Children.Add(picture);
            line.Children.Add(Look.Text(Board.Stem(path), 10));
            Chip(line, () => AddAppWidget(path, null));
        }
        Chip(Look.Text("Another app…", 10), () => ShowApps(AddAppWidget, "Choose an app"));

        var make = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        make.Children.Add(Look.Button("+  Build your own", () => BuildWidget(), filled: true, radius: 14));
        var ask = Look.Button("Have your AI assistant make one", CopyAssistantRequest, radius: 14);
        ask.Margin = new Thickness(8, 0, 0, 0);
        make.Children.Add(ask);
        var library = Look.Button("Library", () => ShowLibrary("widget"), radius: 14);
        library.Margin = new Thickness(8, 0, 0, 0);
        make.Children.Add(library);

        var body = new StackPanel();
        body.Children.Add(make);
        void Section(string title, FrameworkElement content)
        {
            var label = Look.Label(title, 10);
            (label.Foreground, label.Margin, label.MaxWidth, label.HorizontalAlignment) = (Look.Dim, new Thickness(2, 0, 0, 8), 400, HorizontalAlignment.Left);
            body.Children.Add(label);
            body.Children.Add(content);
        }
        if (apps.Children.Count > 0) Section("Your apps", apps);
        body.Children.Add(more);
        Section("On your desktop", own);
        return ("Add a widget", body, null);
    }

    private void Card(Panel cards, string id, string title, Dictionary<string, string> options)
    {
        var kind = Widgets.Find(id)!;
        var (w, h) = kind.Sizes[kind.Default];
        var sample = Look.Panel();
        (sample.Width, sample.Height, sample.Background) = (Size(w), Size(h), Look.Surface);
        var widget = Widgets.Build(new Tile { Kind = id, W = w, H = h, Options = new(options) }, () => { });
        widget.IsHitTestVisible = false;
        sample.Child = widget;
        var sizes = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (sw, sh) in kind.Sizes)
        {
            var chip = Look.Button($"{sw}×{sh}", () => AddWidget(id, sw, sh, options), radius: 9);
            (chip.Padding, chip.Margin) = (new Thickness(5, 3, 5, 3), new Thickness(1, 0, 1, 2));
            sizes.Children.Add(chip);
        }
        var card = new StackPanel { Width = 208, Margin = new Thickness(0, 0, 0, 16) };
        card.Children.Add(new Viewbox { Width = 190, Height = 120, Child = sample, StretchDirection = StretchDirection.DownOnly });
        var name = Look.Label(title, 10);
        (name.MaxWidth, name.Margin, name.HorizontalAlignment) = (200, new Thickness(0, 7, 0, 6), HorizontalAlignment.Center);
        card.Children.Add(name);
        card.Children.Add(sizes);
        cards.Children.Add(card);
    }

    // The apps offered without asking: those with more to show, then ones on a screen that have something in them.
    internal Task<List<string>> OfferedApps(int most)
    {
        // What to look at is gathered here; the looking is done on the apps' own thread.
        var installed = (Apps.Latest ?? new()).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(a => (Path: Board.StorePrefix + a.Id, a.Name, a.Id)).ToList();
        foreach (var (path, name, _) in installed) Board.Names.TryAdd(path, name);
        var mine = Board.Root.AllTiles.SelectMany(t => t.Apps).Where(Board.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();
        return AppProbe.Aside(() =>
        {
            var extra = installed.Where(a => AppContent.HasExtra(new AppRef(a.Path, a.Name, a.Id, AppProbe.ExeOf(a.Id)))).Select(a => a.Path).ToList();
            var windows = AppProbe.Windows();
            var busy = mine.Where(path =>
            {
                // A widget for an app with no window and no recent item would only be its icon again.
                var app = AppProbe.Resolve(path);
                return windows.Any(w => AppProbe.Owns(app, w)) || (app.AppId is { } id && AppProbe.Recent(id, 1).Count > 0);
            });
            var found = new List<string>();
            var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var path in extra.Concat(busy))
                if (found.Count < most && names.Add(Board.Stem(path))) found.Add(path);
            return found;
        });
    }

    public void AddAppWidget(string path, string? name)
    {
        if (name is not null) Board.Names[path] = name;
        AddWidget("app", 2, 2, new() { ["app"] = path });
    }

    public void AddWidget(string kind, int w, int h, Dictionary<string, string>? options = null, List<Block>? blocks = null)
    {
        var tile = new Tile { Kind = kind, W = w, H = h, Page = Board.Page, Options = new(options ?? new()), Blocks = blocks };
        if (Board.Nearest(tile, (Board.Columns - w) / 2.0, 0) is null) { CloseOverlay(); Notify("No room for that size on this page. Add a page, or shrink something."); return; }
        CloseOverlay();
        Board.Put(tile, (Board.Columns - w) / 2.0, 0);
        Rebuild();
        Changed();
    }

    // ---- app picker ----

    public void ShowApps() => ShowApps(AddApp, "Add an app");

    private void ShowApps(Action<string, string?> pick, string title) => Sheet(() =>
    {
        var all = (Apps.Latest ?? Apps.Installed()).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var search = new TextBox
        {
            FontFamily = Look.Mono, FontSize = 12, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover,
            BorderThickness = new Thickness(0), Padding = new Thickness(10, 7, 10, 7)
        };
        var results = new StackPanel();
        var size = (int)Math.Round(20 * Icons.Scale);
        var round = 0; // a newer search makes an older one stop
        void Fill()
        {
            var mine = ++round;
            results.Children.Clear();
            var found = all.Where(a => a.Name.Contains(search.Text, StringComparison.CurrentCultureIgnoreCase)).Take(search.Text.Length == 0 ? 200 : 60).ToList();
            var pictures = new Dictionary<string, Image>();
            var ready = new Dictionary<string, ImageSource>();
            var next = 0;
            // The rows on screen first, the rest a handful at a time between other work.
            void Rows()
            {
                if (mine != round) return;
                for (var n = 0; n < 12 && next < found.Count; n++, next++)
                {
                    var (name, id) = found[next];
                    var line = new StackPanel { Orientation = Orientation.Horizontal };
                    var picture = new Image { Width = 20, Height = 20, Margin = new Thickness(0, 0, 10, 0), Source = ready.GetValueOrDefault(id) };
                    pictures[id] = picture;
                    line.Children.Add(picture);
                    line.Children.Add(Look.Text(name, 11));
                    var button = Look.Button(line, () => pick(Board.StorePrefix + id, name));
                    (button.BorderThickness, button.HorizontalContentAlignment) = (new Thickness(0), HorizontalAlignment.Left);
                    results.Children.Add(button);
                }
                if (next < found.Count) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, Rows);
            }
            Rows();
            // Icons are read on their own thread, so typing and scrolling never wait for them.
            var mono = Look.Theme.Recolor;
            var loader = new Thread(() =>
            {
                foreach (var (_, id) in found)
                {
                    if (mine != round) return;
                    try
                    {
                        var source = Icons.Get(Board.StorePrefix + id, mono, size, keep: false);
                        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                        {
                            ready[id] = source;
                            if (pictures.TryGetValue(id, out var picture)) picture.Source = source;
                        });
                    }
                    catch (Exception e) { Log.Write($"icon: {e.GetType().Name}"); }
                }
            }) { IsBackground = true };
            loader.SetApartmentState(ApartmentState.STA);
            loader.Start();
        }
        search.TextChanged += (_, _) => Fill();
        search.Loaded += (_, _) => search.Focus();
        Fill();

        var browse = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        browse.Children.Add(Look.Button("Browse for a program or file…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Add to DeskShelf", DereferenceLinks = false };
            if (dialog.ShowDialog(this) == true) pick(dialog.FileName, null);
        }));
        var folder = Look.Button("Add a folder…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Add to DeskShelf" };
            if (dialog.ShowDialog(this) == true) pick(dialog.FolderName, null);
        });
        folder.Margin = new Thickness(8, 0, 0, 0);
        browse.Children.Add(folder);

        var body = new StackPanel { Width = 460 };
        body.Children.Add(search);
        var list = new ScrollViewer { Content = results, Height = Math.Max(120, Math.Min(360, Height - 320)), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 0) };
        list.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = Look.ScrollStyle();
        body.Children.Add(list);
        body.Children.Add(browse);
        var hint = Look.Text("You can also drag a file or folder from Explorer onto the desktop.", 9.5, Look.Dim);
        hint.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(hint);
        return (title, body, null);
    });

    private void AddApp(string path, string? name)
    {
        if (name is not null) Board.Names[path] = name;
        var label = Board.Stem(path);
        CloseOverlay();
        if (Board.Tiles.Any(t => t.Apps.Contains(path, StringComparer.OrdinalIgnoreCase))) { Notify($"{label} is already on the screen."); return; }
        var tile = new Tile { Apps = { path }, Page = Board.Page };
        if (Board.Nearest(tile, Board.Columns / 2.0, 0) is null) { Notify("This page is full. Add a page first."); return; }
        Board.Put(tile, Board.Columns / 2.0, 0);
        Rebuild();
        Changed();
    }

    // ---- themes ----

    public void ShowThemes()
    {
        // One place for themes: the main screen, whichever board asked.
        if (_display is not null && Screens is { } all) { all.Main.ShowThemes(); return; }
        Board.Held ??= Board.Snapshot();
        Sheet(ThemePanel, side: true);
    }

    private (string, FrameworkElement, FrameworkElement?) ThemePanel()
    {
        var theme = Board.Theme;
        var body = new StackPanel { Width = 384 };
        void Section(string text)
        {
            var label = Look.Text(text.ToUpperInvariant(), 9, Look.Dim);
            label.Margin = new Thickness(0, 8, 0, 6);
            body.Children.Add(label);
        }
        Button Chip(string text, bool on, Action run)
        {
            var chip = Look.Button(text, run, on, 11);
            chip.Margin = new Thickness(0, 0, 6, 6);
            return chip;
        }
        WrapPanel Chips()
        {
            var row = new WrapPanel();
            body.Children.Add(row);
            return row;
        }

        var cards = Chips();
        Button Card(UIElement picture, string title, Action run, bool on)
        {
            var content = new StackPanel { Width = 80 };
            content.Children.Add(picture);
            var name = Look.Label(title, 8);
            (name.Margin, name.MaxWidth, name.TextWrapping) = (new Thickness(0, 4, 0, 0), 80, TextWrapping.Wrap);
            content.Children.Add(name);
            var card = Look.Button(content, run, radius: 12);
            (card.Padding, card.Margin) = (new Thickness(4), new Thickness(0, 0, 6, 6));
            card.VerticalContentAlignment = VerticalAlignment.Top;
            if (on) (card.BorderBrush, card.BorderThickness) = (Look.Ink, new Thickness(2));
            cards.Children.Add(card);
            return card;
        }
        foreach (var t in Theme.Presets().Concat(Board.MyThemes))
        {
            var sample = new Grid { Width = 80, Height = 42 };
            sample.Children.Add(new Border { CornerRadius = new CornerRadius(9), Background = new LinearGradientBrush(Theme.Parse(t.Back1), Theme.Parse(t.Back2), 60) });
            var tile = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(7), Background = Look.Solid(Theme.Parse(t.Tile), 0.92) };
            tile.Child = new System.Windows.Shapes.Ellipse { Width = 11, Height = 11, Fill = Look.Solid(Theme.Parse(t.Ink)) };
            sample.Children.Add(tile);
            sample.Children.Add(new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Fill = Look.Solid(Theme.Parse(t.Accent)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 5, 0) });
            Card(sample, t.Name, () => SetTheme(t with { }), t.Name == theme.Name);
        }
        var sign = Look.Label("+", 24);
        sign.Height = 42;
        Card(sign, "New theme", NewTheme, false);
        var more = Look.Label("⤓", 24);
        more.Height = 42;
        Card(more, "Library & AI", () => ShowLibrary("theme"), false);

        var mine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0), Height = 30 };
        body.Children.Add(mine);
        if (!theme.Custom) mine.Children.Add(Look.Text("Built-in. Changing a color makes your own copy.", 9.5, Look.Dim));
        else
        {
            var name = new TextBox { Text = theme.Name, Width = 170, FontFamily = Look.Mono, FontSize = 12, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover, BorderThickness = new Thickness(0), Padding = new Thickness(8, 4, 8, 4), ToolTip = "Theme name" };
            name.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) RenameTheme(name.Text); };
            mine.Children.Add(name);
            var rename = Look.Button("Rename", () => RenameTheme(name.Text));
            var delete = Look.Button("Delete", DeleteTheme);
            rename.Margin = delete.Margin = new Thickness(6, 0, 0, 0);
            mine.Children.Add(rename);
            mine.Children.Add(delete);
            var share = Look.Button("Share", ShareTheme);
            share.Margin = new Thickness(6, 0, 0, 0);
            mine.Children.Add(share);
        }

        Section("Colors");
        var parts = Chips();
        foreach (var (title, key) in new[] { ("Tiles", "Tiles"), ("Icons & text", "Icons & text"), ("Accent", "Accent"), ("Sky top", "Background top"), ("Sky bottom", "Background bottom"), ("Taskbar", "Taskbar") })
            parts.Children.Add(Chip(title, _part == key, () => { _part = key; ShowOverlay(); }));
        var current = _part switch { "Tiles" => theme.Tile, "Accent" => theme.Accent, "Background top" => theme.Back1, "Background bottom" => theme.Back2, "Taskbar" => theme.Bar, _ => theme.Ink };
        var dots = Chips();
        foreach (var hex in new[] { "#000000", "#0B0B0C", "#2B2C30", "#77797D", "#CFCFCB", "#FFFFFF", "#FBF8F1", "#DDB95E", "#9C7A2A", "#D71921", "#7A1F3D", "#5B3A8E", "#111912", "#A7C785", "#2F6B5E" })
        {
            var on = hex.Equals(current, StringComparison.OrdinalIgnoreCase);
            var dot = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 18, 8), Background = Look.Solid(Theme.Parse(hex)), BorderThickness = new Thickness(on ? 3 : 1), BorderBrush = on ? Look.Red : Look.Edge, Cursor = System.Windows.Input.Cursors.Hand };
            dot.MouseLeftButtonUp += (_, _) => Change(t => Recolored(t, _part, hex));
            dots.Children.Add(dot);
        }
        var box = new TextBox { Text = current, Width = 84, FontFamily = Look.Mono, FontSize = 11, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover, BorderThickness = new Thickness(0), Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(0, 0, 0, 8), ToolTip = "Any color as #RRGGBB, then Enter" };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter && System.Text.RegularExpressions.Regex.IsMatch(box.Text, "^#[0-9a-fA-F]{6}$"))
                Change(t => Recolored(t, _part, box.Text));
        };
        dots.Children.Add(box);

        Section("Background");
        var backs = Chips();
        foreach (var pattern in new[] { "Dots", "Glow", "Plain" })
            backs.Children.Add(Chip(pattern, theme.Pattern == pattern, () => Change(t => t with { Pattern = pattern })));
        backs.Children.Add(Chip("My photo…", theme.Pattern == "Photo", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp" };
            if (dialog.ShowDialog(this) == true) Change(t => t with { Pattern = "Photo", Photo = dialog.FileName });
        }));
        Section("Glass");
        var glass = Chips();
        foreach (var (title, value) in new[] { ("Solid", 0.0), ("Frosted", 0.34), ("Glassy", 0.5), ("Clear", 0.68) })
            glass.Children.Add(Chip(title, Math.Abs(theme.Glass - value) < 0.05, () => Change(t => t with { Glass = value })));
        Chips().Children.Add(Chip("Icons in theme color", theme.Recolor, () => Change(t => t with { Recolor = !t.Recolor })));

        Section("Make Windows match");
        var match = Board.Match;
        var toggles = Chips();
        foreach (var (title, on, flip) in new (string, bool, Action)[]
        {
            ("Wallpaper", match.Wallpaper, () => match.Wallpaper = !match.Wallpaper),
            ("Hide desktop icons", match.HideIcons, () => match.HideIcons = !match.HideIcons),
            ("Light/dark", match.Colors, () => match.Colors = !match.Colors),
            ("Taskbar icons", match.TaskbarIcons, () => match.TaskbarIcons = !match.TaskbarIcons),
            ("Color the taskbar", match.TaskbarColor, () => match.TaskbarColor = !match.TaskbarColor),
            ("Start with Windows", match.Startup, () => match.Startup = !match.Startup)
        })
            toggles.Children.Add(Chip((on ? "● " : "○ ") + title, false, () => { flip(); Rebuild(); }));
        toggles.Children.Add(Chip("Restore my old Windows look", false, () => { CloseOverlay(); RestoreRequested?.Invoke(); }));

        // The board is the preview; the taskbar only changes on Keep, so show its color here.
        var footer = new StackPanel { Width = 384, Margin = new Thickness(0, 10, 0, 0) };
        if (match.TaskbarColor)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            for (var i = 0; i < 6; i++) strip.Children.Add(new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(4), Margin = new Thickness(6, 0, 6, 0), Background = Look.Solid(Colors.White, 0.9) });
            var note = Look.Text("Taskbar after Keep (Windows writes in white, so light colors are deepened)", 8.5, Look.Dim);
            note.Margin = new Thickness(0, 0, 0, 4);
            footer.Children.Add(note);
            footer.Children.Add(new Border { Height = 30, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Look.Edge, Background = Look.Solid(theme.BarColor), Child = strip, Margin = new Thickness(0, 0, 0, 10) });
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var keep = Chip("Keep", true, () => Keep());
        var cancel = Chip("Cancel", false, CloseOverlay);
        keep.Padding = cancel.Padding = new Thickness(22, 8, 22, 8);
        actions.Children.Add(keep);
        actions.Children.Add(cancel);
        if (!match.Applied) actions.Children.Add(Chip("Keep + apply to Windows", false, () => Keep(true)));
        footer.Children.Add(actions);
        return ("Themes · preview", body, footer);
    }

    private static Theme Recolored(Theme t, string part, string hex) => part switch
    {
        "Tiles" => t with { Tile = hex },
        "Icons & text" => t with { Ink = hex },
        "Accent" => t with { Accent = hex },
        "Background top" => t with { Back1 = hex },
        "Taskbar" => t with { Taskbar = hex },
        _ => t with { Back2 = hex }
    };

    private string FreeName(string wanted)
    {
        var taken = Theme.Presets().Concat(Board.MyThemes).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = wanted;
        for (var i = 2; taken.Contains(name); i++) name = $"{wanted} {i}";
        return name;
    }

    public void NewTheme()
    {
        var made = Board.Theme with { Custom = true, Name = FreeName("My theme") };
        Board.MyThemes.Add(made);
        SetTheme(made with { });
    }

    /// <summary>Edits the person's own theme; a built-in one is copied first and stays as it was.</summary>
    public void Change(Func<Theme, Theme> edit)
    {
        if (!Board.Theme.Custom) NewTheme();
        var name = Board.Theme.Name;
        var changed = edit(Board.Theme) with { Custom = true, Name = name };
        var at = Board.MyThemes.FindIndex(t => t.Name == name);
        if (at >= 0) Board.MyThemes[at] = changed;
        else Board.MyThemes.Add(changed);
        SetTheme(changed with { });
    }

    public void RenameTheme(string wanted)
    {
        var at = Board.MyThemes.FindIndex(t => t.Name == Board.Theme.Name);
        wanted = wanted.Trim();
        if (at < 0 || wanted.Length == 0 || wanted == Board.Theme.Name) return;
        var renamed = Board.Theme with { Name = FreeName(wanted) };
        Board.MyThemes[at] = renamed;
        SetTheme(renamed with { });
    }

    public void DeleteTheme()
    {
        Board.MyThemes.RemoveAll(t => t.Name == Board.Theme.Name);
        SetTheme(Theme.Presets()[0]);
    }

    public void SetTheme(Theme theme)
    {
        Board.Theme = theme;
        Look.Apply(theme);
        Rebuild();
        Changed();
        // While previewing, Windows stays as it is until Keep.
        if (Board.Held is null && Board.Match.Applied && !Simulating) MatchRequested?.Invoke();
    }
}
