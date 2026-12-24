using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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

    public static Color Parse(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch (FormatException) { return Colors.Gray; }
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

/// <summary>Shared visuals, all driven by the current theme.</summary>
internal static class Look
{
    public const double Cell = 92, Gap = 12;

    public static Theme Theme = new();
    public static Brush Surface = null!, Edge = null!, Strong = null!, Hover = null!, Ink = null!, Dim = null!, Faint = null!, Red = null!, OnInk = null!;
    public static Color InkColor;
    public static BitmapSource? Backdrop, Frosted; // the wallpaper, and a blurred copy for the glass
    private static string _scene = "";

    /// <summary>Draws the background the board sits on. Redone only when something it shows changes.</summary>
    public static void Scene(Board board)
    {
        var t = board.Theme;
        // With the wallpaper switch off after applying, show the person's own Windows wallpaper.
        var own = board.Match.Applied && !board.Match.Wallpaper ? Wallpaper.Current() : "";
        var (w, h) = Wallpaper.Screen;
        var key = own.Length > 0 ? own : $"{t.Back1}{t.Back2}{t.Accent}{t.Ink}{t.Pattern}{t.Photo}{w}x{h}";
        if (key == _scene && Backdrop is not null) return;
        Backdrop = own.Length > 0 && File.Exists(own) ? Wallpaper.Render(t with { Pattern = "Photo", Photo = own }, w, h) : Wallpaper.Render(t, w, h);
        Frosted = Wallpaper.Frost(Backdrop);
        _scene = key;
    }
    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    static Look() => Apply(new Theme());

    public static Brush Solid(Color c, double alpha = 1)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    public static void Apply(Theme theme)
    {
        Theme = theme;
        InkColor = Theme.Parse(theme.Ink);
        var tile = Theme.Parse(theme.Tile);
        Surface = Solid(tile);
        Ink = Solid(InkColor);
        OnInk = Solid(tile);
        Edge = Solid(InkColor, theme.IsLight ? 0.22 : 0.16);
        Strong = Solid(InkColor, 0.75);
        Hover = Solid(InkColor, 0.12);
        Dim = Solid(InkColor, 0.55);
        Faint = Solid(InkColor, 0.18);
        Red = Solid(Theme.Parse(theme.Accent));
    }

    private static BitmapSource? _tinted;
    private static (BitmapSource?, string, double) _tintedFor;

    /// <summary>Frosted glass for a panel: the blurred wallpaper under a wash of the tile colour.
    /// <see cref="Aim"/> points it at wherever the panel is on screen.</summary>
    public static Brush Glass()
    {
        if (Frosted is null || Theme.Glass <= 0.01) return Surface;
        if (_tinted is null || _tintedFor != (Frosted, Theme.Tile, Theme.Glass))
        {
            _tintedFor = (Frosted, Theme.Tile, Theme.Glass);
            var (w, h) = (Frosted.PixelWidth, Frosted.PixelHeight);
            var pixels = new byte[w * h * 4];
            Frosted.CopyPixels(pixels, w * 4, 0);
            var tile = Theme.Parse(Theme.Tile);
            var keep = Theme.Glass;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = (byte)(pixels[i] * keep + tile.B * (1 - keep));
                pixels[i + 1] = (byte)(pixels[i + 1] * keep + tile.G * (1 - keep));
                pixels[i + 2] = (byte)(pixels[i + 2] * keep + tile.R * (1 - keep));
                pixels[i + 3] = 255;
            }
            _tinted = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
            _tinted.Freeze();
        }
        return new ImageBrush(_tinted);
    }

    public static void Aim(Brush brush, double x, double y, double width, double height)
    {
        if (brush is not ImageBrush glass) return;
        var (sw, sh) = (SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        glass.Viewbox = new Rect(x / sw, y / sh, width / sw, height / sh);
    }

    public static System.Windows.Controls.Border Panel(double radius = 24) => new()
    {
        Background = Surface,
        BorderBrush = Edge,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(radius)
    };

    public static System.Windows.Controls.TextBlock Label(string text, double size = 9.5, bool caps = true) => new()
    {
        Text = caps ? text.ToUpperInvariant() : text,
        FontFamily = Mono,
        FontSize = size,
        Foreground = Ink,
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        MaxWidth = 84
    };

    public static System.Windows.Controls.TextBlock Text(string text, double size = 10, Brush? fill = null) =>
        new() { Text = text, FontFamily = Mono, FontSize = size, Foreground = fill ?? Ink, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

    public static System.Windows.Controls.Image Icon(string path, bool mono, double size)
    {
        var image = new System.Windows.Controls.Image { Source = Icons.Get(path, mono, (int)Math.Round(size * Icons.Scale)), Width = size, Height = size };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    /// <summary>One app: icon over its name, lighting up under the pointer.</summary>
    public static System.Windows.Controls.Border App(string path, bool mono)
    {
        var stack = new System.Windows.Controls.StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Icon(path, mono, 42));
        var label = Label(Board.Stem(path));
        label.Margin = new Thickness(0, 7, 0, 0);
        (label.TextWrapping, label.MaxHeight) = (TextWrapping.Wrap, 26);
        stack.Children.Add(label);
        var cell = new System.Windows.Controls.Border { Child = stack, Background = Brushes.Transparent, CornerRadius = new CornerRadius(16), Tag = path, Cursor = System.Windows.Input.Cursors.Hand };
        cell.MouseEnter += (_, _) => cell.Background = Hover;
        cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
        return cell;
    }

    public static FrameworkElement Mini(IEnumerable<string> apps, bool mono, double size)
    {
        var list = apps.Take(4).ToList();
        // One row for a pair, so it sits in the middle.
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Rows = list.Count > 2 ? 2 : 1, Columns = 2, Width = size * 2 + 8, Height = size * 2 + 8 };
        foreach (var a in list) grid.Children.Add(Icon(a, mono, size));
        return grid;
    }

    /// <summary>A flat, rounded button in theme colours.</summary>
    public static System.Windows.Controls.Button Button(object content, Action run, bool filled = false, double radius = 10)
    {
        var border = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(radius));
        border.SetValue(System.Windows.Controls.Border.BackgroundProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BackgroundProperty));
        border.SetValue(System.Windows.Controls.Border.BorderBrushProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BorderBrushProperty));
        border.SetValue(System.Windows.Controls.Border.BorderThicknessProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BorderThicknessProperty));
        border.SetValue(System.Windows.Controls.Border.PaddingProperty, new TemplateBindingExtension(System.Windows.Controls.Control.PaddingProperty));
        var inner = new FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        inner.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(System.Windows.Controls.Control.HorizontalContentAlignmentProperty));
        inner.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(inner);
        var button = new System.Windows.Controls.Button
        {
            Content = content is string s ? Text(s.ToUpperInvariant(), 10, filled ? OnInk : Ink) : content,
            Template = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button)) { VisualTree = border },
            Background = filled ? Ink : Brushes.Transparent,
            BorderBrush = filled ? Ink : Edge,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false
        };
        button.MouseEnter += (_, _) => { if (!filled) button.Background = Hover; };
        button.MouseLeave += (_, _) => { if (!filled) button.Background = Brushes.Transparent; };
        button.Click += (_, _) => run();
        return button;
    }

    public static ResourceDictionary MenuStyle()
    {
        string Hex(Brush b) => ((SolidColorBrush)b).Color.ToString();
        var xaml = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style TargetType="ContextMenu">
    <Setter Property="OverridesDefaultStyle" Value="True"/>
    <Setter Property="HasDropShadow" Value="False"/>
    <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ContextMenu">
      <Border Background="SURFACE" BorderBrush="EDGE" BorderThickness="1" CornerRadius="14" Padding="6" MinWidth="210"><StackPanel IsItemsHost="True"/></Border>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style TargetType="MenuItem">
    <Setter Property="OverridesDefaultStyle" Value="True"/>
    <Setter Property="Foreground" Value="INK"/>
    <Setter Property="FontFamily" Value="Cascadia Mono, Consolas"/>
    <Setter Property="FontSize" Value="11.5"/>
    <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="MenuItem">
      <Grid>
        <Border x:Name="Row" Background="Transparent" CornerRadius="8" Padding="10,7">
          <DockPanel>
            <TextBlock x:Name="Arrow" DockPanel.Dock="Right" Text="›" Margin="16,0,0,0" Foreground="INK" Visibility="Collapsed"/>
            <TextBlock x:Name="Check" DockPanel.Dock="Left" Text="●" Width="16" Foreground="ACCENT" Visibility="Hidden"/>
            <ContentPresenter ContentSource="Header"/>
          </DockPanel>
        </Border>
        <Popup x:Name="PART_Popup" IsOpen="{TemplateBinding IsSubmenuOpen}" Placement="Right" AllowsTransparency="True">
          <Border Background="SURFACE" BorderBrush="EDGE" BorderThickness="1" CornerRadius="14" Padding="6" MinWidth="200">
            <ScrollViewer MaxHeight="420" VerticalScrollBarVisibility="Auto"><StackPanel IsItemsHost="True"/></ScrollViewer>
          </Border>
        </Popup>
      </Grid>
      <ControlTemplate.Triggers>
        <Trigger Property="IsHighlighted" Value="True"><Setter TargetName="Row" Property="Background" Value="HOVER"/></Trigger>
        <Trigger Property="IsChecked" Value="True"><Setter TargetName="Check" Property="Visibility" Value="Visible"/></Trigger>
        <Trigger Property="HasItems" Value="True"><Setter TargetName="Arrow" Property="Visibility" Value="Visible"/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key="{x:Static MenuItem.SeparatorStyleKey}" TargetType="Separator">
    <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Separator"><Border Height="1" Background="EDGE" Margin="8,5"/></ControlTemplate></Setter.Value></Setter>
  </Style>
</ResourceDictionary>
""".Replace("SURFACE", Hex(Surface)).Replace("EDGE", Hex(Edge)).Replace("HOVER", Hex(Hover)).Replace("ACCENT", Hex(Red)).Replace("\"INK\"", $"\"{Hex(Ink)}\"");
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(xaml);
    }
}

/// <summary>Draws theme wallpapers, and reads or sets the Windows one.</summary>
internal static class Wallpaper
{
    public static (int W, int H) Screen => ((int)Math.Round(SystemParameters.PrimaryScreenWidth * Icons.Scale), (int)Math.Round(SystemParameters.PrimaryScreenHeight * Icons.Scale));

    public static BitmapSource Render(Theme t, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var all = new Rect(0, 0, width, height);
            Color a = Theme.Parse(t.Back1), b = Theme.Parse(t.Back2);
            dc.DrawRectangle(t.Pattern == "Plain" ? Look.Solid(a) : new LinearGradientBrush(a, b, new Point(0, 0), new Point(0.6, 1)), null, all);
            var unit = height / 1000.0;
            if (t.Pattern == "Photo" && File.Exists(t.Photo) && TryLoad(t.Photo) is { } photo)
            {
                var fill = Math.Max((double)width / photo.PixelWidth, (double)height / photo.PixelHeight);
                var (w, h) = (photo.PixelWidth * fill, photo.PixelHeight * fill);
                dc.PushClip(new RectangleGeometry(all));
                dc.DrawImage(photo, new Rect((width - w) / 2, (height - h) / 2, w, h));
                dc.Pop();
            }
            if (t.Pattern == "Glow")
            {
                // Soft pools of light give the glass something to show.
                foreach (var (x, y, r, colour, alpha) in new[] { (0.18, 0.22, 0.42, t.Accent, 0.22), (0.78, 0.30, 0.50, t.Ink, 0.14), (0.52, 0.92, 0.55, t.Accent, 0.16), (0.95, 0.85, 0.35, t.Ink, 0.12) })
                {
                    var c = Theme.Parse(colour);
                    var glow = new RadialGradientBrush(Color.FromArgb((byte)(alpha * 255), c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
                    dc.DrawEllipse(glow, null, new Point(width * x, height * y), width * r / 2, width * r / 2);
                }
            }
            if (t.Pattern == "Dots")
            {
                var ink = Theme.Luminance(a) > 0.5 ? Colors.Black : Colors.White;
                var dot = Look.Solid(ink, 0.13);
                for (var y = 14 * unit; y < height; y += 28 * unit)
                for (var x = 14 * unit; x < width; x += 28 * unit)
                    dc.DrawEllipse(dot, null, new Point(x, y), 1.7 * unit, 1.7 * unit);
                var c = Theme.Parse(t.Accent);
                var glow = new RadialGradientBrush(Color.FromArgb(84, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
                dc.DrawEllipse(glow, null, new Point(width * 0.82, height * 0.18), width * 0.22, width * 0.22);
                var glow2 = new RadialGradientBrush(Color.FromArgb(62, ink.R, ink.G, ink.B), Color.FromArgb(0, ink.R, ink.G, ink.B));
                dc.DrawEllipse(glow2, null, new Point(width * 0.2, height * 0.8), width * 0.3, width * 0.3);
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // A picture Windows cannot decode leaves the plain gradient, not a DeskShelf that will not start.
    private static BitmapImage? TryLoad(string file)
    {
        try { return Load(file); }
        catch (Exception e)
        {
            Log.Write($"photo: {e.GetType().Name} {e.HResult:X8}");
            return null;
        }
    }

    private static BitmapImage Load(string file)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        image.UriSource = new Uri(file);
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>A small, heavily blurred copy; stretched back up it reads as frosted glass.</summary>
    public static BitmapSource? Frost(BitmapSource source)
    {
        try
        {
            var (sw, sh) = Screen;
            int w = Math.Max(1, sw / 8), h = Math.Max(1, sh / 8);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawImage(source, new Rect(0, 0, w, h));
            var small = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            small.Render(visual);
            var pixels = new byte[w * h * 4];
            small.CopyPixels(pixels, w * 4, 0);
            var other = new byte[pixels.Length];
            for (var pass = 0; pass < 3; pass++)
            {
                Blur(pixels, other, w, h, 4, 1, 0);
                Blur(other, pixels, w, h, 4, 0, 1);
            }
            var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
            result.Freeze();
            return result;
        }
        catch (Exception e)
        {
            Log.Write($"glass: {e.GetType().Name} {e.HResult:X8}");
            return null;
        }
    }

    private static void Blur(byte[] from, byte[] to, int w, int h, int r, int dx, int dy)
    {
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0;
            for (var k = -r; k <= r; k++)
                sum += from[(Math.Clamp(y + k * dy, 0, h - 1) * w + Math.Clamp(x + k * dx, 0, w - 1)) * 4 + c];
            to[(y * w + x) * 4 + c] = (byte)(sum / (2 * r + 1));
        }
    }

    public static void SavePng(BitmapSource image, string file)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }

    public static string Current()
    {
        var path = new System.Text.StringBuilder(520);
        return SystemParametersInfo(0x73 /* get wallpaper */, path.Capacity, path, 0) ? path.ToString() : "";
    }

    public static bool Set(string file) => SystemParametersInfo(0x14 /* set wallpaper */, 0, new System.Text.StringBuilder(file), 3);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(int action, int size, System.Text.StringBuilder value, int flags);
}
