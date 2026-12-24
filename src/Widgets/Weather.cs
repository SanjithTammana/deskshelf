using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- weather ----

    internal sealed record Forecast(int Now, int Code, IReadOnlyList<(DateTime Day, int Code, int High, int Low)> Days);

    internal sealed record Place(string Name, string Detail, double Latitude, double Longitude);

    public static bool Fahrenheit(Tile t) => Option(t, "unit", RegionInfo.CurrentRegion.IsMetric ? "C" : "F") == "F";

    internal static Uri? ForecastAddress(Tile t)
    {
        var c = CultureInfo.InvariantCulture;
        if (!double.TryParse(Option(t, "lat", ""), NumberStyles.Float, c, out var lat) || !double.TryParse(Option(t, "lon", ""), NumberStyles.Float, c, out var lon)) return null;
        return new Uri(string.Create(c, $"https://api.open-meteo.com/v1/forecast?latitude={lat:0.###}&longitude={lon:0.###}&current=temperature_2m,weather_code&daily=weather_code,temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=4{(Fahrenheit(t) ? "&temperature_unit=fahrenheit" : "")}"));
    }

    internal static Uri PlaceAddress(string name) =>
        new($"https://geocoding-api.open-meteo.com/v1/search?count=6&format=json&language=en&name={Uri.EscapeDataString(name.Trim())}");

    internal static Forecast? ReadForecast(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var now = doc.RootElement.GetProperty("current");
            var daily = doc.RootElement.GetProperty("daily");
            var days = daily.GetProperty("time").EnumerateArray().Select((d, i) => (
                Day: DateTime.Parse(d.GetString()!, CultureInfo.InvariantCulture),
                Code: (int)Number(daily.GetProperty("weather_code")[i]),
                High: Degrees(daily.GetProperty("temperature_2m_max")[i]),
                Low: Degrees(daily.GetProperty("temperature_2m_min")[i]))).ToList();
            if (now.GetProperty("temperature_2m").ValueKind != JsonValueKind.Number) return null; // no figure is not zero degrees
            return new Forecast(Degrees(now.GetProperty("temperature_2m")), (int)Math.Clamp(Number(now.GetProperty("weather_code")), 0, 999), days);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException or ArgumentNullException)
        {
            return null;
        }
        static double Number(JsonElement v) => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        static int Degrees(JsonElement v) => (int)Math.Clamp(Math.Round(Number(v), MidpointRounding.AwayFromZero), -999, 999);
    }

    internal static List<Place> ReadPlaces(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results)) return new();
            return results.EnumerateArray().Select(r => new Place(
                r.GetProperty("name").GetString() ?? "",
                string.Join(", ", new[] { "admin1", "country" }.Select(k => r.TryGetProperty(k, out var v) ? v.GetString() : null).Where(v => !string.IsNullOrEmpty(v))),
                r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble())).Where(p => p.Name.Length > 0).ToList();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return new(); }
    }

    private static (string Name, string[] Dots) Sky(int code) => code switch
    {
        0 => ("Clear", new[] { "...#...", ".#...#.", "..###..", "#.###.#", "..###..", ".#...#.", "...#..." }),
        1 or 2 => ("Partly cloudy", new[] { "....#..", "..#..#.", "...##..", ".##.###", "#####..", "#######", "......." }),
        3 => ("Cloudy", new[] { ".......", "..##...", ".####..", ".#####.", "#######", "#######", "......." }),
        45 or 48 => ("Fog", new[] { ".......", "#####..", ".......", "..#####", ".......", "######.", "......." }),
        >= 51 and <= 57 => ("Drizzle", new[] { "..##...", ".#####.", "#######", ".......", ".#..#..", ".......", "..#..#." }),
        >= 61 and <= 67 or >= 80 and <= 82 => ("Rain", new[] { "..##...", ".#####.", "#######", ".......", "#.#.#.#", "#.#.#.#", "......." }),
        >= 71 and <= 77 or 85 or 86 => ("Snow", new[] { "..##...", ".#####.", "#######", ".......", "#..#..#", ".......", ".#..#.." }),
        >= 95 => ("Storm", new[] { "..##...", ".#####.", "#######", "...##..", "..##...", "...#...", "..#...." }),
        _ => ("Weather", new[] { ".......", "..###..", ".....#.", "...##..", "...#...", ".......", "...#..." })
    };

    // Drawn in dots, like the clock.
    private static FrameworkElement Glyph(int code, double size)
    {
        var dots = Sky(code).Dots;
        var grid = new Canvas { Width = 35, Height = 35 };
        for (var y = 0; y < dots.Length; y++)
        for (var x = 0; x < dots[y].Length; x++)
        {
            if (dots[y][x] != '#') continue;
            var dot = new Ellipse { Width = 4.2, Height = 4.2, Fill = Look.Ink };
            Canvas.SetLeft(dot, x * 5);
            Canvas.SetTop(dot, y * 5);
            grid.Children.Add(dot);
        }
        return new Viewbox { Width = size, Height = size, Child = grid };
    }

    private static FrameworkElement Weather(Tile t, Action? setUp)
    {
        var box = new Grid { Margin = new Thickness(10), ToolTip = "Weather data by Open-Meteo.com" };
        var city = Option(t, "city", "");
        if (ForecastAddress(t) is not { } address)
        {
            box.Children.Add(Ask("Weather", "Choose city", setUp));
            return box;
        }
        Live(box, 60, async () =>
        {
            var (text, failed) = await Feed.Read(address, TimeSpan.FromMinutes(30), keep: TimeSpan.FromHours(3));
            var forecast = text is null ? null : ReadForecast(text);
            box.Children.Clear();
            box.Children.Add(forecast is null ? Waiting(city, failed || text is not null) : Show(forecast, city, t.W, t.H));
        });
        return box;
    }

    private static FrameworkElement Show(Forecast f, string city, int w, int h)
    {
        TextBlock Line(string text, double size, bool dim = false)
        {
            var line = Look.Label(text, size);
            line.MaxWidth = w * 104 - 30;
            if (dim) line.Foreground = Look.Dim;
            return line;
        }
        var degrees = $"{f.Now}°";
        var column = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (w == 1 && h == 1)
        {
            column.Children.Add(Glyph(f.Code, 24));
            column.Children.Add(Line(degrees, 18));
            column.Children.Add(Line(city, 7.5, true));
            return column;
        }

        var top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        top.Children.Add(Glyph(f.Code, h == 1 ? 38 : 46));
        var words = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var number = Line(degrees, h == 1 ? 22 : 30);
        number.HorizontalAlignment = HorizontalAlignment.Left;
        words.Children.Add(number);
        if (h == 1)
        {
            var where = Line(city, 7.5, true);
            (where.HorizontalAlignment, where.MaxWidth) = (HorizontalAlignment.Left, 90);
            words.Children.Add(where);
        }
        top.Children.Add(words);
        column.Children.Add(top);
        if (h == 1) return column;

        column.Children.Add(Line(Sky(f.Code).Name, 9.5));
        if (f.Days.Count > 0) column.Children.Add(Line($"H {f.Days[0].High}°  L {f.Days[0].Low}°", 9, true));
        column.Children.Add(Line(city, 8, true));
        if (w < 4) return column;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        column.Width = 170;
        row.Children.Add(column);
        foreach (var day in f.Days.Skip(1).Take(3))
        {
            var one = new StackPanel { Width = 66, VerticalAlignment = VerticalAlignment.Center };
            one.Children.Add(Line(day.Day.ToString("ddd", CultureInfo.CurrentCulture), 9, true));
            var glyph = Glyph(day.Code, 26);
            glyph.Margin = new Thickness(0, 8, 0, 8);
            one.Children.Add(glyph);
            one.Children.Add(Line($"{day.High}°", 11));
            one.Children.Add(Line($"{day.Low}°", 9, true));
            row.Children.Add(one);
        }
        return row;
    }

    // For widgets that need one choice before they can show anything.
    private static FrameworkElement Ask(string title, string action, Action? run)
    {
        var column = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        column.Children.Add(Look.Label(title, 9));
        var button = Look.Button(action, () => run?.Invoke(), radius: 9);
        (button.Margin, button.Padding) = (new Thickness(0, 6, 0, 0), new Thickness(5, 4, 5, 4));
        column.Children.Add(new Viewbox { Child = button, StretchDirection = StretchDirection.DownOnly });
        return column;
    }

    private static FrameworkElement Waiting(string title, bool failed)
    {
        var column = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        column.Children.Add(Look.Label(title, 9));
        var note = Look.Label(failed ? "No connection" : "Loading", 8);
        note.Foreground = Look.Dim;
        column.Children.Add(note);
        return column;
    }
}
