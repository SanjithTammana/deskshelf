using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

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
        var key = own.Length > 0 ? $"{own}{w}x{h}" : $"{t.Back1}{t.Back2}{t.Accent}{t.Ink}{t.Pattern}{t.Photo}{w}x{h}";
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
        Dim = Solid(InkColor, theme.IsLight ? 0.8 : 0.55); // pale inks wash out on pale tiles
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

    public static void Aim(Brush brush, double x, double y, double width, double height, Size? monitor = null)
    {
        if (brush is ImageBrush glass) glass.Viewbox = Region(new Rect(x, y, width, height), monitor);
    }

    /// <summary>The part of the backdrop behind a rectangle of a monitor. The picture is drawn for the main
    /// screen; on a monitor of another shape it fills it and loses the edges, never stretching.</summary>
    public static Rect Region(Rect at, Size? monitor = null)
    {
        var (sw, sh) = (SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var size = monitor ?? new Size(sw, sh);
        var (picture, screen) = (sw / sh, size.Width / size.Height);
        var (w, h) = screen > picture ? (1.0, picture / screen) : (screen / picture, 1.0);
        return new Rect((1 - w) / 2 + at.X / size.Width * w, (1 - h) / 2 + at.Y / size.Height * h, at.Width / size.Width * w, at.Height / size.Height * h);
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
        button.IsEnabledChanged += (_, _) => button.Opacity = button.IsEnabled ? 1 : 0.35; // this template shows nothing by itself
        return button;
    }

    /// <summary>A slim scrollbar in the theme's colours, in place of Windows' white one.</summary>
    public static Style ScrollStyle()
    {
        var xaml = """
<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ScrollBar">
  <Setter Property="OverridesDefaultStyle" Value="True"/>
  <Setter Property="Width" Value="8"/>
  <Setter Property="MinWidth" Value="8"/>
  <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ScrollBar">
    <Track x:Name="PART_Track" IsDirectionReversed="True" Margin="2,0,0,0">
      <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType="Thumb"><Border Background="EDGE" CornerRadius="3"/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
    </Track>
  </ControlTemplate></Setter.Value></Setter>
</Style>
""".Replace("EDGE", ((SolidColorBrush)Edge).Color.ToString());
        return (Style)System.Windows.Markup.XamlReader.Parse(xaml);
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
