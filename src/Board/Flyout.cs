using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskShelf;

/// <summary>What a pinned group shows when clicked: its apps, just above the taskbar.</summary>
internal sealed class Flyout : Window
{
    private bool _closing;

    public static FrameworkElement Body(Tile tile, bool mono, Action<string> open)
    {
        var apps = tile.Apps.Where(Board.Exists).ToList();
        var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(apps.Count)), 2, 4);
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = columns, Width = columns * 92 };
        foreach (var a in apps)
        {
            var cell = Look.App(a, mono);
            cell.Height = 86;
            cell.MouseLeftButtonUp += (_, _) => open(a);
            grid.Children.Add(cell);
        }
        var title = Look.Label(tile.Name, 11);
        title.Margin = new Thickness(0, 4, 0, 8);
        var stack = new StackPanel();
        stack.Children.Add(title);
        stack.Children.Add(grid);
        var panel = Look.Panel();
        panel.Padding = new Thickness(10);
        panel.Child = stack;
        return panel;
    }

    public Flyout(Tile tile, bool mono)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = null;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Left = -10000; // placed once the size is known
        Content = Body(tile, mono, app =>
        {
            Dismiss();
            try { Process.Start(new ProcessStartInfo(Opening.AsOpened(app)) { UseShellExecute = true }); }
            catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
        });

        var cursor = Display.Pointer;
        ContentRendered += (_, _) =>
        {
            // Above the taskbar that was clicked, whichever monitor it is on.
            Display.Place(this, cursor, (work, size, scale) => Above(cursor, work, size, 8 * scale));
            Activate();
        };
        Closing += (_, _) => _closing = true; // closed by Windows: losing focus must not close it again
        Deactivated += (_, _) => { if (!_closing && IsLoaded) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, Dismiss); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
    }

    internal static Point Above(Point cursor, Rect work, Size size, double gap) => new(
        Math.Max(work.Left + gap, Math.Min(cursor.X - size.Width / 2, work.Right - size.Width - gap)),
        Math.Max(work.Top, work.Bottom - size.Height - gap));

    private void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch (InvalidOperationException) { }
    }
}
