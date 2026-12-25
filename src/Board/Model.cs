using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeskShelf;

public sealed class Tile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Kind { get; set; } = "apps"; // "apps" or a widget id
    public string Name { get; set; } = "";
    public List<string> Apps { get; set; } = new();
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = 1;
    public int H { get; set; } = 1;
    public int Page { get; set; }
    public int[]? Home { get; set; } // x, y, page, width and height on the usual screen, while a smaller one has moved it
    public Dictionary<string, string> Options { get; set; } = new();
    public List<Block>? Blocks { get; set; } // what a widget built by hand is made of
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<Tile>? Cards { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ActiveCard { get; set; }
}

/// <summary>One piece of a hand-built widget, placed on its grid of half tiles.</summary>
public sealed class Block
{
    public string Source { get; set; } = ""; // "system", "app:<path>", "file:<name>", "button" or "text"
    public string Piece { get; set; } = "";  // which part of that source
    public string Text { get; set; } = "";   // the words of a text or button block
    public string Target { get; set; } = ""; // what a button opens: chosen by the person, in the builder
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = 1;
    public int H { get; set; } = 1;
    public override string ToString() => $"{Source}|{Piece}|{Text}|{Target}|{X},{Y},{W},{H}";
}

/// <summary>The layout of one monitor other than the main one.</summary>
public sealed class ScreenLayout
{
    public string Model { get; set; } = ""; // the monitor's make and model, to find it again on another socket
    public bool Off { get; set; }           // the person does not want DeskShelf on it
    public bool Seen { get; set; }          // it has been set up once
    public int Page { get; set; }
    public List<Tile> Tiles { get; set; } = new();
}

/// <summary>Our own record of what sits where. User shortcuts are never moved or rewritten.</summary>
public sealed class Board
{
    public const string NewGroup = "New";

    public List<Tile> Tiles { get; set; } = new();
    public HashSet<string> Seen { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Theme Theme { get; set; } = new();
    public List<Theme> MyThemes { get; set; } = new();
    public MatchState Match { get; set; } = new();
    public List<string> PinsToRestore { get; set; } = new(); // the arguments of pins an uninstall removed
    private ConcurrentDictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Names of Store apps. There is one list, the main board's, read from more than one thread.</summary>
    public ConcurrentDictionary<string, string> Names { get => _owner?._names ?? _names; set { if (_owner is null) _names = value; } }
    public HashSet<string> Installed { get; set; } = new(StringComparer.OrdinalIgnoreCase); // app ids already known
    public List<string> Newest { get; set; } = new(); // apps installed lately, newest first

    private int _page;
    private ScreenLayout? _layout; // set when this is the board of another monitor

    /// <summary>The page on screen.</summary>
    public int Page
    {
        get => _layout?.Page ?? _page;
        set { if (_layout is null) _page = value; else _layout.Page = value; }
    }

    public Dictionary<string, ScreenLayout> Screens { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The main board, which owns the theme, the settings and the file.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Board Root => _owner ?? this;
    private Board? _owner;

    /// <summary>Every tile on every monitor, plugged in or not.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IEnumerable<Tile> AllTiles => Root.Tiles.Concat(Root.Screens.Values.SelectMany(s => s.Tiles));

    /// <summary>Another monitor's layout, as a board that can be worked on like this one.</summary>
    public Board View(string display) => new() { _owner = Root, _layout = Root.Screens[display], Tiles = Root.Screens[display].Tiles };

    /// <summary>How many pages there are: up to the last one with something on it, or the one shown.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int Pages => Math.Max(Page, Tiles.Count == 0 ? 0 : Tiles.Max(t => t.Page)) + 1;

    public const int MostPages = 12;

    private object?[]? _pageMarks;

    internal object MarkPage(int page)
    {
        _pageMarks ??= new object?[MostPages];
        return _pageMarks[page] ??= new object();
    }

    internal int PageOf(object mark)
    {
        var page = _pageMarks is null ? -1 : Array.IndexOf(_pageMarks, mark);
        return page < Pages ? page : -1;
    }

    internal void ForgetMissingPages()
    {
        if (_pageMarks is not null && Pages < MostPages) Array.Clear(_pageMarks, Pages, MostPages - Pages);
    }

    /// <summary>Drops pages with nothing on them, keeping the person on the page they were looking at.</summary>
    public bool Compact()
    {
        var used = Tiles.Select(t => t.Page).Distinct().OrderBy(p => p).ToList();
        if (_pageMarks is { } marks)
        {
            var kept = new object?[MostPages];
            if (used.Count == 0) kept[0] = marks[0];
            else for (var i = 0; i < used.Count; i++) kept[i] = marks[used[i]];
            _pageMarks = kept;
        }
        var shown = Math.Max(0, used.Count(p => p <= Page) - 1);
        var changed = shown != Page;
        foreach (var t in Tiles)
        {
            var at = used.IndexOf(t.Page);
            changed |= at != t.Page;
            t.Page = at;
        }
        Page = shown;
        return changed;
    }

    [System.Text.Json.Serialization.JsonIgnore] public int Columns = 12;
    [System.Text.Json.Serialization.JsonIgnore] public int Rows = 8;

    public bool Free(Tile tile, int x, int y, int w, int h) =>
        x >= 0 && y >= 0 && x + w <= Columns && y + h <= Rows &&
        !Tiles.Any(o => o != tile && o.Page == tile.Page && x < o.X + o.W && o.X < x + w && y < o.Y + o.H && o.Y < y + h);

    public (int X, int Y)? Nearest(Tile tile, double fx, double fy)
    {
        (int, int)? best = null;
        var distance = double.MaxValue;
        for (var x = 0; x < Columns; x++)
        for (var y = 0; y < Rows; y++)
        {
            var d = (x - fx) * (x - fx) + (y - fy) * (y - fy);
            if (d < distance && Free(tile, x, y, tile.W, tile.H)) (distance, best) = (d, (x, y));
        }
        return best;
    }

    /// <summary>Moves a tile to the nearest free spot on its page, else on a later page, else an earlier
    /// one. A tile larger than the screen is shrunk to it. False only when every page is full.</summary>
    public bool Settle(Tile tile, double fx, double fy)
    {
        var (wide, tall) = (tile.W, tile.H);
        (tile.W, tile.H) = (Math.Min(tile.W, Math.Max(1, Columns)), Math.Min(tile.H, Math.Max(1, Rows)));
        var first = Math.Clamp(tile.Page, 0, MostPages - 1);
        for (var n = 0; n < MostPages; n++)
        {
            tile.Page = (first + n) % MostPages;
            if (Nearest(tile, fx, fy) is var (x, y)) { (tile.X, tile.Y) = (x, y); return true; }
        }
        (tile.Page, tile.W, tile.H) = (first, wide, tall); // nowhere to go: it is not made smaller for nothing
        return false;
    }

    /// <summary>Adds a tile where there is room, so tiles never stack.</summary>
    public Tile Put(Tile tile, double fx, double fy)
    {
        if (!Settle(tile, fx, fy)) // a new tile with nowhere to go is still kept to the size of the screen
            (tile.X, tile.Y, tile.W, tile.H) = (0, 0, Math.Min(tile.W, Math.Max(1, Columns)), Math.Min(tile.H, Math.Max(1, Rows)));
        Tiles.Add(tile);
        return tile;
    }

    public void Merge(Tile from, Tile into)
    {
        if (into.Name.Length == 0) into.Name = Guess(into.Apps.Concat(from.Apps));
        into.Apps.AddRange(from.Apps.Except(into.Apps).ToList());
        Tiles.Remove(from);
    }

    public void Take(Tile tile, string app)
    {
        tile.Apps.Remove(app);
        if (tile.Apps.Count == 0) Tiles.Remove(tile);
        else if (tile.Apps.Count == 1) (tile.W, tile.H, tile.Name) = (1, 1, "");
    }

    // A version number in a shortcut's name changes on update; the app is still the same one.
    public static string Stem(string path) =>
        IsStore(path)
            ? Labels.GetValueOrDefault(path, "App")
            : Regex.Replace(Path.GetFileNameWithoutExtension(path), @"\s+v?\d+(\.\d+)+$", "");

    public static ConcurrentDictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase);
    public const string StorePrefix = "shell:AppsFolder\\";
    public static bool IsStore(string path) => path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
    public static bool Exists(string path) => IsStore(path) ? !Gone.Contains(path) : File.Exists(path) || Directory.Exists(path);

    /// <summary>Store apps on the board that Start no longer lists. Kept in the layout in case they return.</summary>
    public static HashSet<string> Gone = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Places apps installed since last time. The first call only takes note of what is there.</summary>
    public bool Discover(IReadOnlyList<(string Name, string Id)> installed)
    {
        if (installed.Count == 0) return false;
        var first = Installed.Count == 0;
        var present = installed.Select(a => StorePrefix + a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = AllTiles.SelectMany(t => t.Apps).Where(a => IsStore(a) && !present.Contains(a)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = !gone.SetEquals(Gone);
        Gone = gone;
        foreach (var (name, id) in installed)
        {
            if (!Installed.Add(id)) continue;
            changed = true;
            if (first || Regex.IsMatch(name, "uninstall|readme|help|website|documentation|license|release notes", RegexOptions.IgnoreCase)) continue;
            var path = StorePrefix + id;
            Newest.Remove(path);
            Newest.Insert(0, path);
            Names[path] = name;
            if (Newest.Count > 10) Newest.RemoveAt(Newest.Count - 1);
            if (AllTiles.Any(t => t.Apps.Any(a => Stem(a).Equals(name, StringComparison.OrdinalIgnoreCase)))) continue;
            Names[path] = name;
            Inbox(path);
        }
        return changed;
    }

    public void Inbox(string path)
    {
        var inbox = Tiles.FirstOrDefault(t => t.Name == NewGroup);
        if (inbox is null) Put(new Tile { Name = NewGroup, Apps = { path } }, 4, 0);
        else inbox.Apps.Add(path);
    }

    /// <summary>Routes shortcuts that appeared since last time. Returns true when anything changed.</summary>
    public bool Route(IReadOnlyList<string> shortcuts)
    {
        var changed = false;
        foreach (var path in shortcuts.Where(p => !Seen.Contains(p)).ToList())
        {
            Seen.Add(path);
            changed = true;

            // An updated app replaces its old, now missing, shortcut where it already sits.
            var replaced = false;
            foreach (var tile in AllTiles)
            {
                var i = tile.Apps.FindIndex(a => !Exists(a) && Stem(a).Equals(Stem(path), StringComparison.OrdinalIgnoreCase));
                if (i >= 0) { tile.Apps[i] = path; replaced = true; }
            }
            // Already on the board, perhaps as the Start menu's entry for the same app.
            if (replaced || AllTiles.Any(t => t.Apps.Any(a => Stem(a).Equals(Stem(path), StringComparison.OrdinalIgnoreCase)))) continue;
            Inbox(path);
        }
        return changed;
    }

    private static string Guess(IEnumerable<string> apps)
    {
        var names = apps.Select(Stem).ToList();
        if (names.All(IsIde)) return "IDEs";
        return names.All(n => n.StartsWith("Google")) ? "Google" : "Group";
    }

    private static bool IsIde(string name) =>
        Regex.IsMatch(name, "IntelliJ|PyCharm|Antigravity|Visual Studio|GitHub Desktop|Unsloth");

    /// <summary>First run: group what obviously belongs together, leave the rest as single tiles.</summary>
    public static Board Seed(IReadOnlyList<string> shortcuts)
    {
        var board = new Board();
        foreach (var s in shortcuts) board.Seen.Add(s);
        var ides = shortcuts.Where(s => IsIde(Stem(s))).ToList();
        var google = shortcuts.Where(s => Stem(s).StartsWith("Google")).ToList();

        board.Put(new Tile { Kind = "clock", W = 2 }, 4, 0);
        if (ides.Count > 0) board.Put(new Tile { Name = "IDEs", Apps = ides }, 4, 1);
        if (google.Count > 0) board.Put(new Tile { Name = "Google", Apps = google, W = 2, H = 2 }, 6, 0);
        var n = 0;
        foreach (var s in shortcuts.Except(ides).Except(google))
        {
            board.Put(new Tile { Apps = { s } }, 4 + n % 4, 3 + n / 4);
            n++;
        }
        return board;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Board? Load(string file)
    {
        if (!File.Exists(file)) return File.Exists(file + ".bak") ? Read(file + ".bak") : null; // removed or quarantined
        return Read(file) ?? Read(file + ".bak"); // the copy from before the last save
    }

    private static Board? Read(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            var board = JsonSerializer.Deserialize<Board>(File.ReadAllText(file), Json);
            if (board is not null)
            {
                board.Repair();
                board.Seen = new HashSet<string>(board.Seen, StringComparer.OrdinalIgnoreCase);
                board.Installed = new HashSet<string>(board.Installed, StringComparer.OrdinalIgnoreCase);
                board.Names = new ConcurrentDictionary<string, string>(board.Names, StringComparer.OrdinalIgnoreCase);
                board.Uses = new Dictionary<string, int>(board.Uses, StringComparer.OrdinalIgnoreCase);
            }
            return board;
        }
        catch (JsonException)
        {
            File.Copy(file, file + ".bad", true);
            return null;
        }
    }

    public bool Hinted { get; set; } // told once how to start editing
    public Dictionary<string, int> Uses { get; set; } = new(StringComparer.OrdinalIgnoreCase); // launches, to rank search

    /// <summary>What was there before a theme preview began; the file keeps this until "Keep".</summary>
    [System.Text.Json.Serialization.JsonIgnore] public (Theme Theme, List<Theme> Mine, bool[] Toggles)? Held;

    public (Theme Theme, List<Theme> Mine, bool[] Toggles) Snapshot() =>
        (Theme, MyThemes.ToList(), new[] { Match.Wallpaper, Match.HideIcons, Match.Colors, Match.TaskbarIcons, Match.TaskbarColor, Match.Startup });

    public void Restore((Theme Theme, List<Theme> Mine, bool[] Toggles) was)
    {
        (Theme, MyThemes) = (was.Theme, was.Mine.ToList());
        var t = was.Toggles;
        (Match.Wallpaper, Match.HideIcons, Match.Colors, Match.TaskbarIcons, Match.TaskbarColor, Match.Startup) = (t[0], t[1], t[2], t[3], t[4], t[5]);
    }

    // Values no DeskShelf would write (hand edits, another version) are put back in range.
    private void Repair(HashSet<string>? ids = null)
    {
        Tiles ??= new();
        ids ??= Tiles.Concat(Screens?.Values.SelectMany(s => s?.Tiles ?? new()) ?? Enumerable.Empty<Tile>())
            .Where(t => !string.IsNullOrWhiteSpace(t?.Id)).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        Seen ??= new();
        Installed ??= new();
        Names ??= new(StringComparer.OrdinalIgnoreCase);
        PinsToRestore ??= new();
        Newest ??= new();
        Newest.RemoveAll(p => p is null);
        foreach (var tile in Tiles.Concat(Screens?.Values.SelectMany(s => s?.Tiles ?? new()) ?? Enumerable.Empty<Tile>()))
        {
            tile?.Blocks?.RemoveAll(b => b is null || b.Source is null || b.Piece is null || b.Text is null || b.Target is null);
        }
        Uses ??= new();
        MyThemes ??= new();
        MyThemes.RemoveAll(t => t is null);
        Theme ??= new();
        Match ??= new();
        Tiles.RemoveAll(t => t is null);
        foreach (var t in Tiles)
        {
            t.Id ??= Guid.NewGuid().ToString("N")[..8];
            t.Kind ??= "apps";
            t.Name ??= "";
            t.Apps = (t.Apps ?? new()).Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
            t.Options = (t.Options ?? new()).Where(o => o.Value is not null).ToDictionary();
            (t.W, t.H) = (Math.Clamp(t.W, 1, 6), Math.Clamp(t.H, 1, 5));
            (t.X, t.Y) = (Math.Clamp(t.X, 0, 200), Math.Clamp(t.Y, 0, 200));
            t.Page = Math.Clamp(t.Page, 0, MostPages - 1);
            if (t.Home is { Length: < 2 }) t.Home = null;
        }
        for (var i = Tiles.Count - 1; i >= 0; i--)
        {
            var t = Tiles[i];
            if (t.Kind == WidgetStack.Kind)
            {
                if (WidgetStack.Repair(t, ids) is { } repaired) Tiles[i] = repaired;
                else Tiles.RemoveAt(i);
            }
            else
            {
                t.Cards = null;
                t.ActiveCard = 0;
            }
        }
        Tiles.RemoveAll(t => t.Kind == "apps" && t.Apps.Count == 0);
        Page = Math.Clamp(Page, 0, Tiles.Count == 0 ? 0 : Tiles.Max(t => t.Page));

        Screens = new Dictionary<string, ScreenLayout>((Screens ?? new()).Where(s => s.Value is not null), StringComparer.Ordinal);
        foreach (var layout in Screens.Values)
        {
            layout.Model ??= "";
            var view = new Board { Tiles = layout.Tiles ?? new(), Page = layout.Page };
            view.Repair(ids); // the same rules as for the main screen's tiles
            (layout.Tiles, layout.Page) = (view.Tiles, view.Page);
        }
    }

    public void Save(string file)
    {
        if (_owner is not null) { _owner.Save(file); return; }
        if (Held is not { } held) { Write(file); return; }
        var shown = Snapshot();
        Restore(held);
        Write(file);
        Restore(shown);
    }

    // Written beside the old one and swapped in, so a crash or power cut cannot leave half a layout.
    private void Write(string file)
    {
        var fresh = file + ".new";
        File.WriteAllText(fresh, JsonSerializer.Serialize(this, Json));
        if (File.Exists(file)) File.Replace(fresh, file, file + ".bak");
        else File.Move(fresh, file);
    }

    public static List<string> Shortcuts() =>
        new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory }
            .SelectMany(f => FilesIn(Environment.GetFolderPath(f)))
            .Where(IsShortcut)
            .OrderBy(Path.GetFileNameWithoutExtension, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    // A Desktop that is missing or cut off (OneDrive, a locked-down PC) must not stop the app from starting.
    private static string[] FilesIn(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetFiles(folder) : Array.Empty<string>(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    public static bool IsShortcut(string p) =>
        p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".url", StringComparison.OrdinalIgnoreCase);
}
