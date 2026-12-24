using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- clock ----

    // Our own 5 x 7 digits, drawn as dots.
    private static readonly string[] Digits =
    {
        "01110100011001110101110011000101110", "00100011000010000100001000010001110",
        "01110100010000100010001000100011111", "11111000100010000010000011000101110",
        "00010001100101010010111110001000010", "11111100001111000001000011000101110",
        "00110010001000011110100011000101110", "11111000010001000100010000100001000",
        "01110100011000101110100011000101110", "01110100011000101111000010001001100"
    };

    private static Canvas DotText(string text)
    {
        var canvas = new Canvas { Height = 35 };
        double x = 0;
        void Dot(double cx, double cy, Brush fill)
        {
            var dot = new Ellipse { Width = 4.2, Height = 4.2, Fill = fill };
            Canvas.SetLeft(dot, cx);
            Canvas.SetTop(dot, cy);
            canvas.Children.Add(dot);
        }
        foreach (var c in text)
        {
            if (c == ':') { Dot(x, 10, Look.Red); Dot(x, 20, Look.Red); x += 10; continue; }
            for (var i = 0; i < 35; i++)
                if (Digits[c - '0'][i] == '1') Dot(x + i % 5 * 5, i / 5 * 5, Look.Ink);
            x += 31;
        }
        canvas.Width = x - 6;
        return canvas;
    }

    private static FrameworkElement Dial(DateTime now)
    {
        var canvas = new Canvas { Width = 100, Height = 100 };
        Point At(double turn, double r) => new(50 + r * Math.Sin(turn * 2 * Math.PI), 50 - r * Math.Cos(turn * 2 * Math.PI));
        void Line(Point a, Point b, Brush stroke, double width) => canvas.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = stroke, StrokeThickness = width, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        for (var i = 0; i < 12; i++) Line(At(i / 12.0, i % 3 == 0 ? 39 : 44), At(i / 12.0, 48), i % 3 == 0 ? Look.Ink : Look.Dim, 2);
        Line(At(0, 0), At((now.Hour % 12 + now.Minute / 60.0) / 12, 25), Look.Ink, 5);
        Line(At(0, 0), At(now.Minute / 60.0, 36), Look.Ink, 3);
        Line(At(now.Second / 60.0 + 0.5, 10), At(now.Second / 60.0, 42), Look.Red, 1.4);
        return canvas;
    }

    private static FrameworkElement Clock(Tile t)
    {
        var face = Option(t, "face", t.W == t.H && t.W == 1 ? "Analog" : "Dots");
        var box = new Viewbox { Margin = new Thickness(t.H == 1 ? 14 : 22), Stretch = Stretch.Uniform };
        var shown = "";
        Live(box, face == "Analog" ? 1 : 2, () =>
        {
            var now = DateTime.Now;
            var half = Option(t, "hours", "24") == "12";
            var time = now.ToString(half ? "hh:mm" : "HH:mm", CultureInfo.InvariantCulture);
            var key = now.ToString(face == "Analog" ? "HHmmss" : "yyyyMMddHHmm", CultureInfo.InvariantCulture);
            if (key == shown) return;
            shown = key;
            if (face == "Analog") { box.Child = Dial(now); return; }
            var stack = new StackPanel();
            FrameworkElement digits = face == "Digital" ? Look.Text(time, 46) : DotText(time);
            digits.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(digits);
            var date = Look.Label(now.ToString("ddd d MMM") + (half ? now.ToString(" · tt", CultureInfo.InvariantCulture) : ""), 10);
            (date.Margin, date.MaxWidth) = (new Thickness(0, 9, 0, 0), 200);
            stack.Children.Add(date);
            box.Child = stack;
        });
        return box;
    }
}
