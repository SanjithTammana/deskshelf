using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskShelf;

internal sealed partial class BoardWindow
{
    private FrameworkElement StackFace(Tile stack)
    {
        WidgetStack.SizeCards(stack);
        return WidgetStack.Shown(stack) is { } card ? WidgetStack.Face(stack, Widget(card)) : new Grid();
    }

    private bool KeepsWidget(Tile tile) => Board.Tiles.Any(t => t == tile || t.Cards?.Contains(tile) == true);

    private Tile? StackTargetAt(Tile moving, Point at) => StackPartners(moving).FirstOrDefault(t => t.Page == Board.Page
        && Math.Abs(at.X - Centre(t).X) < Size(t.W) / 2 - 16 && Math.Abs(at.Y - Centre(t).Y) < Size(t.H) / 2 - 16);

    private void StackWheel(Tile stack, MouseWheelEventArgs e)
    {
        if (stack.Kind != WidgetStack.Kind) return;
        e.Handled = true;
        if (!Editing)
            for (var node = e.OriginalSource as DependencyObject; node is Visual; node = VisualTreeHelper.GetParent(node))
                if (node is ScrollViewer) return;
        FlipStack(stack, e.Delta);
    }

    private Tile? _wheeledStack;
    private double _stackWheel;
    private long _flippedAt;

    internal void FlipStack(Tile stack, int delta)
    {
        if (_tile is not null || _overlay is not null || stack.Page != Board.Page || !Board.Tiles.Contains(stack)
            || stack.Cards is not { Count: > 1 } cards || delta == 0) return;
        if (_wheeledStack != stack) (_wheeledStack, _stackWheel, _flippedAt) = (stack, 0, 0);
        var now = Environment.TickCount64;
        if (now - _flippedAt < 180 && _flippedAt != 0) return;
        if (Math.Sign(_stackWheel) != Math.Sign(delta)) _stackWheel = 0;
        _stackWheel += delta;
        if (Math.Abs(_stackWheel) < 100) return;
        stack.ActiveCard = (stack.ActiveCard - Math.Sign(_stackWheel) + cards.Count) % cards.Count;
        (_stackWheel, _flippedAt) = (0, now);
        if (_views.TryGetValue(stack, out var view) && view.Child is Grid grid && grid.Children.Count > 0)
        {
            var face = StackFace(stack);
            face.IsHitTestVisible = !Editing;
            grid.Children.RemoveAt(0);
            grid.Children.Insert(0, face);
        }
        Changed();
    }

    internal bool JoinStack(Tile from, Tile into)
    {
        if (!Board.Tiles.Contains(from) || !Board.Tiles.Contains(into) || from.Page != into.Page
            || !WidgetStack.CanJoin(from, into)) return false;
        var stack = WidgetStack.Make(into, WidgetStack.Cards(into).Concat(WidgetStack.Cards(from)).ToList(),
            WidgetStack.Shown(into) ?? into);
        Board.Tiles[Board.Tiles.IndexOf(into)] = stack;
        Board.Tiles.Remove(from);
        FinishRemoval();
        return true;
    }

    private IEnumerable<Tile> StackPartners(Tile into) => Board.Tiles.Where(t => t.Page == into.Page && WidgetStack.CanJoin(t, into));

    private void WidgetEntries(ContextMenu menu, Tile tile)
    {
        var stacked = tile.Kind == WidgetStack.Kind;
        var card = stacked ? WidgetStack.Shown(tile) : tile;
        if (card is null || Widgets.Find(card.Kind) is not { } kind) return;
        MenuItem Item(ItemsControl parent, string text, Action? run = null, bool check = false)
        {
            var item = new MenuItem { Header = text, IsChecked = check };
            if (run is not null) item.Click += (_, _) =>
            {
                if (Board.Tiles.Contains(tile) && (!stacked || tile.Cards?.Contains(card) == true)) run();
            };
            parent.Items.Add(item);
            return item;
        }

        var sizes = Item(menu, "Size");
        foreach (var (w, h) in stacked ? WidgetStack.Sizes(tile) : kind.Sizes)
            Item(sizes, $"{w} × {h}", () =>
            {
                if (stacked && !WidgetStack.Sizes(tile).Contains((w, h))) return;
                if (!Resize(tile, w, h)) Notify("Not enough room there. Move the widget first.");
                else Changed();
            }, tile.W == w && tile.H == h);
        if (sizes.Items.Count == 0) menu.Items.Remove(sizes);

        void Choice(string title, string key, string fallback, params string[] values)
        {
            var parent = Item(menu, title);
            foreach (var value in values)
                Item(parent, value, () => { card.Options[key] = value; Fill(tile); Changed(); }, Widgets.Option(card, key, fallback) == value);
        }
        if (card.Kind == "clock")
        {
            Choice("Face", "face", tile.W == 1 && tile.H == 1 ? "Analog" : "Dots", "Dots", "Digital", "Analog");
            Choice("Hours", "hours", "24", "12", "24");
        }
        if (card.Kind == "custom" && !stacked) Item(menu, "Edit widget…", () => BuildWidget(card));
        if (card.Kind == "custom") Item(menu, "Copy to share", () => ShareWidget(card));
        if (card.Kind == "weather") Item(menu, "Choose city…", () => ChooseCity(card));
        if (card.Kind == "agenda") Item(menu, "Calendar…", () => ChooseCalendar(card));
        if (card.Kind == "bluetooth") Item(menu, "Add or remove devices…", ShowDevices);
        foreach (var (text, run) in Widgets.Menu(card, () => { Rebuild(); Changed(); })) Item(menu, text, run);

        var partners = StackPartners(tile).ToList();
        if (partners.Count > 0)
        {
            var stack = Item(menu, "Stack with");
            foreach (var other in partners)
                Item(stack, $"{BluetoothDevices.Clean(TileWords(other))} ({other.X + 1}, {other.Y + 1})", () => JoinStack(other, tile));
        }
        if (stacked)
        {
            Item(menu, "Unstack", () => Unstack(tile));
            Item(menu, "Remove this card", () => RemoveCard(tile, card));
        }
        Item(menu, stacked ? "Remove stack" : "Remove widget", () => RemoveTile(tile));
    }

    internal bool RemoveCard(Tile stack, Tile card)
    {
        if (!Board.Tiles.Contains(stack) || stack.Cards is not { } cards || !cards.Contains(card)) return false;
        var before = Remember(stack, TileWords(card));
        var remaining = cards.Where(c => c != card).ToList();
        if (remaining.Count == 0) Board.Tiles.Remove(stack);
        else
        {
            var shown = WidgetStack.Shown(stack);
            if (shown == card) shown = remaining[Math.Min(cards.IndexOf(card), remaining.Count - 1)];
            var next = WidgetStack.Make(stack, remaining, shown);
            Board.Tiles[Board.Tiles.IndexOf(stack)] = next;
            before.Keep(next);
        }
        Offer(before);
        return true;
    }

    internal bool Unstack(Tile stack)
    {
        if (!Board.Tiles.Contains(stack) || stack.Cards is not { Count: > 0 } cards) return false;
        var rooms = cards.Select(_ => new Tile { Page = stack.Page, W = stack.W, H = stack.H }).ToList();
        return SplitTile(stack, rooms, (room, i) =>
        {
            WidgetStack.PlaceLike(cards[i], room);
            return cards[i];
        });
    }

    internal void Ungroup(Tile group)
    {
        var singles = group.Apps.Select(app => new Tile { Page = group.Page, Apps = { app } }).ToList();
        SplitTile(group, singles, (tile, _) => tile);
    }

    private bool SplitTile(Tile tile, List<Tile> rooms, Func<Tile, int, Tile> make)
    {
        var index = Board.Tiles.IndexOf(tile);
        if (index < 0) return false;
        var before = Remember(tile, TileWords(tile));
        Board.Tiles.RemoveAt(index);
        var placed = 0;
        foreach (var room in rooms)
        {
            if (!Board.Settle(room, tile.X, tile.Y))
            {
                Board.Tiles.RemoveRange(index, placed);
                Board.Tiles.Insert(index, tile);
                Notify("There is no room to split this tile.");
                return false;
            }
            Board.Tiles.Insert(index + placed++, room);
        }
        for (var i = 0; i < rooms.Count; i++)
        {
            var made = make(rooms[i], i);
            Board.Tiles[index + i] = made;
            before.Keep(made);
        }
        Offer(before);
        return true;
    }

    internal void RemoveTile(Tile tile)
    {
        if (!Board.Tiles.Contains(tile)) return;
        var before = Remember(tile, TileWords(tile));
        Board.Tiles.Remove(tile);
        Offer(before);
    }

    private void RemoveApp(Tile tile, string app)
    {
        if (!Board.Tiles.Contains(tile) || !tile.Apps.Contains(app)) return;
        var before = Remember(tile, Board.Stem(app));
        var index = Board.Tiles.IndexOf(tile);
        var rest = new Tile { Id = tile.Id, Name = tile.Name, Apps = tile.Apps.ToList(), Options = tile.Options };
        WidgetStack.PlaceLike(rest, tile);
        Board.Tiles[index] = rest;
        Board.Take(rest, app);
        if (rest.Apps.Count > 0) before.Keep(rest);
        Offer(before);
    }

    private static string TileWords(Tile t) => !string.IsNullOrWhiteSpace(t.Name) ? t.Name : t.Kind switch
    {
        WidgetStack.Kind => "stack",
        "apps" => t.Apps.Count == 1 ? Board.Stem(t.Apps[0]) : "group",
        _ => Widgets.Find(t.Kind)?.Title ?? "widget"
    };

    private sealed class Removal(Tile tile, object page, string? screen, string words)
    {
        public readonly Tile Tile = tile;
        public readonly object Page = page;
        public readonly string? Screen = screen;
        public readonly string Words = BluetoothDevices.Clean(words);
        public readonly long Until = Environment.TickCount64 + 8000;
        public readonly List<(Tile Tile, string[] Apps, Tile[]? Cards)> Replacements = new();

        public void Keep(Tile next) => Replacements.Add((next, next.Apps.ToArray(), next.Cards?.ToArray()));
    }

    private readonly List<Removal> _removals = new();
    private DispatcherTimer? _removalClock;
    private Border? _removalNote;
    private string? RemovalScreen => (_display ?? _main)?.Id;

    /// <summary>Removed tiles that Undo can still bring back: their taskbar pins stay until it cannot.</summary>
    internal IEnumerable<string> Undoable => _removals.Where(r => r.Until > Environment.TickCount64)
        .SelectMany(r => (r.Tile.Cards ?? new()).Prepend(r.Tile)).Select(t => t.Id);

    private Removal Remember(Tile tile, string words) => new(tile, Board.MarkPage(tile.Page), RemovalScreen, words);

    private void FinishRemoval()
    {
        Rebuild();
        Changed();
    }

    private void Offer(Removal removal)
    {
        _removals.Add(removal);
        if (_removals.Count > 32) _removals.RemoveAt(0);
        if (_removalClock is null)
        {
            _removalClock = new DispatcherTimer();
            _removalClock.Tick += (_, _) => ShowRemoval();
            // Closed inside the undo window, the removal stands: say so, or its pin is never dropped.
            Closed += (_, _) => { _removalClock.Stop(); _removals.Clear(); _removalNote = null; Saved?.Invoke(); };
        }
        FinishRemoval();
        ShowRemoval();
    }

    private void PlaceRemoval()
    {
        if (_removalNote is not { } note) return;
        note.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(note, Math.Max(8, (Width - note.DesiredSize.Width) / 2));
        Canvas.SetTop(note, 64);
        Panel.SetZIndex(note, 91);
        _canvas.Children.Add(note);
    }

    private void ShowRemoval()
    {
        _removalClock?.Stop();
        if (_removalNote is not null) _canvas.Children.Remove(_removalNote);
        _removalNote = null;
        var now = Environment.TickCount64;
        if (_removals.RemoveAll(r => r.Until <= now) > 0) Changed(); // now their pins can go
        if (_removals.Count == 0) return;
        var last = _removals[^1];
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var label = Look.Text($"Removed {last.Words} —", 11);
        label.MaxWidth = Math.Clamp(Width - 100, 60, 340);
        row.Children.Add(label);
        var undo = Look.Button("Undo", () => UndoRemoval(last));
        undo.Margin = new Thickness(8, 0, 0, 0);
        row.Children.Add(undo);
        _removalNote = Look.Panel(14);
        _removalNote.Padding = new Thickness(10, 5, 5, 5);
        _removalNote.Child = row;
        PlaceRemoval();
        _removalClock!.Interval = TimeSpan.FromMilliseconds(Math.Max(1, last.Until - now));
        _removalClock.Start();
    }

    internal void UndoRemoval()
    {
        if (_removals.Count > 0) UndoRemoval(_removals[^1]);
    }

    private void UndoRemoval(Removal removal)
    {
        if (_removals.Count == 0 || _removals[^1] != removal) return;
        _removals.RemoveAt(_removals.Count - 1);
        if (removal.Until > Environment.TickCount64)
        {
            if (RestoreRemoval(removal)) FinishRemoval();
            else { Notify("There is no place to undo that removal."); Changed(); }
        }
        ShowRemoval();
    }

    private bool RestoreRemoval(Removal removal)
    {
        if (removal.Screen != RemovalScreen) return false;
        // Its page may be gone, left empty by this very removal: then it comes back on a new one at the end.
        var page = Board.PageOf(removal.Page) is var kept and >= 0 ? kept : Board.Pages;
        var replaced = removal.Replacements.Select(r => r.Tile).ToHashSet();
        foreach (var (next, apps, cards) in removal.Replacements)
        {
            if (!Board.Tiles.Contains(next) || !apps.SequenceEqual(next.Apps)
                || (cards is null ? next.Cards is not null : next.Cards is null || !cards.SequenceEqual(next.Cards))) return false;
        }
        var tile = removal.Tile;
        var ids = (tile.Cards ?? new()).Prepend(tile).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        if (Board.AllTiles.Where(t => !replaced.Contains(t)).Any(t => ids.Contains(t.Id) || t.Cards?.Any(c => ids.Contains(c.Id)) == true)) return false;
        if (tile.Kind == "apps" && Board.Tiles.Any(t => !replaced.Contains(t) && t.Kind == "apps"
            && t.Apps.Intersect(tile.Apps, StringComparer.OrdinalIgnoreCase).Any())) return false;

        // Find a place as if the split tiles were already gone, but keep them if the old tile will not fit.
        var room = new Board { Columns = Board.Columns, Rows = Board.Rows, Tiles = Board.Tiles.Where(t => !replaced.Contains(t)).ToList() };
        var probe = new Tile { W = tile.W, H = tile.H };
        foreach (var candidate in Enumerable.Range(0, Math.Min(Board.Pages + 1, Board.MostPages)).OrderBy(p => Math.Abs(p - page)).ThenByDescending(p => p))
        {
            probe.Page = candidate;
            if (room.Nearest(probe, tile.X, tile.Y) is not var (x, y)) continue;
            Board.Tiles.RemoveAll(replaced.Contains);
            (tile.X, tile.Y, tile.Page, tile.Home) = (x, y, candidate, null);
            Board.Tiles.Add(tile);
            Board.Page = candidate; // shown, so that it is seen to be back
            return true;
        }
        return false;
    }
}
