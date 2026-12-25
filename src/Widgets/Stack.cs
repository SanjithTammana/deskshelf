using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskShelf;

internal static class WidgetStack
{
    public const string Kind = "stack";
    public const int Limit = 8;

    public static IReadOnlyList<Tile> Cards(Tile t) => t.Kind == Kind
        ? t.Cards ?? (IReadOnlyList<Tile>)Array.Empty<Tile>() : new[] { t };

    public static Tile? Shown(Tile t) => t.Cards is { Count: > 0 } cards
        ? cards[Math.Clamp(t.ActiveCard, 0, cards.Count - 1)] : null;

    private static (int W, int H)[] Choices(Tile t) => t.Kind == "apps"
        ? Array.Empty<(int, int)>() : Widgets.Find(t.Kind)?.Sizes ?? Array.Empty<(int, int)>();

    public static IEnumerable<(int W, int H)> Sizes(Tile t) => Common(Cards(t));

    private static IEnumerable<(int W, int H)> Common(IReadOnlyList<Tile> cards) =>
        cards.Count == 0 ? Array.Empty<(int, int)>() : Choices(cards[0]).Where(s => cards.All(c => Choices(c).Contains(s)));

    public static bool CanJoin(Tile from, Tile into)
    {
        if (from == into || (from.W, from.H) != (into.W, into.H)) return false;
        var cards = Cards(into).Concat(Cards(from)).ToArray();
        return cards.Length is >= 2 and <= Limit && cards.Select(c => c.Id).Distinct().Count() == cards.Length
            && Common(cards).Contains((into.W, into.H));
    }

    public static void PlaceLike(Tile t, Tile at) =>
        (t.X, t.Y, t.W, t.H, t.Page, t.Home) = (at.X, at.Y, at.W, at.H, at.Page, at.Home);

    public static Tile Make(Tile at, List<Tile> cards, Tile? shown)
    {
        if (cards.Count == 1)
        {
            PlaceLike(cards[0], at);
            return cards[0];
        }
        var stack = new Tile { Kind = Kind, Cards = cards, ActiveCard = Math.Max(0, shown is null ? -1 : cards.IndexOf(shown)) };
        if (at.Kind == Kind) stack.Id = at.Id;
        PlaceLike(stack, at);
        // The size it had on the big screen is only worth going back to if every card has it.
        if (stack.Home is [_, _, _, var wide, var tall] && !Common(cards).Contains((wide, tall))) stack.Home = null;
        SizeCards(stack);
        return stack;
    }

    public static void SizeCards(Tile stack)
    {
        if (stack.Cards is not { } cards) return;
        foreach (var card in cards) (card.W, card.H) = (stack.W, stack.H);
    }

    public static Tile? Repair(Tile stack, HashSet<string> ids)
    {
        var saved = Shown(stack);
        var cards = new List<Tile>();
        var sizes = Array.Empty<(int W, int H)>();
        foreach (var card in Cards(stack))
        {
            if (card is null || card.Kind is null or Kind or "apps") continue;
            var common = (cards.Count == 0 ? Choices(card) : sizes.Intersect(Choices(card))).ToArray();
            if (common.Length == 0) continue;
            while (string.IsNullOrWhiteSpace(card.Id) || !ids.Add(card.Id)) card.Id = new Tile().Id;
            card.Name ??= "";
            card.Apps = new();
            card.Options = (card.Options ?? new()).Where(o => o.Value is not null).ToDictionary();
            card.Blocks?.RemoveAll(b => b is null || b.Source is null || b.Piece is null || b.Text is null || b.Target is null);
            card.Cards = null;
            card.ActiveCard = 0;
            (card.X, card.Y, card.Page, card.Home) = (0, 0, 0, null);
            cards.Add(card);
            sizes = common;
            if (cards.Count == Limit) break;
        }
        if (cards.Count == 0) return null;
        (stack.W, stack.H) = sizes.MinBy(s => Math.Abs(s.W - stack.W) + Math.Abs(s.H - stack.H));
        return Make(stack, cards, saved);
    }

    public static FrameworkElement Face(Tile stack, FrameworkElement widget)
    {
        var face = new DockPanel { Background = Brushes.Transparent };
        var dots = new StackPanel { Height = 12, Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        for (var i = 0; i < Cards(stack).Count; i++)
            dots.Children.Add(new Ellipse { Width = 4, Height = 4, Margin = new Thickness(2, 0, 2, 0), Fill = i == stack.ActiveCard ? Look.Ink : Look.Faint });
        DockPanel.SetDock(dots, Dock.Bottom);
        face.Children.Add(dots);
        face.Children.Add(widget);
        return face;
    }
}
