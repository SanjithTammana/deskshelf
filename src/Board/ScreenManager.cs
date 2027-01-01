namespace DeskShelf;

/// <summary>
/// A board for every other monitor. The main screen's layout follows whichever monitor is the main one;
/// each other monitor has its own, kept while it is unplugged and picked up again when it returns.
/// </summary>
internal sealed class ScreenManager
{
    private readonly BoardWindow _main;
    private readonly Func<IReadOnlyList<Display>> _connected;
    private readonly Dictionary<string, BoardWindow> _windows = new(StringComparer.Ordinal);
    private IReadOnlyList<Display> _displays = Array.Empty<Display>();
    private (Theme Theme, bool Applied, bool Wallpaper) _look;
    private HashSet<string> _known;

    /// <summary>Tiles that are on no screen any more, so their pins can go.</summary>
    public Action<IReadOnlyList<string>>? Removed;

    public ScreenManager(BoardWindow main, Func<IReadOnlyList<Display>> connected)
    {
        (_main, _connected) = (main, connected);
        _known = Ids();
        _look = Looks();
        main.Screens = this;
        main.Rebuilt += FollowLook;
        main.Saved += Notice;
    }

    private Board Board => _main.Board;

    public BoardWindow Main => _main;

    public IEnumerable<BoardWindow> Others => _windows.Values;

    public BoardWindow? On(string display) => _windows.GetValueOrDefault(display);

    /// <summary>The connected monitors besides the main one, numbered from 2.</summary>
    public IReadOnlyList<(int Number, Display Display, bool On)> Extra =>
        _displays.Where(d => !d.Primary).Select((d, i) => (i + 2, d, !(Board.Screens.GetValueOrDefault(d.Id)?.Off ?? false))).ToList();

    /// <summary>Opens, moves and closes boards to match the monitors that are there now.</summary>
    public void Sync()
    {
        _displays = _connected();
        var extra = _displays.Where(d => !d.Primary && d.Work.Width > 0).ToList();
        var changed = false;
        foreach (var d in extra.Where(d => !Board.Screens.ContainsKey(d.Id)))
        {
            // The same monitor on another socket keeps its layout.
            var elsewhere = Board.Screens.FirstOrDefault(s => s.Value.Model == d.Model && extra.All(c => c.Id != s.Key)).Key;
            if (elsewhere is not null && Board.Screens.Remove(elsewhere, out var moved)) Board.Screens[d.Id] = moved;
            else Board.Screens[d.Id] = new ScreenLayout { Model = d.Model };
            changed = true;
        }

        foreach (var (id, window) in _windows.ToList())
        {
            if (extra.Any(d => d.Id == id) && !Board.Screens[id].Off) continue;
            window.Retire();
            _windows.Remove(id);
        }

        foreach (var d in extra.Where(d => !Board.Screens[d.Id].Off))
        {
            if (_windows.TryGetValue(d.Id, out var open)) { open.MoveTo(d); continue; }
            var window = new BoardWindow(Board.View(d.Id), _main.LayoutFile, d) { Simulating = _main.Simulating, Screens = this };
            window.Saved += Notice;
            window.PinRequested = _main.PinRequested;
            window.OpenControlRequested = _main.OpenControlRequested;
            window.MatchRequested = _main.MatchRequested;
            window.RestoreRequested = _main.RestoreRequested;
            _windows[d.Id] = window;
            window.Show();
            var layout = Board.Screens[d.Id];
            if (!layout.Seen)
            {
                layout.Seen = changed = true;
                if (window.Board.Tiles.Count == 0)
                {
                    window.AddWidget("clock", 2, 1);
                    window.Notify("DeskSpace is on this screen too. Right-click for widgets, apps, or to turn it off here.");
                }
            }
        }
        if (changed) Save();
    }

    /// <summary>Puts DeskShelf on a monitor, or takes it off. Its layout stays either way.</summary>
    public void Turn(string display, bool on)
    {
        if (!Board.Screens.TryGetValue(display, out var layout)) return;
        layout.Off = !on;
        Save();
        Sync();
    }

    /// <summary>The screens a tile on this board could move to, by name.</summary>
    public IEnumerable<(string Name, BoardWindow Window)> Elsewhere(BoardWindow from)
    {
        if (from != _main) yield return ("Main screen", _main);
        foreach (var (number, display, _) in Extra)
            if (On(display.Id) is { } window && window != from) yield return ($"Screen {number}", window);
    }

    public void Send(Tile tile, BoardWindow from, BoardWindow to)
    {
        // The menu that asked may have been opened before a monitor was unplugged.
        bool Here(BoardWindow window) => window == _main || _windows.ContainsValue(window);
        if (!Here(from) || !Here(to) || !from.Board.Tiles.Contains(tile)) return;
        var room = new Tile { W = tile.W, H = tile.H, Page = to.Board.Page };
        if (to.Board.Nearest(room, tile.X, tile.Y) is null) { from.Notify("There is no room on that screen's page."); return; }
        from.Board.Tiles.Remove(tile);
        (tile.Page, tile.Home) = (to.Board.Page, null);
        to.Board.Put(tile, tile.X, tile.Y);
        from.Rebuild();
        to.Rebuild();
        Save();
    }

    /// <summary>Tiles kept for monitors that are not connected.</summary>
    public int Away => Board.Screens.Where(s => _displays.All(d => d.Primary || d.Id != s.Key)).Sum(s => s.Value.Tiles.Count(t => t.Kind == "apps"));

    /// <summary>Brings the apps of unplugged monitors to the main screen. Their widgets stay for their return.</summary>
    public void BringHere()
    {
        foreach (var (id, layout) in Board.Screens.Where(s => _displays.All(d => d.Primary || d.Id != s.Key)).ToList())
            foreach (var tile in layout.Tiles.Where(t => t.Kind == "apps").ToList())
            {
                layout.Tiles.Remove(tile);
                (tile.Page, tile.Home) = (Board.Page, null);
                Board.Put(tile, tile.X, tile.Y);
            }
        _main.Rebuild();
        Save();
    }

    private void Save()
    {
        if (!_main.Simulating) Board.Save(_main.LayoutFile);
        Notice();
    }

    private HashSet<string> Ids() => Board.AllTiles.Select(t => t.Id)
        .Concat(_windows.Values.Prepend(_main).SelectMany(w => w.Undoable)).ToHashSet(StringComparer.Ordinal);

    private void Notice()
    {
        var now = Ids();
        var gone = _known.Where(id => !now.Contains(id)).ToList();
        _known = now;
        if (gone.Count > 0) Removed?.Invoke(gone);
    }

    private (Theme, bool, bool) Looks() => (Look.Theme, Board.Match.Applied, Board.Match.Wallpaper);

    // A theme picked, previewed or cancelled on the main screen shows on the others too.
    private void FollowLook()
    {
        var now = Looks();
        if (now == _look) return;
        _look = now;
        foreach (var window in _windows.Values) window.Redraw();
    }
}
