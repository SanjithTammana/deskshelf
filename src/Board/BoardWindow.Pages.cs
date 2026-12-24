using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>Several desktops side by side: swipe, scroll, Ctrl+arrows or the dots; drag a tile to an edge to carry it over.</summary>
internal sealed partial class BoardWindow
{
    private const double Edge = 28; // a drag this close to a side turns the page
    private readonly DispatcherTimer _turn = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private int _turnBy, _fromPage;
    private Point _at; // where the pointer last was during a drag
    private double _wheel;
    private long _turnedAt;

    private void WatchPageGestures()
    {
        _turn.Tick += (_, _) => CarryOver();
        // Up and down on the empty desktop. Lists inside widgets and panels scroll themselves first.
        MouseWheel += (_, e) => { if (!e.Handled && _overlay is null && _panel is null) { Scrolled(-e.Delta); e.Handled = true; } };
        SourceInitialized += (_, _) => System.Windows.Interop.HwndSource
            .FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(HorizontalSwipe);
    }

    // WPF does not report sideways scrolling; a two-finger swipe arrives as this message.
    private IntPtr HorizontalSwipe(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WM_MOUSEHWHEEL = 0x020E;
        if (message != WM_MOUSEHWHEEL || _overlay is not null) return IntPtr.Zero;
        Scrolled((short)(w.ToInt64() >> 16));
        handled = true;
        return IntPtr.Zero;
    }

    // One page per swipe: a touchpad sends a stream of small steps, then coasts.
    public void Scrolled(int delta)
    {
        var now = Environment.TickCount64;
        if (now - _turnedAt < 450) { _wheel = 0; return; }
        if (Math.Sign(delta) != Math.Sign(_wheel)) _wheel = 0;
        _wheel += delta;
        if (Math.Abs(_wheel) < 100) return;
        var by = Math.Sign(_wheel);
        _wheel = 0;
        _turnedAt = now;
        GoTo(Board.Page + by);
    }

    public void GoTo(int page)
    {
        // In edit mode an empty page beyond the last is allowed, to drop things onto.
        var last = Math.Min(Board.MostPages, Editing ? Board.Pages + 1 : Board.Pages) - 1;
        page = Math.Clamp(page, 0, Math.Max(0, last));
        if (page == Board.Page) return;
        var forward = page > Board.Page;
        Board.Page = page;
        Rebuild();
        Arrive(forward);
        Changed();
    }

    private void Arrive(bool fromRight)
    {
        var shift = fromRight ? 90 : -90;
        foreach (var (tile, view) in _views)
        {
            var to = _padX + tile.X * P;
            var time = TimeSpan.FromMilliseconds(170);
            view.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(to + shift, to, time) { EasingFunction = new CubicEase(), FillBehavior = FillBehavior.Stop });
            view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { FillBehavior = FillBehavior.Stop });
        }
    }

    public void AddPage()
    {
        if (Board.Pages >= Board.MostPages) return;
        Board.Page = Board.Pages; // empty until something is put on it; dropped again if left empty
        if (!Editing) Editing = true;
        Rebuild();
        Arrive(true);
    }

    public void MoveToPage(Tile t, int page)
    {
        var (was, x, y) = (t.Page, t.X, t.Y);
        t.Page = page;
        if (Board.Nearest(t, x, y) is not var (nx, ny)) { t.Page = was; Notify("That page is full."); return; }
        (t.X, t.Y, t.Home) = (nx, ny, null);
        Board.Page = page;
        if (!Editing) Board.Compact();
        Rebuild();
        Changed();
    }

    private void AddPageDots()
    {
        var count = Board.Pages;
        if (count < 2) return;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i < count; i++)
        {
            var page = i;
            var dot = new Border
            {
                Width = 22, Height = 22, Background = System.Windows.Media.Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = $"Page {page + 1}",
                Child = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = page == Board.Page ? Look.Ink : Look.Faint }
            };
            dot.MouseLeftButtonDown += (_, e) => { GoTo(page); e.Handled = true; };
            row.Children.Add(dot);
        }
        row.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(row, (Width - row.DesiredSize.Width) / 2);
        Canvas.SetTop(row, Height - row.DesiredSize.Height - (Editing ? 62 : 22));
        System.Windows.Controls.Panel.SetZIndex(row, 30);
        _canvas.Children.Add(row);
    }

    private void TurnAtEdge(Point at)
    {
        var by = at.X < Edge ? -1 : at.X > Width - Edge ? 1 : 0;
        if (by == _turnBy && _turn.IsEnabled) return;
        _turnBy = by;
        _turn.Stop();
        if (by != 0) _turn.Start();
    }

    /// <summary>The pointer has waited at an edge: show the next page, still holding what was picked up.</summary>
    public void CarryOver()
    {
        _turn.Stop();
        if (_tile is null || _resizing) return;
        // Past the last page a new one appears, unless the tile is alone there already.
        var page = Board.Page + _turnBy;
        var alone = !_pulling && Board.Tiles.Count(o => o.Page == _tile.Page) == 1 && page >= Board.Pages;
        if (page < 0 || page >= Board.MostPages || alone || _turnBy == 0) return;
        Board.Page = page;
        if (!_pulling) _tile.Page = page;
        _target = null;
        _carried = null;
        Rebuild();
        Arrive(_turnBy > 0);
        Move(_at);
    }

    // For tests, which have no pointer to hold at an edge.
    public void CarryOver(int by)
    {
        _turnBy = by;
        CarryOver();
    }
}
