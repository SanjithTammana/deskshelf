using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DeskShelf;

internal static class FocusTests
{
    public static async Task Run(Action<bool, string> check, string output)
    {
        var original = (Widgets.FocusNow, Widgets.CountdownToday, Widgets.FocusBell, SearchWindow.CopyAnswer);
        var culture = CultureInfo.CurrentCulture;
        var now = new DateTimeOffset(2028, 2, 28, 22, 30, 0, TimeSpan.Zero);
        var today = new DateOnly(2028, 2, 28);
        var rings = 0;
        var copied = "";
        Widgets.FocusNow = () => now;
        Widgets.CountdownToday = () => today;
        Widgets.FocusBell = () => { Interlocked.Increment(ref rings); throw new InvalidOperationException("no sound device"); };
        SearchWindow.CopyAnswer = value => copied = value;
        var host = new Window { ShowInTaskbar = false, ShowActivated = false, Width = 490, Height = 410 };
        host.Show();
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var examples = new (string Query, string Answer)[]
            {
                ("12*7", "84"), ("(3+4)/2", "3.5"), ("15% of 80", "12"), ("70 f in c", "21.1111111111111 c"),
                ("5 km in miles", "3.10685596118667 miles"), ("-2^2 + 2^3^2", "508"),
                ("2^-2", "0.25"), ("1e-7 + .5", "0.5000001"), ("0 c in f", "32 f")
            };
            foreach (var (query, answer) in examples)
                check(SearchMath.Answer(query) == answer, $"focus search calculates {query} invariantly ({SearchMath.Answer(query)})");
            foreach (var query in new[] { null, "", "7", "7zip", "vs code", "3d viewer", "12+X", "1,5*2", "(1+2", "1/(2-2)",
                "1e309*2", "2^99999999999999", "(-2)^0.5", "5 km in c", "2*.e7", "3*2\0", new string('(', 120) + "2*3",
                new string('(', 20_000) + "3+4" + new string(')', 20_000), new string('9', 220) + "^99999999999" })
                check(SearchMath.Answer(query) is null, $"focus search declines malformed or hostile input of length {query?.Length ?? 0}");

            var apps = new[] { "Visual Studio Code", "7-Zip", "3D Viewer" }.Select(name => new Found(name, "app", null, () => { })).ToList();
            var search = new SearchWindow(apps, "12*7") { ShowActivated = false };
            search.Show();
            foreach (var (query, index) in new[] { ("vs code", 0), ("7zip", 1), ("3d viewer", 2) })
            {
                search.Typed = query;
                check(search.Results.FirstOrDefault() == apps[index], $"focus search keeps the app result for {query}");
            }
            search.Typed = "(3+4)/2";
            KeyOn(search, Key.Enter);
            search.Accept(0);
            check(copied == "3.5", "focus search Enter copies the displayed answer");

            foreach (var kind in new[] { "timer", "countdown", "reminders" })
            foreach (var (w, h) in Widgets.Find(kind)!.Sizes)
            {
                var t = new Tile { Kind = kind, W = w, H = h };
                t.Options["_timerEnd"] = "bad date";
                t.Options["_timerLeft"] = "-99000";
                t.Options["_timerMinutes"] = "999";
                t.Options["countName"] = new string('x', 59) + "😀\u202E\n" + new string('y', 501);
                t.Options["countDate"] = "2027-02-29";
                t.Options["_reminders"] = "[null,{\"Text\":null},";
                t.Options["_reminderUndo"] = "42";
                var widget = Widgets.Build(t, () => { });
                CheckLayout(widget, t, check);
                if (kind == "countdown")
                {
                    check(Words(widget).Contains("Set a date") && !Words(widget).Contains('\u202E'), "focus countdown handles a corrupt date and hostile name");
                    Press(widget, "Edit");
                    CheckLayout(widget, t, check);
                }
                if (kind == "timer") check(Words(widget).Contains("25:00"), "focus timer handles corrupt state");
                if (kind == "reminders") check(Words(widget).Contains("No reminders"), "focus reminders handles invalid stored JSON");
            }

            var timer = new Tile { Kind = "timer", W = 1, H = 1 };
            var face = Widgets.Build(timer, () => { });
            Press(face, "5");
            Press(face, "Start");
            check(timer.Options.GetValueOrDefault("_timerEnd") == "2028-02-28T22:35:00.0000000+00:00", "focus timer saves an absolute UTC deadline");
            var other = Widgets.Build(new Tile { Kind = "timer" }, () => { });
            now = now.AddSeconds(91);
            face = Widgets.Build(timer, () => { });
            host.Content = face;
            await Task.Delay(40);
            check(Words(face).Contains("03:29") && Words(other).Contains("25:00"), "focus timer survives reconstruction and leaves a second timer alone");
            Tick(face);
            now = now.AddHours(-1);
            Tick(face);
            check(Words(face).Contains("03:29"), "focus timer rebases its deadline when the wall clock goes back");
            Press(face, "Pause");
            now = now.AddMinutes(30);
            Tick(face);
            check(Words(face).Contains("03:29") && !timer.Options.ContainsKey("_timerEnd"), "focus timer stays paused across a wall-clock jump");
            Press(face, "Resume");
            Press(face, "Reset");
            Press(face, "Sure?");
            check(timer.Options.ContainsKey("_timerEnd"), "focus timer reset rejects a double click");
            await Task.Delay(Widgets.SureAfter + 30);
            Press(face, "Sure?");
            check(!timer.Options.ContainsKey("_timerEnd") && Words(face).Contains("05:00"), "focus timer resets after confirmation");

            Widgets.Menu(timer, () => { }).Single().Run();
            face = Widgets.Build(timer, () => { });
            host.Content = face;
            await Task.Delay(40);
            Press(face, "Start");
            now = now.AddMinutes(40);
            Tick(face);
            check(Words(face).Contains("Break ready") && ReferenceEquals(((Border)face).Background, Look.Faint), "focus timer flashes and offers a break after missed ticks");
            Tick(face);
            await Task.Delay(80);
            check(rings == 1, "focus timer notification is attempted once even if the sound device throws");
            Press(face, "Start");
            host.Content = null;
            await Task.Delay(40);
            now = now.AddMinutes(10);
            await Task.Delay(250);
            check(timer.Options.ContainsKey("_timerEnd") && rings == 1, "focus timer stops updating when unloaded");
            face = Widgets.Build(timer, () => { });
            host.Content = face;
            await Task.Delay(80);
            check(Words(face).Contains("Work ready") && rings == 2, "focus timer finishes an expired break when restored");

            var countdown = new Tile { Kind = "countdown" };
            Widgets.Menu(countdown, () => { }).Single().Run();
            face = Widgets.Build(countdown, () => { });
            var edit = All<TextBox>(face).ToArray();
            edit[0].Text = "Leap\u202E day";
            edit[1].Text = "2027-02-29";
            Press(face, "Save");
            check(!countdown.Options.ContainsKey("countDate"), "focus countdown rejects a non-leap February 29");
            face = Widgets.Build(countdown, () => { });
            edit = All<TextBox>(face).ToArray();
            check(edit[0].Text == "Leap\u202E day" && edit[1].Text == "2027-02-29", "focus countdown retains both fields through a redraw");
            edit[1].Text = "2028-02-29";
            Press(face, "Save");
            check(Words(face).Contains("1 day") && Words(face).Contains("Leap day"), "focus countdown saves and sanitizes a leap-day event");
            host.Content = face;
            await Task.Delay(40);
            today = today.AddDays(1);
            Tick(face);
            check(Words(face).Contains("Today"), "focus countdown updates at the target date");
            today = today.AddDays(1);
            Tick(face);
            check(Words(face).Contains("1 day ago"), "focus countdown marks a past date");
            today = today.AddDays(-2);
            Tick(face);
            check(Words(face).Contains("1 day") && !Words(face).Contains("ago"), "focus countdown follows the calendar back across midnight");

            var reminders = new Tile { Kind = "reminders", W = 2, H = 2 };
            reminders.Options["_reminders"] = JsonSerializer.Serialize(Enumerable.Range(0, 400).Select(i => new { Text = $"Item {i}" }));
            face = Widgets.Build(reminders, () => { });
            host.Content = face;
            await Task.Delay(40);
            All<TextBox>(face).Single().Text = new string('a', 498) + "😀";
            face = Widgets.Build(reminders, () => { });
            host.Content = face;
            await Task.Delay(40);
            var draft = All<TextBox>(face).Single();
            check(draft.Text.Length == 500 && char.IsSurrogatePair(draft.Text, 498), "focus reminders preserves a 500-character draft across reconstruction");
            KeyOn(draft, Key.Enter);
            KeyOn(draft, Key.Enter);
            var rows = All<CheckBox>(face).ToArray();
            check(rows.Length == 401 && ((TextBlock)rows[^1].Content).Text.Length == 500 && draft.Text == "",
                "focus reminders Enter adds a long item once to hundreds of rows");
            Check(rows[1], true);
            Check(rows[1], false);
            Check(rows[2], true);
            Tick(face);
            check(rows[2].Visibility == Visibility.Visible, "focus reminders holds checked rows for a moment");
            host.Content = null;
            await Task.Delay(40);
            now = now.AddSeconds(2);
            Check(rows[0], true);
            var before = reminders.Options["_reminders"];
            await Task.Delay(260);
            check(before == reminders.Options["_reminders"] && !reminders.Options.ContainsKey("_reminderUndo"), "focus reminders removal and stale input stop after unload");
            face = Widgets.Build(reminders, () => { });
            host.Content = face;
            await Task.Delay(50);
            var visible = All<CheckBox>(face).Where(row => row.Visibility == Visibility.Visible).ToList();
            check(visible.Count == 400 && visible.Any(row => ((TextBlock)row.Content).Text == "Item 1")
                && visible.All(row => ((TextBlock)row.Content).Text != "Item 2"), "focus reminders removes only the checked item after a redraw");
            Press(face, "Undo");
            Press(face, "Undo");
            check(((TextBlock)All<CheckBox>(face).ElementAt(2).Content).Text == "Item 2" && All<CheckBox>(face).Count() == 401,
                "focus reminders undoes a removal once at its original position");
        }
        finally
        {
            host.Close();
            (Widgets.FocusNow, Widgets.CountdownToday, Widgets.FocusBell, SearchWindow.CopyAnswer) = original;
            CultureInfo.CurrentCulture = culture;
        }
    }

    private static void CheckLayout(FrameworkElement root, Tile tile, Action<bool, string> check)
    {
        var size = new Size(tile.W * Look.Cell + (tile.W - 1) * Look.Gap, tile.H * Look.Cell + (tile.H - 1) * Look.Gap);
        root.Measure(size);
        root.Arrange(new Rect(size));
        var inside = new Rect(root.RenderSize);
        var controls = All<System.Windows.Controls.Control>(root).Where(c => (c is Button or TextBox) && c.RenderSize.Height > 0);
        check(controls.Any() && controls.All(c => c.RenderSize.Width > 0 && c.RenderSize.Height > 0 &&
            inside.Contains(c.TransformToAncestor(root).TransformBounds(new Rect(c.RenderSize)))),
            $"focus {tile.Kind} controls fit at {tile.W}x{tile.H}");
    }

    private static void KeyOn(UIElement control, Key key)
    {
        if (PresentationSource.FromVisual(control) is { } source)
            control.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static void Tick(FrameworkElement root) => root.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
    private static string Words(DependencyObject root) => string.Join("|", All<TextBlock>(root).Select(t => t.Text));

    private static void Press(DependencyObject root, string text) =>
        All<Button>(root).First(b => b.Content is TextBlock label && label.Text == text)
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Check(CheckBox row, bool value)
    {
        row.IsChecked = value;
        row.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T match) yield return match;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var matchChild in All<T>(child)) yield return matchChild;
    }
}
