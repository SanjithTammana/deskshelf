using System.Text.Json.Serialization;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>One look for tiles, icons and the wallpaper behind them.</summary>
public sealed record Theme
{
    public string Name { get; set; } = "Nothing";
    public string Tile { get; set; } = "#0B0B0C";
    public string Ink { get; set; } = "#F4F4F4";
    public string Accent { get; set; } = "#D71921";
    public string Back1 { get; set; } = "#232326";
    public string Back2 { get; set; } = "#070708";
    public string Pattern { get; set; } = "Dots"; // Dots, Glow, Plain, Photo
    public string Photo { get; set; } = "";
    public double Glass { get; set; } = 0.34; // 0 solid, 0.8 nearly clear
    public bool Recolor { get; set; } = true;
    public bool Custom { get; set; } // made by the person, so it can be edited, renamed and deleted

    public string Taskbar { get; set; } = ""; // empty: follow the theme

    [JsonIgnore] public bool IsLight => Luminance(Parse(Tile)) > 0.5;

    /// <summary>The colour asked for, or the theme's own.</summary>
    [JsonIgnore] public string Bar => Taskbar.Length > 0 ? Taskbar : IsLight ? Ink : Tile;

    /// <summary>What the taskbar can show: Windows writes on it in white, so light colours are deepened.</summary>
    [JsonIgnore] public Color BarColor
    {
        get
        {
            var c = Parse(Bar);
            while (Luminance(c) > 0.5) c = Color.FromRgb((byte)(c.R * 0.85), (byte)(c.G * 0.85), (byte)(c.B * 0.85));
            return c;
        }
    }

    public static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;

    /// <summary>Exports DeskSpace ThemeExport v1 JSON compatible with browser/shared/theme.js.</summary>
    public string ExportThemeJson()
    {
        var pat = Pattern.ToLowerInvariant() switch
        {
            "glow" => "glow",
            "plain" => "plain",
            _ => "dots"
        };
        var payload = new
        {
            schema_version = 1,
            name = Name,
            accent = NormalizeHex(Accent, "#D71921"),
            surface = NormalizeHex(Tile, "#0B0B0C"),
            text = NormalizeHex(Ink, "#F4F4F4"),
            back1 = NormalizeHex(Back1, "#232326"),
            back2 = NormalizeHex(Back2, "#070708"),
            taskbar = NormalizeHex(Bar, "#0B0B0C"),
            is_light = IsLight,
            pattern = pat,
            source_pattern = Pattern,
            glass_clearness = Math.Clamp(Glass, 0.0, 1.0),
            recolor_icons = Recolor,
            updated_at_utc = DateTimeOffset.UtcNow.ToString("O")
        };
        return System.Text.Json.JsonSerializer.Serialize(payload);
    }

    private static string NormalizeHex(string raw, string fallback)
    {
        var c = Parse(raw);
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 4 || raw[0] != '#') return fallback;
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    public static Color Parse(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex ?? ""); }
        catch (Exception e) when (e is FormatException or NotSupportedException or NullReferenceException or InvalidCastException) { return Colors.Gray; }
    }

    public static Theme[] Presets() => new[]
    {
        new Theme { Taskbar = "#0B0B0C" },
        new Theme { Name = "Graphite", Taskbar = "#45474D", Tile = "#101012", Ink = "#F2F2F2", Back1 = "#77797D", Back2 = "#38393D", Pattern = "Glow", Glass = 0.38 },
        new Theme { Name = "Ivory & Gold", Tile = "#FBF8F1", Ink = "#9C7A2A", Accent = "#6E5316", Taskbar = "#8A6B22", Back1 = "#F3EEE2", Back2 = "#D5C9AD", Pattern = "Glow", Glass = 0.42 },
        new Theme { Name = "Obsidian & Gold", Taskbar = "#5A4615", Tile = "#0D0C09", Ink = "#DDB95E", Accent = "#F4DC9C", Back1 = "#2A2416", Back2 = "#080705", Pattern = "Glow", Glass = 0.34 },
        new Theme { Name = "Paper", Taskbar = "#1A1A1A", Tile = "#FFFFFF", Ink = "#141414", Accent = "#D71921", Back1 = "#ECECEA", Back2 = "#CFCFCB", Pattern = "Dots", Glass = 0.38 },
        new Theme { Name = "Moss", Taskbar = "#2F4A35", Tile = "#111912", Ink = "#E7EEDD", Accent = "#A7C785", Back1 = "#4B6150", Back2 = "#19231B", Pattern = "Glow", Glass = 0.38 }
    };
}
