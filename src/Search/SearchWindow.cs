using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>Something search can do: open an app, or run one of DeskShelf's own commands.</summary>
internal sealed record Found(string Title, string Detail, string? App, Action Run, int Favour = 0);

/// <summary>A small box over whatever is in front: type a few letters, press Enter.</summary>
internal sealed class SearchWindow : Window
{
    internal static Action<string> CopyAnswer = Clipboard.SetText;

    private const int Shown = 7;
    private readonly IReadOnlyList<Found> _all;
    private readonly TextBox _box;
    private readonly StackPanel _rows = new();
    private List<Found> _found = new();
    private int _picked;
    private bool _closing;

    public SearchWindow(IReadOnlyList<Found> all, string typed = "")
    {
        _all = all;
        Title = "DeskSpace search";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        Background = Look.Surface;
        UseLayoutRounding = true;
        // On the monitor the pointer is on, which is where the person is looking.
        var pointer = Display.Pointer;
        Left = -10000; // placed once the size is known
        ContentRendered += (_, _) => Display.Place(this, pointer,
            (work, size, _) => new Point(work.X + (work.Width - size.Width) / 2, work.Y + work.Height * 0.18));

        _box = new TextBox
        {
            FontFamily = Look.Mono, FontSize = 18, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover,
            BorderThickness = new Thickness(0), Padding = new Thickness(12, 10, 12, 10)
        };
        _box.TextChanged += (_, _) => Search();
        var stack = new StackPanel { Margin = new Thickness(12) };
        stack.Children.Add(_box);
        stack.Children.Add(_rows);
        Content = new Border { Background = Look.Surface, BorderBrush = Look.Edge, BorderThickness = new Thickness(1), Child = stack };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Dismiss();
            else if (e.Key == Key.Enter) Accept(_picked);
            else if (e.Key is Key.Down or Key.Tab && Keyboard.Modifiers != ModifierKeys.Shift) Pick(_picked + 1);
            else if (e.Key is Key.Up or Key.Tab) Pick(_picked - 1);
            else return;
            e.Handled = true;
        };
        Deactivated += (_, _) => { if (!_closing && IsLoaded) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, Dismiss); };
        Closing += (_, _) => _closing = true;
        SourceInitialized += (_, _) =>
        {
            var round = 2;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
        };
        Loaded += (_, _) => { _box.Focus(); _box.CaretIndex = _box.Text.Length; };
        _box.Text = typed;
        Search();
    }

    public string Typed { get => _box.Text; set => _box.Text = value; }
    public IReadOnlyList<Found> Results => _found;

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch (InvalidOperationException) { }
    }

    public void Accept(int which)
    {
        if (_closing || which < 0 || which >= _found.Count) return;
        var chosen = _found[which];
        Dismiss();
        chosen.Run();
    }

    private void Search()
    {
        _found = _box.Text.Trim().Length == 0
            ? _all.Where(f => f.Favour > 2).OrderByDescending(f => f.Favour).Take(Shown).ToList() // the usual ones
            : Ranker.Rank(_box.Text, _all, f => f.Title, f => f.Favour, Shown);
        if (SearchMath.Answer(_box.Text) is { } answer)
        {
            _found.Insert(0, new Found(answer, "Enter to copy", null, () =>
            {
                try { CopyAnswer(answer); }
                catch (ExternalException e) { Log.Write($"search clipboard: {e.HResult:X8}"); }
            }));
            if (_found.Count > Shown) _found.RemoveAt(Shown);
        }
        _picked = 0;
        Draw();
    }

    private void Pick(int which)
    {
        if (_found.Count == 0) return;
        _picked = (which + _found.Count) % _found.Count;
        Draw();
    }

    private void Draw()
    {
        _rows.Children.Clear();
        _rows.Margin = new Thickness(0, _found.Count > 0 || _box.Text.Length > 0 ? 8 : 0, 0, 0);
        if (_found.Count == 0 && _box.Text.Trim().Length > 0) _rows.Children.Add(Look.Text("Nothing by that name.", 11, Look.Dim));
        for (var i = 0; i < _found.Count; i++)
        {
            var (found, at) = (_found[i], i);
            var row = new DockPanel();
            FrameworkElement picture = found.App is { } app ? Look.Icon(app, Look.Theme.Recolor, 24)
                : new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Look.Red, Margin = new Thickness(8) };
            picture.Margin = new Thickness(picture.Margin.Left, picture.Margin.Top, picture.Margin.Right + 12, picture.Margin.Bottom);
            row.Children.Add(picture);
            var detail = Look.Text(found.Detail, 9.5, Look.Dim);
            DockPanel.SetDock(detail, Dock.Right);
            row.Children.Add(detail);
            row.Children.Add(Look.Text(found.Title, 13));
            var line = new Border { Child = row, Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(8), Background = at == _picked ? Look.Hover : Brushes.Transparent, Cursor = Cursors.Hand };
            line.MouseLeftButtonUp += (_, _) => { if (at < _found.Count && ReferenceEquals(_found[at], found)) Accept(at); };
            _rows.Children.Add(line);
        }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
