using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace DeskShelf;

internal static class StackTests
{
    private static Tile Card(string kind = "clock", int w = 2, int h = 1) => new() { Kind = kind, W = w, H = h };

    public static void Run(Action<bool, string> check, string output)
    {
        var file = Path.Combine(output, "stacks.json");
        var bad = new Tile
        {
            Kind = WidgetStack.Kind, W = 2, H = 2, ActiveCard = int.MaxValue,
            Cards = new()
            {
                null!, new Tile { Kind = null! }, Card("missing"), new Tile { Apps = { "not a card" } },
                new Tile { Kind = WidgetStack.Kind, Cards = new() { Card("battery") } },
                new Tile { Kind = "notes", Id = "duplicate", Options = null!, Apps = null!, Blocks = new() { null! } }
            }
        };
        for (var i = 0; i < 400; i++) bad.Cards.Add(new Tile { Kind = "clock", Id = "duplicate" });
        var singleton = new Tile { Kind = WidgetStack.Kind, X = 4, Page = 1, Cards = new() { Card("notes") } };
        var board = new Board
        {
            Tiles = { bad, new Tile { Kind = WidgetStack.Kind } },
            Screens = { ["test"] = new ScreenLayout { Tiles = { singleton }, Page = 1 } }
        };
        board.Save(file);
        var loaded = Board.Load(file);
        var repaired = loaded?.Tiles.SingleOrDefault();
        var loose = loaded?.Screens["test"].Tiles.SingleOrDefault();
        check(repaired?.Cards is { Count: 8 } kept && kept[0].Kind == "notes" && kept[0].Options.Count == 0
            && kept[0].Blocks?.Count == 0 && kept.All(c => c.W == 2 && c.H == 2) && kept.Select(c => c.Id).Distinct().Count() == 8,
            "stack loading repairs missing fields, rejects invalid cards and caps 400 cards at eight");
        check(repaired?.ActiveCard == 0 && loose is { Kind: "notes", Cards: null, X: 4, Page: 1, W: 2, H: 1 },
            "missing and single-card stacks collapse on every screen, with a valid size and selected card");
        loaded!.Save(file);
        check(Board.Load(file)?.Tiles.Single().Cards?.Count == 8, "repaired stacks round-trip");

        var model = new Board();
        var window = new BoardWindow(model, file) { Simulating = true };
        try
        {
            window.Reflow(new Rect(0, 0, 1200, 760));
            var a = model.Put(Card("notes", 2, 2), 0, 0);
            var b = model.Put(Card("clock", 2, 2), 3, 0);
            var c = model.Put(Card("calendar", 2, 2), 0, 3);
            var d = model.Put(Card("notes", 2, 2), 3, 3);
            a.Options["text"] = "keep these words";
            window.SetEditing(true);
            check(window.JoinStack(b, a) && window.JoinStack(d, c), "two same-size pairs can form stacks");
            var first = model.Tiles.First(t => t.Cards?.Contains(a) == true);
            var second = model.Tiles.First(t => t.Cards?.Contains(c) == true);
            check(window.JoinStack(second, first), "dropping one stack on another flattens the cards");
            var stack = model.Tiles.Single();
            check(stack.Cards!.SequenceEqual(new[] { a, b, c, d }) && WidgetStack.Sizes(stack).SequenceEqual(new[] { (2, 2) }),
                "stack joining keeps order and resize only offers sizes common to all cards");
            check(!WidgetStack.CanJoin(Card("clock"), stack) && !WidgetStack.CanJoin(new Tile { W = 2, H = 2 }, stack),
                "mismatched sizes and app tiles cannot join");
            window.FlipStack(stack, -40);
            window.FlipStack(stack, -80);
            check(model.Page == 0 && WidgetStack.Shown(stack) == b && a.Options["text"] == "keep these words",
                "small wheel deltas accumulate while editing without turning the page or replacing card state");
            window.MoveToPage(stack, 1);
            check(stack.Page == 1 && model.Page == 1 && WidgetStack.Shown(stack) == b, "moving pages carries the active card");
            check(window.RemoveCard(stack, b), "removing a shown card keeps the other cards");
            var after = model.Tiles.Single();
            check(window.RemoveCard(after, a), "a second card can be removed before the first undo");
            window.UndoRemoval();
            window.UndoRemoval();
            check(model.Tiles.Single() == stack && stack.Cards!.Count == 4 && WidgetStack.Shown(stack) == b,
                "rapid undo restores two removals in order with the same cards");
            check(window.Unstack(stack) && model.Tiles.Count == 4 && model.Tiles.All(t => t.Cards is null),
                "unstack places four individual widgets");
            window.UndoRemoval();
            check(model.Tiles.Count == 1 && model.Tiles[0] == stack, "undo unstack removes exactly its replacement tiles");

            var at = (stack.X, stack.Y);
            window.RemoveTile(stack);
            var blocker = model.Put(Card("calendar", 2, 2), at.X, at.Y);
            blocker.Page = stack.Page;
            window.UndoRemoval();
            check(model.Tiles.Count == 2 && (stack.X, stack.Y) != at && model.Free(stack, stack.X, stack.Y, stack.W, stack.H),
                "undo finds the nearest free place when the old spot is filled");
            window.RemoveTile(stack);
            window.RemoveTile(blocker);
            window.SetEditing(false);
            window.AddPage();
            window.UndoRemoval();
            window.UndoRemoval();
            check(model.Tiles.Count == 2, "undo still brings tiles back after their page was tidied away");

            model.Tiles.Clear();
            model.Page = 0;
            var home = model.Put(Card("notes"), 0, 0);
            var alone = model.Put(Card("clock"), 0, 0);
            alone.Page = model.Page = 1;
            window.Rebuild();
            window.RemoveTile(alone);
            window.MoveToPage(home, 0); // tidies the emptied page away
            window.UndoRemoval();
            check(alone.Page == 1 && model.Page == 1 && model.Tiles.Contains(alone), "undo brings back the only tile of a page that is gone, and shows it");
            model.Tiles.Clear();
            model.Page = 0;
            window.Rebuild();

            var one = new Tile { Kind = WidgetStack.Kind, Cards = new() { Card() }, Page = model.Page, W = 2 };
            model.Tiles.Add(one);
            check(window.RemoveCard(one, one.Cards[0]) && model.Tiles.Count == 0, "removing the last card removes its shell");
            window.UndoRemoval();
            check(model.Tiles.Count == 1 && model.Tiles[0] == one, "undo restores a last-card removal only once");
            var other = model.Put(Card("notes"), 4, 0);
            window.RemoveTile(other);
            window.RemoveTile(one);
            var buttons = window.Surface.Children.OfType<Border>().Select(p => p.Child).OfType<StackPanel>()
                .SelectMany(p => p.Children.OfType<Button>()).Where(b => (b.Content as TextBlock)?.Text == "UNDO").ToList();
            if (buttons.LastOrDefault() is { } undo)
            {
                undo.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                undo.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            check(buttons.Count == 1 && model.Tiles.SequenceEqual(new[] { one }), "a double click on one toast cannot also restore the previous tile");
            window.UndoRemoval();
            check(model.Tiles.Count == 2 && model.Tiles.Contains(other), "the previous removal remains available for undo");

            var group = model.Put(new Tile { Name = "Group", Apps = { "a.lnk", "b.lnk" } }, 0, 1);
            window.Ungroup(group);
            check(model.Tiles.Count(t => t.Kind == "apps" && t.Apps.Count == 1) == 2, "ungroup places one tile per app");
            window.UndoRemoval();
            check(model.Tiles.Where(t => t.Kind == "apps").SequenceEqual(new[] { group }), "undo ungroup restores the group without keeping its singles");

            // ---- a timer nobody can see still rings ----
            var bells = 0;
            var bell = Widgets.FocusBell;
            Widgets.FocusBell = () => Interlocked.Increment(ref bells);
            model.Tiles.Clear();
            var due = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O");
            var away = model.Put(new Tile { Kind = "timer", W = 2, H = 2, Options = { ["_timerEnd"] = due } }, 0, 0);
            away.Page = 1;
            var under = new Tile { Kind = "timer", W = 2, H = 2, Options = { ["_timerEnd"] = due } };
            model.Tiles.Add(new Tile { Kind = WidgetStack.Kind, W = 2, H = 2, X = 3, Cards = new() { Card("notes", 2, 2), under } });
            window.RingTimers(DateTimeOffset.UtcNow);
            window.RingTimers(DateTimeOffset.UtcNow);
            Thread.Sleep(200);
            check(bells == 2 && away.Options.ContainsKey("_timerDone") && under.Options.ContainsKey("_timerDone"),
                $"a timer on another page or under another card rings, and once ({bells})");
            Widgets.FocusBell = bell;
        }
        finally { window.Retire(); }
    }
}
