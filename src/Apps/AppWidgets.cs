using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>The one drawing of every app widget: a headline, then as many rows as the size has room for.</summary>
internal static partial class Widgets
{
    private static FrameworkElement AppWidget(Tile t)
    {
        var path = Option(t, "app", "");
        AppRef? app = null;
        return Card(t, path, Board.Stem(path), 10, () => 
        {
            // An update can move a program, and what was looked up then points at nothing.
            var found = app is { } known && (known.Exe is null || System.IO.File.Exists(known.Exe)) ? known : AppProbe.Resolve(path);
            if (Apps.Latest is not null) app = found;
            return AppContent.Of(found, DateTime.Now);
        });
    }

    private static FrameworkElement FeedWidget(Tile t)
    {
        var name = Option(t, "file", "");
        return Card(t, null, System.IO.Path.GetFileNameWithoutExtension(name), 5, () => AppContent.FromFile(name, DateTime.Now));
    }

    private static FrameworkElement Card(Tile t, string? icon, string title, double seconds, Func<Content?> read)
    {
        var root = new DockPanel { Margin = new Thickness(t.W == 1 ? 7 : 12, t.W == 1 ? 7 : 9, t.W == 1 ? 7 : 12, 7), Background = Brushes.Transparent };
        var shown = "";
        var busy = false;

        void Draw(Content? content)
        {
            // Redrawn only when something changed, so a row does not move from under the pointer.
            var now = content is null ? "-" : string.Join("|", content.Title, content.Value, content.Caption, content.Tap, string.Join(";", content.Rows));
            if (now == shown) return;
            shown = now;
            // The board runs this when the tile is clicked without being dragged or held.
            var face = content?.Tap;
            root.Tag = face is null ? null : new Action(() => Do(face));
            root.Cursor = face is null ? null : Cursors.Hand;
            root.Children.Clear();

            // With nothing to list, the widget is the app's icon, large, the way an app looks anywhere else.
            if (content is { Value.Length: 0 } && icon is not null && Board.Exists(icon) && (t.W == 1 || content.Rows.Count == 0))
            {
                var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                middle.Children.Add(Look.Icon(icon, Look.Theme.Recolor, Math.Min(t.W, t.H) == 1 ? 34 : 56));
                foreach (var (text, size, colour) in new[] { (content.Title, 10.0, Look.Ink), (content.Caption, 9.0, Look.Dim) })
                {
                    if (t.W == 1 && text == content.Title) continue;
                    var line = Look.Text(text, size, colour);
                    (line.HorizontalAlignment, line.Margin) = (HorizontalAlignment.Center, new Thickness(0, 3, 0, 0));
                    middle.Children.Add(line);
                }
                root.Children.Add(middle);
                return;
            }

            var head = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = t.W == 1 ? HorizontalAlignment.Center : HorizontalAlignment.Left };
            if (icon is not null && Board.Exists(icon))
            {
                var picture = Look.Icon(icon, Look.Theme.Recolor, t.W == 1 ? 22 : 14);
                picture.Margin = new Thickness(0, 0, t.W == 1 ? 0 : 6, 0);
                head.Children.Add(picture);
            }
            if (t.W > 1) head.Children.Add(Look.Text((content?.Title ?? title).ToUpperInvariant(), 9, Look.Dim));
            head.Margin = new Thickness(0, 0, 0, 3);
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            var body = new StackPanel();
            root.Children.Add(body);
            if (content is null) { body.Children.Add(Look.Text("Nothing to show", 10, Look.Dim)); return; }
            var centre = t.W == 1 ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            if (content.Value.Length > 0)
            {
                var value = Look.Text(content.Value, t.W == 1 ? 16 : 24);
                value.HorizontalAlignment = centre;
                body.Children.Add(value);
            }
            // The smallest size has no heading, so a widget with only a list says at least what it is.
            if (t.W == 1 && content.Value.Length == 0 && content.Caption.Length == 0)
            {
                var named = Look.Text(content.Title, 9);
                named.HorizontalAlignment = centre;
                body.Children.Add(named);
            }
            if (content.Caption.Length > 0 && (t.W > 1 || content.Value.Length == 0))
            {
                var caption = Look.Text(content.Caption, 9, Look.Dim);
                caption.HorizontalAlignment = centre;
                body.Children.Add(caption);
            }
            if (t.W == 1) return;
            // Height left for rows, in units of one plain row.
            var room = (t.H * Look.Cell + (t.H - 1) * Look.Gap - 40 - (content.Value.Length > 0 ? 48 : 14)) / 19;
            var list = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
            foreach (var row in content.Rows)
            {
                room -= row.Progress is null ? 1 : 1.6;
                if (room < 0) break;
                list.Children.Add(ItemRow(row, t.W));
                if (row.Progress is { } share) list.Children.Add(Bar(share));
            }
            body.Children.Add(list);
        }

        Draw(new Content(title));
        Live(root, seconds, async () =>
        {
            if (busy) return;
            busy = true;
            try { Draw(await AppProbe.Aside(read)); }
            catch (Exception e) { Log.Write($"app widget: {e.GetType().Name} {e.HResult:X8}"); }
            finally { busy = false; }
        });
        return root;
    }

    private static FrameworkElement ItemRow(Item row, int width)
    {
        var label = BluetoothDevices.Clean(row.Label, 200); // a file or project name can hold anything
        // What a click opens is on show before it is made.
        var line = new DockPanel { Height = 19, Background = Brushes.Transparent, ToolTip = row.Tap?.Open is { Length: > 0 } to ? $"{label}\n{BluetoothDevices.Clean(to, 2000)}" : label };
        if (row.Value.Length > 0 && width > 1)
        {
            var value = Look.Text(row.Value, 9.5, Look.Dim);
            value.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(value, Dock.Right);
            line.Children.Add(value);
        }
        if (row.Live)
            line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = Look.Red, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(Look.Text(label, 10));
        if (row.Tap is { } tap) Click(line, () => Do(tap));
        return line;
    }

    // A press on something clickable is the widget's, not the start of dragging its tile.
    private static void Click(FrameworkElement element, Action run)
    {
        element.Cursor = Cursors.Hand;
        element.MouseLeftButtonDown += (_, e) => e.Handled = true;
        element.MouseLeftButtonUp += (_, e) => { e.Handled = true; run(); };
    }

    private static FrameworkElement Bar(double share)
    {
        var bar = new Grid { Height = 4, Margin = new Thickness(0, 0, 0, 5) };
        share = double.IsFinite(share) ? Math.Clamp(share, 0, 1) : 0;
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(share, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - share, GridUnitType.Star) });
        var back = new Border { Background = Look.Faint, CornerRadius = new CornerRadius(2) };
        Grid.SetColumnSpan(back, 2);
        bar.Children.Add(back);
        bar.Children.Add(new Border { Background = share > 0.85 ? Look.Red : Look.Ink, CornerRadius = new CornerRadius(2) });
        return bar;
    }

    private static void Do(Tap tap)
    {
        if (tap.Open is { } asked && !Opening.Allowed(asked, tap.With)) return;
        if (tap.Window != IntPtr.Zero) AppProbe.SwitchTo(tap.Window);
        else if (tap.App is { } app) Start(app);
        else if (tap.Open is { } target)
        {
            if (Opening.Editor(tap.With) && tap.With is { } program)
            {
                try { Process.Start(new ProcessStartInfo(program) { ArgumentList = { target }, UseShellExecute = false })?.Dispose(); }
                catch (Exception e) { Log.Write($"open: {e.GetType().Name} {e.HResult:X8}"); }
            }
            else Start(target);
        }
    }
}
