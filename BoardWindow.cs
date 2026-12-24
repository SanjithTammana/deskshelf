using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

using Size_ = System.Windows.Size;

namespace DeskShelf;

/// <summary>
/// One see-through window over the work area, kept at desktop level. Fully transparent pixels let
/// clicks through to the real desktop, so only the tiles themselves are in the way.
/// </summary>
internal sealed partial class BoardWindow : Window
{
    private const double P = Look.Cell + Look.Gap, Pad = 16, BarSpace = 56;
    private static double _padX = Pad, _padY = Pad; // where the grid starts, so both sides match

    private readonly string _file;
    private readonly Canvas _canvas = new();
    private DesktopLevel? _level;
    private Border? _note;
    // Widgets survive redraws, so lists and track names never blink back to empty.
    private readonly Dictionary<Tile, ((int, int, string, Theme) Key, FrameworkElement Element)> _widgets = new();
    private readonly Dictionary<Tile, Border> _views = new();
    private readonly Border _ghost = new() { CornerRadius = new CornerRadius(24), BorderThickness = new Thickness(1.5), Visibility = Visibility.Hidden, IsHitTestVisible = false };
    private readonly DispatcherTimer _dwell = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _leave = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(450) };

    private Border? _panel;
    private Tile? _open, _dwellOn, _disarmed;
    private Point _restingAt;

    // The gesture in progress: a tile being moved or resized, or one app being pulled out.
    private Tile? _tile, _target;
    private string? _app;
    private bool _pulling, _resizing, _moved, _held;
    private Point _from, _origin;
    private FrameworkElement? _carried;

    public Board Board { get; }
    public bool Simulating; // tests replay gestures without launching anything or saving
    public bool Editing { get; private set; }
    public bool Previewing => Board.Held is not null;
    public Tile? Open => _open;
    public Action<PinTarget>? PinRequested;
    public Action? MatchRequested, RestoreRequested;

    public BoardWindow(Board board, string file)
    {
        Board = board;
        _file = file;
        Title = "DeskShelf";
        WindowStyle = WindowStyle.None;
        // An opaque window is drawn by the graphics card; a see-through one this size is not.
        Background = Brushes.Black;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true; // icons land on whole pixels

        Content = _canvas;
        AllowDrop = true;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link | DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddFiles(files, e.GetPosition(_canvas)); };

        _dwell.Tick += (_, _) => { _dwell.Stop(); if (_dwellOn is not null && _tile is null && !Editing) Expand(_dwellOn); };
        _leave.Tick += (_, _) => { _leave.Stop(); Collapse(); };
        // Press and hold, as on a phone, to start editing.
        _hold.Tick += (_, _) => { _hold.Stop(); if (!_moved) { _held = true; SetEditing(true); } };
        MouseMove += (_, e) => Move(e.GetPosition(_canvas));
        MouseLeftButtonUp += (_, e) => Release(e.GetPosition(_canvas));
        LostMouseCapture += (_, _) => { if (_tile is not null && !Simulating && Mouse.LeftButton != MouseButtonState.Pressed) Release(_from); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Back(); };
        // Empty space: hold to edit, click to step back, right-click for the menu.
        _canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource != _canvas) return;
            if (Board.Held is not null) return; // a theme preview ends with Keep or Cancel, not a stray click
            if (Editing || _overlay is not null) Back();
            else { (_moved, _held) = (false, false); _hold.Stop(); _hold.Start(); }
        };
        _canvas.MouseLeftButtonUp += (_, _) => _hold.Stop();
        _canvas.MouseRightButtonUp += (_, e) => { if (e.OriginalSource == _canvas) DesktopMenu().IsOpen = true; };

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var square = 1; // no rounded window corners: this is the desktop
            DwmSetWindowAttribute(handle, 33, ref square, sizeof(int));
            var level = _level = new DesktopLevel(handle);
            level.Start(Dispatcher);
        };

        Arrange(SystemParameters.WorkArea);
    }

    /// <summary>Fits the board to the work area. A tile the screen has no room for moves in, and goes back when there is.</summary>
    public void Arrange(Rect work)
    {
        (Left, Top, Width, Height) = (work.Left, work.Top, work.Width, work.Height);
        Board.Columns = (int)((work.Width - Pad * 2 + Look.Gap) / P);
        Board.Rows = (int)((work.Height - Pad * 2 - BarSpace + Look.Gap) / P);
        (_padX, _padY) = (Math.Round((work.Width - (Board.Columns * P - Look.Gap)) / 2), Math.Round((work.Height - (Board.Rows * P - Look.Gap)) / 2));
        foreach (var t in Board.Tiles.Where(t => t.Home is { Length: 2 })) (t.X, t.Y, t.Home) = (t.Home![0], t.Home[1], null);
        foreach (var t in Board.Tiles.Where(t => !Board.Free(t, t.X, t.Y, t.W, t.H)).ToList())
            if (Board.Nearest(t, t.X, t.Y) is var (x, y)) (t.Home, t.X, t.Y) = (new[] { t.X, t.Y }, x, y);
        Rebuild();
    }

    public Panel Surface => _canvas;
    public static Point Centre(Tile t) => new(_padX + t.X * P + Size(t.W) / 2, _padY + t.Y * P + Size(t.H) / 2);
    private static double Size(int cells) => cells * Look.Cell + (cells - 1) * Look.Gap;

    // Escape or a click on empty space steps out one level.
    private void Back()
    {
        if (_overlay is not null) CloseOverlay();
        else SetEditing(false);
    }

    public void SetEditing(bool on)
    {
        if (Editing == on) return;
        Editing = on;
        Rebuild();
        if (on && !Simulating) Activate();
    }

    public void Rebuild()
    {
        Collapse();
        _canvas.Children.Clear();
        _views.Clear();
        Look.Scene(Board);
        var screen = new Size_(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        _canvas.Background = new ImageBrush(Look.Backdrop) { Viewbox = new Rect(Left / screen.Width, Top / screen.Height, Width / screen.Width, Height / screen.Height) };
        if (Editing) _canvas.Children.Add(new System.Windows.Shapes.Rectangle { Width = Width, Height = Height, Fill = Look.Solid(Colors.Black, 0.35), IsHitTestVisible = false });
        _ghost.BorderBrush = Look.Dim;
        _canvas.Children.Add(_ghost);
        foreach (var t in Board.Tiles) Add(t);
        if (Editing && Board.Held is null) AddToolbar();
        ShowOverlay();
        if (_note is not null) _canvas.Children.Add(_note);
    }

    private void Changed()
    {
        if (!Simulating) Board.Save(_file);
    }

    private void Frost(Border panel, double x, double y, double w, double h)
    {
        var brush = Look.Glass();
        Look.Aim(brush, Left + x, Top + y, w, h);
        panel.Background = brush;
        panel.BorderBrush = Sheen();
    }

    // A brighter top edge is what makes a flat panel read as glass.
    private static Brush Sheen() => new LinearGradientBrush(
        Color.FromArgb(0x70, Look.InkColor.R, Look.InkColor.G, Look.InkColor.B),
        Color.FromArgb(0x14, Look.InkColor.R, Look.InkColor.G, Look.InkColor.B), 90);

    private void Add(Tile t)
    {
        var view = Look.Panel();
        view.RenderTransformOrigin = new Point(0.5, 0.5);
        view.RenderTransform = new TransformGroup { Children = { new ScaleTransform(), new RotateTransform() } };
        view.MouseLeftButtonDown += (_, e) =>
        {
            var at = e.GetPosition(_canvas);
            var grip = e.OriginalSource is FrameworkElement { Tag: "grip" };
            Press(t, at, AppUnder(e.OriginalSource), grip);
            if (!Editing && !grip) Dip(view, true);
            CaptureMouse();
            e.Handled = true;
        };
        view.MouseEnter += (_, e) => Rest(t, e.GetPosition(_canvas));
        view.MouseMove += (_, e) => Rest(t, e.GetPosition(_canvas));
        view.MouseLeave += (_, _) => Away(t);
        view.MouseRightButtonUp += (_, e) => { Menu(t, AppUnder(e.OriginalSource)); e.Handled = true; };
        _views[t] = view;
        _canvas.Children.Add(view);
        Fill(t);
        Place(t, false);
        if (Editing) Jiggle(view, Size(t.W));
    }

    // The tile gives a little under the finger, so a click is felt at once.
    private static void Dip(Border view, bool down)
    {
        var scale = (ScaleTransform)((TransformGroup)view.RenderTransform).Children[0];
        foreach (var property in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
        {
            var from = (double)scale.GetValue(property);
            var to = down ? 0.95 : 1;
            scale.BeginAnimation(property, null);
            scale.SetValue(property, to);
            scale.BeginAnimation(property, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(70)) { FillBehavior = FillBehavior.Stop });
        }
    }

    private FrameworkElement Widget(Tile t)
    {
        var key = (t.W, t.H, t.Kind + string.Join(";", t.Options.Select(o => o.Key + "=" + o.Value)), Look.Theme);
        if (_widgets.TryGetValue(t, out var kept) && kept.Key == key)
        {
            (kept.Element.Parent as Panel)?.Children.Remove(kept.Element);
            return kept.Element;
        }
        var made = Widgets.Build(t, Changed);
        _widgets[t] = (key, made);
        return made;
    }

    private static void Jiggle(Border view, double width)
    {
        // Draw the tile once and wobble the picture of it.
        view.CacheMode = new BitmapCache(Icons.Scale) { SnapsToDevicePixels = true };
        var turn = (RotateTransform)((TransformGroup)view.RenderTransform).Children[1];
        var angle = 70 / width;
        var wobble = new DoubleAnimation(-angle, angle, TimeSpan.FromMilliseconds(140))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(Random.Shared.Next(140))
        };
        Timeline.SetDesiredFrameRate(wobble, 30);
        turn.BeginAnimation(RotateTransform.AngleProperty, wobble);
    }

    private static string? AppUnder(object source)
    {
        for (var d = source as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
            if (d is Border { Tag: string s } && s != "grip") return s;
        return null;
    }

    private static List<string> Present(Tile t) => t.Apps.Where(Board.Exists).ToList();

    private void Fill(Tile t)
    {
        if (!_views.TryGetValue(t, out var view)) return;
        var grid = new Grid();
        var apps = Present(t);
        var mono = Look.Theme.Recolor;
        if (t.Kind != "apps")
        {
            var widget = Widget(t);
            widget.IsHitTestVisible = !Editing;
            grid.Children.Add(widget);
        }
        else if (t.W == 1 && t.H == 1 && apps.Count > 1)
        {
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
            stack.Children.Add(Look.Mini(apps, mono, 24));
            var label = Look.Label(t.Name);
            label.Margin = new Thickness(0, 3, 0, 0);
            stack.Children.Add(label);
            grid.Children.Add(stack);
        }
        else if (apps.Count == 0 && t.Apps.Count > 0)
        {
            // Its shortcut or app is gone. Say so, rather than leave an empty box.
            var lost = Look.Label(Board.Stem(t.Apps[0]) + " is missing", 8);
            (lost.Opacity, lost.TextWrapping, lost.VerticalAlignment) = (0.55, TextWrapping.Wrap, VerticalAlignment.Center);
            grid.Children.Add(lost);
        }
        else
        {
            var cells = new System.Windows.Controls.Primitives.UniformGrid { Rows = t.H, Columns = t.W, Margin = new Thickness(5) };
            var slots = t.W * t.H;
            var over = apps.Count > slots;
            foreach (var a in apps.Take(over ? slots - 1 : slots)) cells.Children.Add(Look.App(a, mono));
            if (over) cells.Children.Add(Look.Mini(apps.Skip(slots - 1), mono, 18));
            grid.Children.Add(cells);
        }

        if (t.Name == Board.NewGroup)
            grid.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Look.Red, Margin = new Thickness(0, 10, 10, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top });

        if (Editing)
        {
            var remove = Look.Button("−", () => { Board.Tiles.Remove(t); Rebuild(); Changed(); }, filled: true, radius: 11);
            (remove.Width, remove.Height, remove.Padding) = (22, 22, new Thickness(0, 0, 0, 2));
            (remove.HorizontalAlignment, remove.VerticalAlignment, remove.Margin) = (HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(-7, -7, 0, 0));
            grid.Children.Add(remove);
        }

        if (apps.Count > 1 || t.Kind != "apps" || Editing)
        {
            var grip = new Border
            {
                Tag = "grip", Width = 18, Height = 18, Margin = new Thickness(0, 0, 4, 4), Background = Brushes.Transparent,
                BorderBrush = Editing ? Look.Ink : Look.Dim, BorderThickness = new Thickness(0, 0, 2, 2), CornerRadius = new CornerRadius(0, 0, 12, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Cursor = Cursors.SizeNWSE, Opacity = Editing ? 1 : 0
            };
            if (!Editing)
            {
                view.MouseEnter += (_, _) => grip.Opacity = 1;
                view.MouseLeave += (_, _) => grip.Opacity = 0;
            }
            grid.Children.Add(grip);
        }
        view.Child = grid;
    }

    private void Place(Tile t, bool glide)
    {
        var view = _views[t];
        view.Width = Size(t.W);
        view.Height = Size(t.H);
        var (x, y) = (_padX + t.X * P, _padY + t.Y * P);
        Frost(view, x, y, view.Width, view.Height);
        Slide(view, Canvas.LeftProperty, x, glide);
        Slide(view, Canvas.TopProperty, y, glide);
    }

    private static void Slide(UIElement element, DependencyProperty property, double to, bool glide)
    {
        var from = (double)element.GetValue(property);
        element.BeginAnimation(property, null);
        element.SetValue(property, to);
        if (glide && !double.IsNaN(from))
            element.BeginAnimation(property, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase(), FillBehavior = FillBehavior.Stop });
    }

    // ---- hover: open only when the pointer comes to rest, never while a button is down ----

    public void Rest(Tile t, Point at)
    {
        _leave.Stop();
        if (Editing || _tile is not null || t == _disarmed || t.Kind != "apps") return;
        var hidden = Present(t).Count > t.W * t.H;
        if (!hidden) { if (_open is not null && _open != t) Collapse(); return; }
        if (_open == t) return;
        if (_dwellOn == t && _dwell.IsEnabled && (at - _restingAt).Length < 4) return;
        (_dwellOn, _restingAt) = (t, at);
        _dwell.Stop();
        _dwell.Start();
    }

    private void Away(Tile t)
    {
        if (t == _disarmed) _disarmed = null;
        if (_dwellOn == t) _dwell.Stop();
        if (_open is not null) { _leave.Stop(); _leave.Start(); }
    }

    public void Expand(Tile t)
    {
        Collapse();
        var apps = Present(t);
        if (apps.Count == 0) return;
        var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(apps.Count)), 2, 4);

        var name = new TextBox
        {
            Text = t.Name, FontFamily = Look.Mono, FontSize = 11, Foreground = Look.Ink, CaretBrush = Look.Ink,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), TextAlignment = TextAlignment.Center,
            CharacterCasing = CharacterCasing.Upper, Margin = new Thickness(0, 2, 0, 6)
        };
        name.LostKeyboardFocus += (_, _) => { if (name.Text != t.Name.ToUpperInvariant()) { t.Name = name.Text; Fill(t); Changed(); } };
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) Collapse(); };
        _naming = name;

        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = columns, Width = columns * 92 };
        foreach (var a in apps)
        {
            var cell = Look.App(a, Look.Theme.Recolor);
            cell.Height = 86;
            cell.MouseLeftButtonDown += (_, e) => { Pull(t, a, e.GetPosition(_canvas)); CaptureMouse(); e.Handled = true; };
            cell.MouseRightButtonUp += (_, e) => { Menu(t, a); e.Handled = true; };
            grid.Children.Add(cell);
        }
        var stack = new StackPanel();
        stack.Children.Add(name);
        stack.Children.Add(grid);

        var panel = Look.Panel();
        panel.Padding = new Thickness(10);
        panel.Child = stack;
        panel.MouseEnter += (_, _) => _leave.Stop();
        panel.MouseLeave += (_, _) => { if (_tile is null && !name.IsKeyboardFocused && panel.ContextMenu?.IsOpen != true) { _leave.Stop(); _leave.Start(); } };
        panel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

        var centre = Centre(t);
        var (w, h) = (panel.DesiredSize.Width, panel.DesiredSize.Height);
        // Beside the tile, never over it: the tile stays there to be grabbed and moved.
        var (tw, th) = (Size(t.W), Size(t.H));
        var (tx, ty) = (_padX + t.X * P, _padY + t.Y * P);
        const double gap = 6;
        var across = Math.Clamp(centre.X - w / 2, 8, Math.Max(8, Width - w - 8));
        var down = Math.Clamp(centre.Y - h / 2, 8, Math.Max(8, Height - h - 8));
        var (left, top) = ty + th + gap + h <= Height - 4 ? (across, ty + th + gap)
            : ty - gap - h >= 4 ? (across, ty - gap - h)
            : tx + tw + gap + w <= Width - 4 ? (tx + tw + gap, down)
            : (Math.Max(4, tx - gap - w), down);
        Canvas.SetLeft(panel, left);
        Canvas.SetTop(panel, top);
        System.Windows.Controls.Panel.SetZIndex(panel, 50);
        Frost(panel, left, top, w, h);

        var scale = new ScaleTransform(1, 1, centre.X - left, centre.Y - top);
        panel.RenderTransform = scale;
        var grow = new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(130)) { EasingFunction = new BackEase { Amplitude = 0.3 }, FillBehavior = FillBehavior.Stop };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        _canvas.Children.Add(panel);
        (_panel, _open) = (panel, t);
    }

    public void Collapse()
    {
        _dwell.Stop();
        _leave.Stop();
        if (_panel is not null) _canvas.Children.Remove(_panel);
        (_panel, _open) = (null, null);
    }

    // ---- gestures ----

    public void Press(Tile t, Point at, string? app, bool grip = false)
    {
        if (_open != t || grip) Collapse();
        _dwell.Stop();
        (_tile, _app, _from, _resizing, _pulling, _moved, _held, _target) = (t, app, at, grip, false, false, false, null);
        _origin = new Point(_padX + t.X * P, _padY + t.Y * P);
        if (!Editing && !grip) { _hold.Stop(); _hold.Start(); }
    }

    public void Pull(Tile t, string app, Point at)
    {
        _dwell.Stop();
        (_tile, _app, _from, _resizing, _pulling, _moved, _held, _target) = (t, app, at, false, true, false, false, null);
    }

    public void Move(Point at)
    {
        if (_tile is null) return;
        if (!_moved && (at - _from).Length < 8) return; // a shaky click is still a click
        if (!_moved) { _moved = true; _hold.Stop(); Collapse(); }

        if (_resizing)
        {
            var w = Math.Clamp((int)Math.Round((at.X - _origin.X + Look.Gap) / P), 1, 6);
            var h = Math.Clamp((int)Math.Round((at.Y - _origin.Y + Look.Gap) / P), 1, 5);
            if (Widgets.Find(_tile.Kind) is { } kind) (w, h) = kind.Sizes.OrderBy(s => Math.Abs(s.W - w) + Math.Abs(s.H - h)).First();
            if (w != _tile.W || h != _tile.H) Resize(_tile, w, h);
            return;
        }

        if (_pulling)
        {
            if (_carried is null)
            {
                _carried = Look.Icon(_app!, Look.Theme.Recolor, 52);
                _carried.IsHitTestVisible = false;
                System.Windows.Controls.Panel.SetZIndex(_carried, 60);
                _canvas.Children.Add(_carried);
            }
            Canvas.SetLeft(_carried, at.X - 26);
            Canvas.SetTop(_carried, at.Y - 26);
            return;
        }

        var view = _views[_tile];
        System.Windows.Controls.Panel.SetZIndex(view, 40);
        var (x, y) = (_origin.X + at.X - _from.X, _origin.Y + at.Y - _from.Y);
        view.BeginAnimation(Canvas.LeftProperty, null);
        view.BeginAnimation(Canvas.TopProperty, null);
        Canvas.SetLeft(view, x);
        Canvas.SetTop(view, y);
        Look.Aim(view.Background, Left + x, Top + y, view.Width, view.Height);

        var target = _tile.Kind == "apps" ? TargetAt(_tile, at) : null;
        if (target != _target)
        {
            if (_target is not null) Highlight(_target, false);
            if (target is not null) Highlight(target, true);
            _target = target;
        }

        var land = target is null ? Board.Nearest(_tile, (x - _padX) / P, (y - _padY) / P) : null;
        _ghost.Visibility = land is null ? Visibility.Hidden : Visibility.Visible;
        if (land is var (gx, gy))
        {
            (_ghost.Width, _ghost.Height) = (Size(_tile.W), Size(_tile.H));
            Canvas.SetLeft(_ghost, _padX + gx * P);
            Canvas.SetTop(_ghost, _padY + gy * P);
        }
    }

    private bool Resize(Tile t, int w, int h)
    {
        if (!Board.Free(t, t.X, t.Y, w, h)) return false;
        (t.W, t.H) = (w, h);
        Fill(t);
        Place(t, false);
        return true;
    }

    private ContextMenu NewMenu()
    {
        var menu = new ContextMenu();
        var style = Look.MenuStyle();
        menu.Resources = style;
        menu.Style = (Style)style[typeof(ContextMenu)];
        return menu;
    }

    private ContextMenu DesktopMenu()
    {
        var menu = NewMenu();
        foreach (var (text, run) in new (string, Action)[]
        {
            ("Add widget…", ShowGallery), ("Add app…", ShowApps), ("Themes…", ShowThemes), (Editing ? "Done editing" : "Edit layout", () => SetEditing(!Editing)),
            ("Close DeskShelf (old desktop)", () => Application.Current.Shutdown())
        })
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        return menu;
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public void Release(Point at)
    {
        _hold.Stop();
        if (_tile is null) return;
        var (t, app, moved, pulling, resizing, target) = (_tile, _app, _moved, _pulling, _resizing, _target);
        _tile = null;
        if (_views.TryGetValue(t, out var pressed)) Dip(pressed, false);
        _ghost.Visibility = Visibility.Hidden;
        if (_carried is not null) { _canvas.Children.Remove(_carried); _carried = null; }
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (!moved)
        {
            if (resizing || _held || Editing) return;
            var apps = Present(t);
            if (app is not null) Launch(app);
            else if (t.Kind == "apps" && apps.Count == 1) Launch(apps[0]);
            else if (apps.Count > 1 && _open != t) Expand(t);
            return;
        }

        if (resizing) { _disarmed = t; Changed(); return; }

        var column = (at.X - _padX) / P - 0.5;
        var row = (at.Y - _padY) / P - 0.5;
        if (pulling)
        {
            var into = TargetAt(t, at);
            var onItself = Math.Abs(at.X - Centre(t).X) <= Size(t.W) / 2 && Math.Abs(at.Y - Centre(t).Y) <= Size(t.H) / 2;
            if (onItself) return;
            Board.Take(t, app!);
            if (into is not null) Board.Merge(new Tile { Apps = { app! } }, into);
            else Board.Put(new Tile { Apps = { app! } }, column, row);
            Rebuild();
        }
        else if (target is not null)
        {
            Board.Merge(t, target);
            Rebuild();
            _disarmed = target;
        }
        else
        {
            var view = _views[t];
            if (Board.Nearest(t, (Canvas.GetLeft(view) - _padX) / P, (Canvas.GetTop(view) - _padY) / P) is var (x, y)) (t.X, t.Y, t.Home) = (x, y, null);
            System.Windows.Controls.Panel.SetZIndex(view, 0);
            Place(t, true);
            // The pointer is still over the tile it just dropped: that is not a request to open it.
            _disarmed = t;
        }
        Changed();
    }

    private Tile? TargetAt(Tile moving, Point at) => Board.Tiles.FirstOrDefault(o =>
        o != moving && o.Kind == "apps" &&
        Math.Abs(at.X - Centre(o).X) < Size(o.W) / 2 - 16 && Math.Abs(at.Y - Centre(o).Y) < Size(o.H) / 2 - 16);

    private void Highlight(Tile t, bool on)
    {
        if (!_views.TryGetValue(t, out var view)) return;
        view.BorderBrush = on ? Look.Strong : Sheen();
        var scale = (ScaleTransform)((TransformGroup)view.RenderTransform).Children[0];
        scale.ScaleX = scale.ScaleY = on ? 1.1 : 1;
    }

    private string? _launched;
    private long _launchedAt;
    private TextBox? _naming; // the open group's name box

    private void Launch(string app, bool asAdmin = false)
    {
        if (Simulating) return;
        // A double click, from habit, must not open two copies.
        if (app == _launched && Environment.TickCount64 - _launchedAt < 1000 && !asAdmin) return;
        (_launched, _launchedAt) = (app, Environment.TickCount64);
        _level?.Lower();
        // Windows can take a while to start something; wait for it somewhere else.
        var starter = new Thread(() =>
        {
            try { Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, Verb = asAdmin ? "runas" : "" }); }
            catch (Exception e)
            {
                var code = (e as System.ComponentModel.Win32Exception)?.NativeErrorCode;
                Log.Write($"launch failed: {Board.Stem(app)}: {e.GetType().Name} {code}");
                if (code != 1223) Dispatcher.BeginInvoke(() => Notify($"Could not open {Board.Stem(app)}.")); // 1223: cancelled at the admin prompt
            }
        }) { IsBackground = true };
        starter.SetApartmentState(ApartmentState.STA);
        starter.Start();
    }

    public void Notify(string text)
    {
        var message = Look.Label(text, 11);
        (message.MaxWidth, message.TextWrapping) = (420, TextWrapping.Wrap);
        var note = Look.Panel(18);
        note.Padding = new Thickness(18, 12, 18, 12);
        note.Child = message;
        note.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(note, (Width - note.DesiredSize.Width) / 2);
        Canvas.SetTop(note, 24);
        System.Windows.Controls.Panel.SetZIndex(note, 90);
        if (_note is not null) _canvas.Children.Remove(_note);
        _note = note;
        _canvas.Children.Add(note);
        var gone = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        gone.Tick += (_, _) => { gone.Stop(); _canvas.Children.Remove(note); if (_note == note) _note = null; };
        gone.Start();
    }

    // ---- right-click menu ----

    public ContextMenu BuildMenu(Tile t, string? app)
    {
        var menu = NewMenu();

        ItemsControl into = menu;
        MenuItem Item(string text, Action? run = null, bool check = false)
        {
            var item = new MenuItem { Header = text, IsChecked = check };
            if (run is not null) item.Click += (_, _) => run();
            into.Items.Add(item);
            return item;
        }
        void Line() { if (into.Items.Count > 0) into.Items.Add(new Separator()); }

        if (t.Kind == "apps")
        {
            var one = app ?? (t.Apps.Count == 1 ? t.Apps[0] : null);
            if (one is not null)
            {
                var name = Board.Stem(one);
                Item($"Open {name}", () => Launch(one));
                if (!Board.IsStore(one))
                {
                    Item("Run as administrator", () => Launch(one, true));
                    Item("Open file location", () => Reveal(one));
                }
                Item($"Pin {name} to taskbar", () => PinRequested?.Invoke(PinTarget.App(one)));
                if (t.Apps.Count > 1) Item("Move out of group", () => { Board.Take(t, one); Board.Put(new Tile { Apps = { one } }, t.X, t.Y + t.H); Rebuild(); Changed(); });
                Item("Remove from screen", () => { Board.Take(t, one); Rebuild(); Changed(); });
            }
            if (t.Apps.Count > 1)
            {
                Line();
                Item("Pin group to taskbar", () => PinRequested?.Invoke(PinTarget.Group(t)));
                Item("Open all", () => { foreach (var a in Present(t)) Launch(a); });
                Item("Rename group", () =>
                {
                    Expand(t);
                    Activate();
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { _naming?.Focus(); _naming?.SelectAll(); });
                });
                Item("Ungroup", () =>
                {
                    Board.Tiles.Remove(t);
                    foreach (var a in t.Apps) Board.Put(new Tile { Apps = { a } }, t.X, t.Y);
                    Rebuild();
                    Changed();
                });
            }
        }
        else if (Widgets.Find(t.Kind) is { } kind)
        {
            var sizes = Item("Size");
            into = sizes;
            foreach (var (w, h) in kind.Sizes)
                Item($"{w} × {h}", () => { if (!Resize(t, w, h)) Notify("Not enough room there. Move the widget first."); else Changed(); }, t.W == w && t.H == h);
            into = menu;
            if (t.Kind == "clock")
            {
                void Choice(string title, string key, string fallback, params string[] values)
                {
                    into = menu;
                    var parent = Item(title);
                    into = parent;
                    foreach (var v in values)
                        Item(v, () => { t.Options[key] = v; Fill(t); Changed(); }, Widgets.Option(t, key, fallback) == v);
                    into = menu;
                }
                Choice("Face", "face", t.W == 1 && t.H == 1 ? "Analog" : "Dots", "Dots", "Digital", "Analog");
                Choice("Hours", "hours", "24", "12", "24");
            }
            Item("Remove widget", () => { Board.Tiles.Remove(t); Rebuild(); Changed(); });
        }

        Line();
        Item("Add widget…", ShowGallery);
        Item("Add app…", ShowApps);
        Item("Themes…", ShowThemes);
        Item("Edit screen", () => SetEditing(!Editing), Editing);
        Item("Close DeskShelf", () => Application.Current.Shutdown());
        return menu;
    }

    private void Menu(Tile t, string? app)
    {
        var menu = BuildMenu(t, app);
        if (_panel is not null) _panel.ContextMenu = menu;
        menu.Closed += (_, _) => { if (_panel is { IsMouseOver: false }) { _leave.Stop(); _leave.Start(); } };
        menu.IsOpen = true;
    }

    private static void Reveal(string app)
    {
        try
        {
            var target = app;
            if (app.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                string resolved = shell.CreateShortcut(app).TargetPath;
                if (File.Exists(resolved) || Directory.Exists(resolved)) target = resolved;
            }
            Process.Start("explorer.exe", $"/select,\"{target}\"");
        }
        catch (Exception e) { Log.Write($"reveal failed: {e.GetType().Name}"); }
    }
}
