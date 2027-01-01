using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>
/// One see-through window over the work area, kept at desktop level. Fully transparent pixels let
/// clicks through to the real desktop, so only the tiles themselves are in the way.
/// </summary>
internal sealed partial class BoardWindow : Window
{
    private const double P = Look.Cell + Look.Gap, Pad = 16, BarSpace = 56;
    private double _padX = Pad, _padY = Pad; // where the grid starts, so both sides match; each screen has its own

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
    public string LayoutFile => _file;
    public ScreenManager? Screens;
    public event Action? Rebuilt, Saved;

    private Display? _display; // null on the main screen
    private Point _place;      // where this window sits on its monitor
    private System.Windows.Size _monitor = new(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    public bool Simulating { get; set; } // tests replay gestures without launching anything or saving
    public bool Editing { get; private set; }
    public bool Previewing => Board.Root.Held is not null;
    public Tile? Open => _open;
    public Action<PinTarget>? PinRequested;
    public Action? MatchRequested, RestoreRequested, OpenControlRequested;
    public void Lower() => _level?.Lower();

    public BoardWindow(Board board, string file, Display? display = null)
    {
        _display = display;
        Board = board;
        _file = file;
        Title = "DeskSpace";
        WindowStyle = WindowStyle.None;
        // An opaque window is drawn by the graphics card; a see-through one this size is not.
        Background = Brushes.Black;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true; // icons land on whole pixels

        Content = _canvas;
        AllowDrop = true;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && !e.Data.GetDataPresent(Widgets.OwnDrag) ? DragDropEffects.Link | DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (!e.Data.GetDataPresent(Widgets.OwnDrag) && e.Data.GetData(DataFormats.FileDrop) is string[] files) AddFiles(files, e.GetPosition(_canvas)); };

        _dwell.Tick += (_, _) => { _dwell.Stop(); if (_dwellOn is not null && _tile is null && !Editing) Expand(_dwellOn); };
        _leave.Tick += (_, _) => { _leave.Stop(); if (!StillInUse()) Collapse(); };
        // Press and hold, as on a phone, to start editing.
        _hold.Tick += (_, _) => { _hold.Stop(); if (!_moved) { _held = true; SetEditing(true); } };
        MouseMove += (_, e) =>
        {
            // The button came up where this window was not told (over a menu opened mid-drag): let go,
            // or the tile would follow the pointer around.
            if (_tile is not null && !Simulating && e.StylusDevice is null && e.LeftButton != MouseButtonState.Pressed) { Abandon(); Rebuild(); Changed(); return; }
            Move(e.GetPosition(_canvas));
        };
        MouseLeftButtonUp += (_, e) => Release(e.GetPosition(_canvas));
        LostMouseCapture += (_, _) => { if (_tile is not null && !Simulating && Mouse.LeftButton != MouseButtonState.Pressed) Release(_from); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Back();
            else if (e.Key is Key.Left or Key.Right && Keyboard.Modifiers == ModifierKeys.Control && _overlay is null) GoTo(Board.Page + (e.Key == Key.Left ? -1 : 1));
        };
        WatchPageGestures();
        WatchSearchKeys();
        Closed += (_, _) => _level?.Stop();
        // Empty space: hold to edit, click to step back, right-click for the menu.
        _canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource != _canvas) return;
            if (Previewing) return; // a theme preview ends with Keep or Cancel, not a stray click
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

        if (display is null) WatchTimers(); // one watch, on the main screen, for every screen's timers
        if (display is not null) MoveTo(display);
        else if (DeskShelf.Display.Connected().FirstOrDefault(d => d.Primary) is { } primary) Follow(primary);
        else Reflow(SystemParameters.WorkArea);
    }

    private void WatchTimers()
    {
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => RingTimers(Widgets.FocusNow());
        clock.Start();
        Closed += (_, _) => clock.Stop();
    }

    internal void RingTimers(DateTimeOffset now)
    {
        var rang = false;
        foreach (var t in Board.AllTiles.SelectMany(WidgetStack.Cards).Where(t => t.Kind == "timer").ToList())
            rang |= Widgets.FocusElapse(t, now);
        if (rang) Changed();
    }

    private Display? _main; // the monitor the main screen's board was last laid on

    /// <summary>Lays the main screen's board on the main monitor. False when it is already there.</summary>
    /// <remarks>Measured from the monitor: Windows' own work area is read with the scale in force at sign-in,
    /// which is wrong once a monitor with another scale has become the main one.</remarks>
    public bool Follow(Display primary)
    {
        var (work, scale) = (primary.Work, primary.Scale);
        if (_main == primary && _canvas.Children.Count > 0 && Covers(work)) return false;
        _main = primary;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        // Twice: the first move may change the window's scale, which changes its size under it.
        for (var i = 0; i < 2; i++) SetWindowPos(handle, IntPtr.Zero, (int)work.X, (int)work.Y, (int)work.Width, (int)work.Height, 0x4 | 0x10);
        Reflow(new Rect(work.X / scale, work.Y / scale, work.Width / scale, work.Height / scale));
        return true;
    }

    /// <summary>Puts this window over another monitor's work area. Placed in pixels, because monitors may be
    /// scaled differently from one another.</summary>
    public void MoveTo(Display display)
    {
        // Windows moves windows about by itself (sleep, a cable, a new scale), so look where this one is.
        var same = _display == display && Width > 0 && _canvas.Children.Count > 0 && Covers(display.Work);
        _display = display;
        if (same) return;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var work = display.Work;
        // Twice: the first move may change the window's scale, which changes its size under it.
        for (var i = 0; i < 2; i++) SetWindowPos(handle, IntPtr.Zero, (int)work.X, (int)work.Y, (int)work.Width, (int)work.Height, 0x4 | 0x10);
        Reflow(new Rect(0, 0, work.Width / display.Scale, work.Height / display.Scale));
    }

    private bool Covers(Rect work) => GetWindowRect(new WindowInteropHelper(this).Handle, out var at)
        && at.Left == (int)work.X && at.Top == (int)work.Y && at.Right - at.Left == (int)work.Width && at.Bottom - at.Top == (int)work.Height;

    /// <summary>Takes this board off the screen for good: widgets stop, and the window closes.</summary>
    public void Retire()
    {
        Collapse();
        Abandon();
        _search?.Dismiss();
        EndPairing();
        _canvas.Children.Clear();
        _views.Clear();
        _widgets.Clear();
        Close();
    }

    /// <summary>Fits the board to the work area. A tile the screen has no room for moves in, and goes back when there is.</summary>
    public void Reflow(Rect work)
    {
        if (_display is { } d)
        {
            (Width, Height) = (work.Width, work.Height);
            _place = new Point((d.Work.X - d.Bounds.X) / d.Scale, (d.Work.Y - d.Bounds.Y) / d.Scale);
            _monitor = new System.Windows.Size(d.Bounds.Width / d.Scale, d.Bounds.Height / d.Scale);
        }
        else
        {
            (Left, Top, Width, Height) = (work.Left, work.Top, work.Width, work.Height);
            _place = work.Location;
            _monitor = _main is { } m ? new System.Windows.Size(m.Bounds.Width / m.Scale, m.Bounds.Height / m.Scale)
                : new System.Windows.Size(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }
        Board.Columns = (int)((work.Width - Pad * 2 + Look.Gap) / P);
        Board.Rows = (int)((work.Height - Pad * 2 - BarSpace + Look.Gap) / P);
        (_padX, _padY) = (Math.Round((work.Width - (Board.Columns * P - Look.Gap)) / 2), Math.Round((work.Height - (Board.Rows * P - Look.Gap)) / 2));
        foreach (var t in Board.Tiles.Where(t => t.Home is { Length: >= 2 }))
        {
            var was = t.Home!;
            (t.X, t.Y, t.Home) = (was[0], was[1], null);
            if (was.Length > 2) t.Page = Math.Clamp(was[2], 0, Board.MostPages - 1);
            if (was.Length > 4) (t.W, t.H) = (Math.Clamp(was[3], 1, 6), Math.Clamp(was[4], 1, 5));
        }
        foreach (var t in Board.Tiles.Where(t => !Board.Free(t, t.X, t.Y, t.W, t.H)).ToList())
        {
            var home = new[] { t.X, t.Y, t.Page, t.W, t.H };
            if (Board.Settle(t, t.X, t.Y)) t.Home = home;
        }
        Redraw();
    }

    /// <summary>A redraw the person did not ask for (a screen changed, an app arrived): what they were typing
    /// in an open panel stays.</summary>
    public void Redraw()
    {
        var before = _overlay is null ? new List<TextBox>() : Boxes(_overlay).ToList();
        var typed = before.Select(b => (b.Text, Focused: b.IsKeyboardFocused)).ToList();
        Rebuild();
        if (_overlay is null || typed.Count == 0) return;
        var after = Boxes(_overlay).ToList();
        if (after.Count != typed.Count) return;
        foreach (var (box, was) in after.Zip(typed))
        {
            if (box.Text != was.Text) (box.Text, box.CaretIndex) = (was.Text, was.Text.Length);
            if (was.Focused) box.Focus();
        }
    }

    private static IEnumerable<TextBox> Boxes(DependencyObject node)
    {
        if (node is TextBox box) yield return box;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var deeper in Boxes(d)) yield return deeper;
    }

    public Panel Surface => _canvas;
    public Point Centre(Tile t) => new(_padX + t.X * P + Size(t.W) / 2, _padY + t.Y * P + Size(t.H) / 2);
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
        if (!on && Board.Compact()) Changed();
        Rebuild();
        if (on && !Simulating) Activate();
    }

    public void Rebuild()
    {
        Collapse();
        // Redrawn under a drag (the page turned, the screen changed, an app came or went): what was
        // aimed at is gone, and so may be what is held.
        _target = null;
        _carried = null;
        if (_tile is not null && (!Board.Tiles.Contains(_tile) || (!_pulling && _tile.Page != Board.Page))) Abandon();
        foreach (var gone in _widgets.Keys.Where(t => !KeepsWidget(t)).ToList()) _widgets.Remove(gone);
        var typing = System.Windows.Input.Keyboard.FocusedElement as TextBox;
        _canvas.Children.Clear();
        _views.Clear();
        Look.Scene(Board.Root);
        _canvas.Background = new ImageBrush(Look.Backdrop) { Viewbox = Look.Region(new Rect(_place.X, _place.Y, Width, Height), _monitor) };
        if (Editing) _canvas.Children.Add(new System.Windows.Shapes.Rectangle { Width = Width, Height = Height, Fill = Look.Solid(Colors.Black, 0.35), IsHitTestVisible = false });
        _ghost.BorderBrush = Look.Dim;
        _canvas.Children.Add(_ghost);
        foreach (var t in Board.Tiles.Where(t => t.Page == Board.Page)) Add(t);
        PlaceRemoval();
        if (typing is not null && _canvas.IsAncestorOf(typing)) typing.Focus(); // redrawn around someone typing
        AddPageDots();
        if (Editing && !Previewing) AddToolbar();
        ShowOverlay();
        if (_note is not null) _canvas.Children.Add(_note);
        Rebuilt?.Invoke();
    }

    // Lets go of a drag without moving anything.
    private void Abandon()
    {
        // Never let go: it goes back, not on top of what is at its old spot on another page.
        if (_tile is { } held && _moved && !_pulling && !_resizing && Board.Tiles.Contains(held))
        {
            held.Page = _fromPage;
            if (!Board.Free(held, held.X, held.Y, held.W, held.H)) Board.Settle(held, held.X, held.Y); // pages or screen changed
        }
        _tile = null;
        _turn.Stop();
        _hold.Stop();
        _ghost.Visibility = Visibility.Hidden;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void Changed()
    {
        if (!Simulating) Board.Save(_file);
        Saved?.Invoke();
    }

    private void Frost(Border panel, double x, double y, double w, double h)
    {
        var brush = Look.Glass();
        Look.Aim(brush, _place.X + x, _place.Y + y, w, h, _monitor);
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
        // Set up once per tile: Fill runs again and again, and must not add to these.
        void Grip(double seen)
        {
            if (!Editing && (view.Child as Grid)?.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, "grip")) is { } grip) grip.Opacity = seen;
        }
        view.MouseEnter += (_, _) => Grip(1);
        view.MouseLeave += (_, _) => Grip(0);
        view.MouseEnter += (_, e) => Rest(t, e.GetPosition(_canvas));
        view.MouseMove += (_, e) => Rest(t, e.GetPosition(_canvas));
        view.MouseLeave += (_, _) => Away(t);
        view.MouseWheel += (_, e) => StackWheel(t, e);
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
        if (t.Kind == WidgetStack.Kind) return StackFace(t);
        // What is typed into a note is already in its box: it must not bring a new box mid-word.
        var key = (t.W, t.H, t.Kind + string.Join(";", t.Options.Where(o => !o.Key.StartsWith('_') && (t.Kind != "notes" || o.Key != "text")).Select(o => o.Key + "=" + o.Value)) + string.Join(";", t.Blocks ?? new()), Look.Theme);
        if (_widgets.TryGetValue(t, out var kept) && kept.Key == key)
        {
            (kept.Element.Parent as Panel)?.Children.Remove(kept.Element);
            return kept.Element;
        }
        var made = Widgets.Build(t, Changed, () => SetUp(t));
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
            var remove = Look.Button("−", () => RemoveTile(t), filled: true, radius: 11);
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
        if (_open != t && OnGrip(t, at)) { _dwell.Stop(); return; } // the corner is for resizing
        var hidden = Present(t).Count > t.W * t.H;
        if (!hidden) { if (_open is not null && _open != t) Collapse(); return; }
        if (_open == t) return;
        if (_dwellOn == t && _dwell.IsEnabled && (at - _restingAt).Length < 4) return;
        (_dwellOn, _restingAt) = (t, at);
        _dwell.Stop();
        _dwell.Start();
    }

    private bool OnGrip(Tile t, Point at)
    {
        var corner = Centre(t) + new Vector(Size(t.W) / 2, Size(t.H) / 2);
        return at.X > corner.X - 26 && at.Y > corner.Y - 26;
    }

    // The open group can sit under a still pointer without Windows having said so yet.
    private bool StillInUse() =>
        _panel is not null && (_naming?.IsKeyboardFocused == true || _panel.ContextMenu?.IsOpen == true
            || (!Simulating && IsMouseOver && OpenBounds.Contains(Mouse.GetPosition(_canvas))));

    public Rect OpenBounds => _panel is null ? Rect.Empty : new Rect(Canvas.GetLeft(_panel), Canvas.GetTop(_panel), _panel.DesiredSize.Width, _panel.DesiredSize.Height);

    /// <summary>A press inside an open group. It covers its tile, so a press where the pointer came to rest
    /// means the group itself; a press after moving to an app means that app.</summary>
    public void PressOpen(Tile t, string? app, Point at)
    {
        if (app is null || (at - _restingAt).Length < 16) Press(t, at, app);
        else Pull(t, app, at);
    }

    public void Away(Tile t)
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
            CharacterCasing = CharacterCasing.Upper, Margin = new Thickness(0, 2, 0, 6), MinWidth = 70, HorizontalAlignment = HorizontalAlignment.Center
        };
        name.LostKeyboardFocus += (_, _) => { if (name.Text != t.Name.ToUpperInvariant()) { t.Name = name.Text; Fill(t); Changed(); } };
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) Collapse(); };
        _naming = name;

        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = columns, Width = columns * 92 };
        foreach (var a in apps)
        {
            var cell = Look.App(a, Look.Theme.Recolor);
            cell.Height = 86;
            cell.MouseLeftButtonDown += (_, e) => { PressOpen(t, a, e.GetPosition(_canvas)); CaptureMouse(); e.Handled = true; };
            cell.MouseRightButtonUp += (_, e) => { Menu(t, a); e.Handled = true; };
            grid.Children.Add(cell);
        }
        var stack = new StackPanel();
        stack.Children.Add(name);
        stack.Children.Add(grid);

        var panel = Look.Panel();
        panel.Padding = new Thickness(10);
        panel.Child = stack;
        // Never smaller than the tile, so nothing of it peeks out from behind.
        (panel.MinWidth, panel.MinHeight) = (Size(t.W), Size(t.H));
        // The name row and the gaps between apps drag the whole group.
        panel.MouseLeftButtonDown += (_, e) => { PressOpen(t, null, e.GetPosition(_canvas)); CaptureMouse(); e.Handled = true; };
        panel.MouseRightButtonUp += (_, e) => { Menu(t, null); e.Handled = true; };
        panel.MouseEnter += (_, _) => _leave.Stop();
        panel.MouseLeave += (_, _) => { if (_tile is null && !name.IsKeyboardFocused && panel.ContextMenu?.IsOpen != true) { _leave.Stop(); _leave.Start(); } };
        panel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

        var centre = Centre(t);
        var (w, h) = (panel.DesiredSize.Width, panel.DesiredSize.Height);
        // Over the tile, as a folder opens on a phone, kept inside the screen.
        var left = Math.Clamp(centre.X - w / 2, 8, Math.Max(8, Width - w - 8));
        var top = Math.Clamp(centre.Y - h / 2, 8, Math.Max(8, Height - h - 8));
        Canvas.SetLeft(panel, left);
        Canvas.SetTop(panel, top);
        System.Windows.Controls.Panel.SetZIndex(panel, 50);
        Frost(panel, left, top, w, h);

        var scale = new ScaleTransform(1, 1, centre.X - left, centre.Y - top);
        panel.RenderTransform = scale;
        var grow = new DoubleAnimation(Math.Clamp(Size(t.W) / w, 0.55, 0.9), 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = new BackEase { Amplitude = 0.3 }, FillBehavior = FillBehavior.Stop };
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
        _fromPage = t.Page;
        _origin = new Point(_padX + t.X * P, _padY + t.Y * P);
        if (!Editing && !grip) { _hold.Stop(); _hold.Start(); }
    }

    public void Pull(Tile t, string app, Point at)
    {
        _dwell.Stop();
        (_tile, _app, _from, _resizing, _pulling, _moved, _held, _target) = (t, app, at, false, true, false, false, null);
        _fromPage = t.Page;
    }

    public void Move(Point at)
    {
        if (_tile is null) return;
        _at = at;
        if (!_moved && (at - _from).Length < 8) return; // a shaky click is still a click
        if (!_moved) { _moved = true; _hold.Stop(); Collapse(); }

        if (_resizing)
        {
            var w = Math.Clamp((int)Math.Round((at.X - _origin.X + Look.Gap) / P), 1, 6);
            var h = Math.Clamp((int)Math.Round((at.Y - _origin.Y + Look.Gap) / P), 1, 5);
            if (_tile.Kind == WidgetStack.Kind) (w, h) = WidgetStack.Sizes(_tile).OrderBy(s => Math.Abs(s.W - w) + Math.Abs(s.H - h)).First();
            else if (Widgets.Find(_tile.Kind) is { } kind) (w, h) = kind.Sizes.OrderBy(s => Math.Abs(s.W - w) + Math.Abs(s.H - h)).First();
            if (w != _tile.W || h != _tile.H) Resize(_tile, w, h);
            return;
        }

        TurnAtEdge(at);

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
        Look.Aim(view.Background, _place.X + x, _place.Y + y, view.Width, view.Height, _monitor);

        // An app dropped on apps makes a folder; a widget dropped on a widget of its size makes a stack.
        var target = _tile.Kind == "apps" ? TargetAt(_tile, at) : StackTargetAt(_tile, at);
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
        (t.W, t.H, t.Home) = (w, h, null);
        Fill(t);
        Place(t, false);
        return true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, int flags);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Corners { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Corners at);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    // What clicking a widget's background does, for widgets that have such a thing.
    internal void Face(Tile t)
    {
        if (_widgets.TryGetValue(WidgetStack.Shown(t) ?? t, out var made) && made.Element.Tag is Action click) click();
    }

    public void Release(Point at)
    {
        _hold.Stop();
        if (_tile is null) return;
        var (t, app, moved, pulling, resizing, target) = (_tile, _app, _moved, _pulling, _resizing, _target);
        _tile = null;
        _turn.Stop();
        if (_views.TryGetValue(t, out var pressed)) Dip(pressed, false);
        _ghost.Visibility = Visibility.Hidden;
        if (_carried is not null) { _canvas.Children.Remove(_carried); _carried = null; }
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (!moved)
        {
            if (resizing || _held || Editing) return;
            var apps = Present(t);
            if (t.Kind != "apps") { Face(t); return; }
            if (app is not null) Launch(app);
            else if (apps.Count == 1) Launch(apps[0]);
            else if (apps.Count > 1 && _open != t) { _restingAt = at; Expand(t); return; }
            // Launched from an open group: close it, and do not reopen under the same pointer.
            if (_open == t && (app is not null || apps.Count == 1)) { Collapse(); _disarmed = t; }
            return;
        }

        if (resizing) { _disarmed = t; Changed(); return; }

        var column = (at.X - _padX) / P - 0.5;
        var row = (at.Y - _padY) / P - 0.5;
        if (pulling)
        {
            var into = TargetAt(t, at);
            var onItself = t.Page == Board.Page && Math.Abs(at.X - Centre(t).X) <= Size(t.W) / 2 && Math.Abs(at.Y - Centre(t).Y) <= Size(t.H) / 2;
            if (onItself) return;
            Board.Take(t, app!);
            if (into is not null) Board.Merge(new Tile { Apps = { app! } }, into);
            else Board.Put(new Tile { Apps = { app! }, Page = Board.Page }, column, row);
            Rebuild();
        }
        else if (target is not null && t.Kind != "apps")
        {
            if (JoinStack(t, target)) Notify("Stacked. Scroll over it to flip; right-click to unstack.");
            else Rebuild();
            return;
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
            else if (t.Page != _fromPage) { t.Page = _fromPage; Notify("That page is full."); GoTo(_fromPage); return; }
            System.Windows.Controls.Panel.SetZIndex(view, 0);
            Place(t, true);
            // The pointer is still over the tile it just dropped: that is not a request to open it.
            _disarmed = t;
        }
        Changed();
    }

    private Tile? TargetAt(Tile moving, Point at) => Board.Tiles.FirstOrDefault(o =>
        o != moving && o.Kind == "apps" && o.Page == Board.Page &&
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
        Board.Root.Uses[app] = Board.Root.Uses.GetValueOrDefault(app) + 1;
        Changed();
        _level?.Lower();
        // Windows can take a while to start something; wait for it somewhere else.
        var starter = new Thread(() =>
        {
            try { Process.Start(new ProcessStartInfo(Opening.AsOpened(app)) { UseShellExecute = true, Verb = asAdmin ? "runas" : "" }); }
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
}
