using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>What a pinned group shows when clicked: its apps, just above the taskbar.</summary>
internal sealed class Flyout : Window
{
    private bool _closing;

    public static FrameworkElement Content_(Tile tile, bool mono, Action<string> open)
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
        Content = Content_(tile, mono, app =>
        {
            Dismiss();
            try { Process.Start(new ProcessStartInfo(app) { UseShellExecute = true }); }
            catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
        });

        GetCursorPos(out var cursor);
        ContentRendered += (_, _) =>
        {
            var toDip = PresentationSource.FromVisual(this)!.CompositionTarget.TransformFromDevice;
            var at = toDip.Transform(new Point(cursor.X, cursor.Y));
            var work = SystemParameters.WorkArea;
            Left = Math.Clamp(at.X - ActualWidth / 2, work.Left + 8, work.Right - ActualWidth - 8);
            Top = work.Bottom - ActualHeight - 8;
            Activate();
        };
        Closing += (_, _) => _closing = true; // closed by Windows: losing focus must not close it again
        Deactivated += (_, _) => Dismiss();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
    }

    private void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
}
