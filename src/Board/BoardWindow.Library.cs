using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>Themes and widgets from elsewhere: the community library, a clipboard, a picture.</summary>
internal sealed partial class BoardWindow
{
    internal static Func<string> ReadClipboard = () =>
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
        catch (System.Runtime.InteropServices.ExternalException) { return ""; } // another program holds it
    };

    internal static Action<string> WriteClipboard = text =>
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException e) { Log.Write($"clipboard: {e.HResult:X8}"); }
    };

    private string _libraryType = "theme", _libraryNote = "";
    private List<Listed>? _library;
    private Shared? _chosen;
    private Theme? _pictured; // from a picture on this computer, which a shared theme could not name
    private int _picked; // the latest choice wins over one that is slower to arrive

    public void ShowLibrary(string type)
    {
        // Themes belong to the main screen; a widget goes to the screen it was asked for on.
        if (type == "theme" && _display is not null && Screens is { } all) { all.Main.ShowLibrary(type); return; }
        (_libraryType, _libraryNote, _library, _chosen, _pictured) = (type, "Looking in the library…", null, null, null);
        Sheet(LibraryPanel);
        _ = LoadLibrary();
    }

    private async Task LoadLibrary()
    {
        var mine = _asked;
        List<Listed>? items = null;
        var problem = "";
        try { (items, problem) = await Library.Browse(); }
        catch (Exception e)
        {
            Log.Write($"library: {e.GetType().Name} {e.HResult:X8}");
            problem = "The library could not be reached.";
        }
        if (mine != _asked) return; // closed, or another panel, meanwhile
        _library = items?.Where(i => i.Type == _libraryType).ToList();
        _libraryNote = _library is null ? problem : _library.Count == 0 ? "Nothing there yet." : "";
        ShowOverlay();
    }

    internal async Task Choose(Listed listed)
    {
        var (mine, panel) = (++_picked, _asked);
        Shared? item = null;
        var problem = "";
        try { (item, problem) = await Library.Get(listed); }
        catch (Exception e)
        {
            Log.Write($"library: {e.GetType().Name} {e.HResult:X8}");
            problem = "The item could not be fetched.";
        }
        if (mine != _picked || panel != _asked) return;
        (_chosen, _pictured, _libraryNote) = (item, null, item is null ? $"{listed.Name} was turned away: {problem}" : "");
        ShowOverlay();
    }

    internal void PasteShared()
    {
        _picked++;
        var text = ReadClipboard().Trim();
        // Assistants often wrap their answer in a code block.
        if (text.StartsWith("```", StringComparison.Ordinal) && text.IndexOf('\n') is var line and > 0)
        {
            text = text[(line + 1)..];
            if (text.LastIndexOf("```", StringComparison.Ordinal) is var end and >= 0) text = text[..end];
        }
        var (item, problem) = text.Length == 0 ? (null, "there is no text on the clipboard") : Library.Read(text.Trim());
        (_chosen, _pictured) = (item, null);
        _libraryNote = item is null ? $"Not added: {problem}" : "";
        if (item is not null && item.Type != _libraryType)
        {
            (_libraryType, _library) = (item.Type, null); // the list behind it is of the other kind
            _ = LoadLibrary();
        }
        ShowOverlay();
    }

    internal async Task FromPicture(string path)
    {
        var (mine, panel) = (++_picked, _asked);
        _libraryNote = "Reading the picture…";
        ShowOverlay();
        var theme = await Task.Run(() => Palette.FromFile(path));
        if (mine != _picked || panel != _asked) return;
        (_chosen, _pictured) = (null, theme);
        _libraryNote = theme is null ? "That picture could not be read." : "";
        ShowOverlay();
    }

    private (string, FrameworkElement, FrameworkElement?) LibraryPanel()
    {
        var themes = _libraryType == "theme";
        var body = new StackPanel { Width = 384 };
        TextBlock Words(string text, double size = 10, Brush? colour = null)
        {
            var line = Look.Text(text, size, colour ?? Look.Dim);
            (line.TextWrapping, line.Margin) = (TextWrapping.Wrap, new Thickness(0, 0, 0, 8));
            return line;
        }
        WrapPanel Buttons(params (string Text, Action Run)[] all)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (var (text, run) in all)
            {
                var button = Look.Button(text, run, radius: 12);
                button.Margin = new Thickness(0, 0, 8, 8);
                row.Children.Add(button);
            }
            return row;
        }

        var ways = new List<(string, Action)> { ("Paste from clipboard", PasteShared), ("Copy instructions for your AI", CopyShareRequest) };
        if (themes) ways.Add(("From a picture…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp" };
            if (dialog.ShowDialog(this) == true) _ = FromPicture(dialog.FileName);
        }));
        body.Children.Add(Buttons(ways.ToArray()));
        if (_libraryNote.Length > 0) body.Children.Add(Words(_libraryNote, 11, Look.Ink));

        if (_chosen is { } item) body.Children.Add(Preview(item));
        if (_pictured is { } pictured)
        {
            body.Children.Add(Swatch(pictured));
            body.Children.Add(Buttons(("Use this theme", () => AddTheme(pictured))));
        }

        if (_library is { Count: > 0 })
        {
            body.Children.Add(Words(themes ? "THEMES BY THE COMMUNITY" : "WIDGETS BY THE COMMUNITY", 9));
            foreach (var listed in _library)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var see = Look.Button("See", () => _ = Choose(listed), radius: 9);
                DockPanel.SetDock(see, Dock.Right);
                row.Children.Add(see);
                row.Children.Add(Look.Text($"{listed.Name}  ·  {listed.Author}", 11));
                body.Children.Add(row);
            }
        }
        return (themes ? "Theme library" : "Widget library", body, null);
    }

    // What is shown before anything is added: the thing itself, and everything it would open or read.
    private FrameworkElement Preview(Shared item)
    {
        var box = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        void Line(string text, double size = 10, Brush? colour = null)
        {
            var line = Look.Text(text, size, colour ?? Look.Dim);
            (line.TextWrapping, line.Margin) = (TextWrapping.Wrap, new Thickness(0, 0, 0, 4));
            box.Children.Add(line);
        }
        Line($"{item.Name}  ·  {item.Author}", 12, Look.Ink);
        if (item.Description.Length > 0) Line(item.Description);
        if (item.Theme is { } theme)
        {
            box.Children.Add(Swatch(theme));
            box.Children.Add(Add("Use this theme", () => AddTheme(theme)));
            return box;
        }
        var blocks = Blocks(item);
        var sample = Look.Panel();
        (sample.Width, sample.Height, sample.Background) = (Size(item.W), Size(item.H), Look.Surface);
        var widget = Widgets.Build(new Tile { Kind = "custom", W = item.W, H = item.H, Blocks = blocks }, () => { });
        widget.IsHitTestVisible = false;
        sample.Child = widget;
        box.Children.Add(new Viewbox { Width = 360, Height = 150, Child = sample, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(0, 4, 0, 8) });
        // The address stands on its own line, with none of the contributor's words beside it.
        foreach (var url in item.Blocks.Where(b => b.Source == "button").Select(b => b.Url).Distinct()) Line($"A button opens {url}");
        foreach (var app in item.Blocks.Where(b => b.Source == "app").Select(b => b.App).Distinct(StringComparer.OrdinalIgnoreCase))
            Line($"Shows what this computer knows about {app}: what it has open, recent files and projects, and its use. Nothing is sent");
        box.Children.Add(Add("Add widget", () => AddWidget("custom", item.W, item.H, new() { ["name"] = item.Name }, blocks)));
        return box;

        static Button Add(string text, Action run)
        {
            var button = Look.Button(text, run, filled: true, radius: 14);
            (button.HorizontalAlignment, button.Margin) = (HorizontalAlignment.Left, new Thickness(0, 4, 0, 0));
            return button;
        }
    }

    private static FrameworkElement Swatch(Theme t)
    {
        var sample = new Grid { Width = 360, Height = 90, Margin = new Thickness(0, 4, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        sample.Children.Add(new Border { CornerRadius = new CornerRadius(14), Background = new LinearGradientBrush(Theme.Parse(t.Back1), Theme.Parse(t.Back2), 60) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var words in new[] { "Aa", "12:40", "●" })
        {
            var text = Look.Text(words, 16, Look.Solid(Theme.Parse(words == "●" ? t.Accent : t.Ink)));
            (text.HorizontalAlignment, text.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
            row.Children.Add(new Border { Width = 80, Height = 54, CornerRadius = new CornerRadius(12), Margin = new Thickness(6, 0, 6, 0), Background = Look.Solid(Theme.Parse(t.Tile), 0.94), Child = text });
        }
        sample.Children.Add(row);
        return sample;
    }

    internal void AddTheme(Theme theme)
    {
        // Themes are the main screen's: another screen's board has no list of its own to keep one in.
        if (_display is not null && Screens is { } all) { CloseOverlay(); all.Main.AddTheme(theme); return; }
        var made = theme with { Custom = true, Name = FreeName(theme.Name) };
        ShowThemes(); // with Keep and Cancel, as for any other change of look; notes what Cancel goes back to
        Board.MyThemes.Add(made);
        SetTheme(made with { });
    }

    /// <summary>A shared widget's blocks as this computer's: an app is found by name, or said to be missing.</summary>
    internal List<Block> Blocks(Shared item) => item.Blocks.Select(b =>
    {
        var block = new Block { X = b.X, Y = b.Y, W = b.W, H = b.H, Piece = b.Piece };
        switch (b.Source)
        {
            case "system": block.Source = Sources.System; break;
            case "text": (block.Source, block.Text) = (Sources.Text, b.Text); break;
            case "button": (block.Source, block.Text, block.Target) = (Sources.Button, b.Text, b.Url); break;
            default:
                var app = (Apps.Latest ?? new()).FirstOrDefault(a => a.Name.Equals(b.App, StringComparison.OrdinalIgnoreCase));
                if (app == default) (block.Source, block.Piece, block.Text) = (Sources.Text, "", $"{b.App} is not installed");
                else
                {
                    var path = Board.StorePrefix + app.Id;
                    Board.Names.TryAdd(path, app.Name);
                    block.Source = Sources.App + path;
                }
                break;
        }
        return block;
    }).ToList();

    /// <summary>Instructions to paste into whatever assistant the person uses. DeskShelf has no AI account of its own.</summary>
    internal void CopyShareRequest()
    {
        var shape = _libraryType == "theme"
            ? """
              {"format":1,"type":"theme","name":"Short name","author":"me","theme":{"tile":"#101012","ink":"#F2F2F2","accent":"#D71921","back1":"#3A3B40","back2":"#141416","pattern":"Glow","glass":0.34,"recolor":true}}

              tile is the card colour, ink the text and icons on it (they must contrast clearly), accent a highlight,
              back1 and back2 the wallpaper from top to bottom. pattern is Dots, Glow or Plain. glass is 0 (solid) to 0.8.
              """
            : $$"""
              {"format":1,"type":"widget","name":"Short name","author":"me","size":[2,2],"blocks":[{"source":"system","piece":"stat:cpu","x":0,"y":0,"w":2,"h":2},{"source":"button","text":"Docs","url":"https://example.com","x":2,"y":0,"w":2,"h":2}]}

              size is one of {{string.Join(" ", Widgets.Find("custom")!.Sizes.Select(s => $"[{s.W},{s.H}]"))}}. Blocks sit on a grid of twice that, without overlapping.
              source "system" takes piece: {{string.Join(", ", Library.SystemPieces)}}.
              source "app" takes app (a program's name) and piece: {{string.Join(", ", Library.AppPieces)}}.
              source "text" takes text. source "button" takes text and an https url.
              """;
        WriteClipboard($"Make a DeskShelf {_libraryType} for me. Reply with only one JSON object in exactly this form, with no other keys:\n\n{shape}\n\nWhat I want: ");
        _libraryNote = "Copied. Paste it to your assistant, say what you want, then copy its answer and choose Paste from clipboard.";
        ShowOverlay();
    }

    private const string ShareHint = "Copied. To share it, add it to gallery/ in the DeskShelf repository and open a pull request.";

    internal void ShareTheme()
    {
        WriteClipboard(Library.Write(Board.Theme, "Your name here"));
        Notify(ShareHint);
    }

    internal void ShareWidget(Tile t)
    {
        // What is shared is what is on show: pieces with no place at this size stay here.
        var shown = t.Kind != "custom" ? t : new Tile
        {
            Kind = t.Kind, W = t.W, H = t.H, Options = t.Options,
            Blocks = Widgets.Seated(t).Select(p =>
            {
                var b = Copy(p.Block);
                (b.X, b.Y, b.W, b.H) = (p.At.X, p.At.Y, p.At.Width, p.At.Height);
                return b;
            }).ToList()
        };
        var (json, problem) = Library.Write(shown, Widgets.Option(t, "name", "My widget"), "Your name here", path => Board.Names.GetValueOrDefault(path) ?? Board.Stem(path));
        if (json is not null) WriteClipboard(json);
        Notify(json is null ? problem : ShareHint);
    }
}
