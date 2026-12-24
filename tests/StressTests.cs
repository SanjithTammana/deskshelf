using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>Every widget, at every size, given the worst that can reach it.</summary>
internal static class StressTests
{
    public static async Task Run(Action<bool, string> check, string output, string editor)
    {
        var log = Path.Combine(Paths.Data, "deskshelf.log");
        int Faults() => File.Exists(log) ? File.ReadLines(log).Count(l => l.Contains("unhandled") || l.Contains("widget:") || l.Contains("agenda:")) : 0;
        var faults = Faults();
        var feeds = (Feed.Fetch, Feed.Now);
        var real = (AppProbe.Windows, AppProbe.Recent);
        (AppProbe.Windows, AppProbe.Recent) = (() => new(), (_, _) => new()); // nothing of the person's is read
        var radio = (BluetoothDevices.Read, BluetoothDevices.Turn, BluetoothDevices.Search, BluetoothDevices.Pair, BluetoothDevices.Remove);
        var on = true;
        var turned = new List<bool>();
        var removed = new List<string>();
        var devices = new List<BtDevice> { new("a", "Headphones", true, 15), new("b", new string('K', 200), false, null) };
        BluetoothDevices.Read = () => Task.FromResult(new BtState(on, devices));
        BluetoothDevices.Turn = to => { on = to; turned.Add(to); return Task.FromResult(true); };
        var searching = 0;
        BluetoothDevices.Search = tell =>
        {
            searching++;
            tell(new BtDevice[] { new("new", "Speaker", false, null) });
            return new Stop(() => searching--);
        };
        string? answered = "nothing asked";
        BluetoothDevices.Pair = async (_, ask, _) => (answered = await ask(new BtAsk(BtStep.MatchPin, "123456"))) is not null;
        BluetoothDevices.Remove = device => { removed.Add(device.Id); return Task.FromResult(true); };
        Directory.CreateDirectory(WidgetFile.Folder);

        // ---- widget files another program could write ----
        var files = new Dictionary<string, string>
        {
            ["empty"] = "", ["half"] = "{ \"title\": \"Bui", ["list"] = "[]", ["number"] = "7", ["nothing"] = "null",
            ["nulls"] = "{\"title\":null,\"value\":null,\"rows\":null,\"timeline\":null}",
            ["odd-rows"] = "{\"rows\":[1,null,{},[],{\"label\":5,\"progress\":\"half\"}]}",
            ["huge-progress"] = "{\"rows\":[{\"label\":\"a\",\"progress\":1e999},{\"label\":\"b\",\"progress\":-1e999}]}",
            ["half-character"] = "{\"title\":\"\\ud800\",\"value\":\"ok\",\"rows\":[{\"label\":\"\\udc00\"}]}",
            ["long"] = "{\"title\":\"" + new string('W', 5000) + "\",\"value\":\"" + new string('9', 5000) + "\"}",
            ["too-big"] = "{\"title\":\"" + new string('x', 70_000) + "\"}",
            ["bad-dates"] = "{\"timeline\":[{\"date\":\"soon\"},{\"date\":\"9999-99-99\"},5,null]}",
            ["local-link"] = "{\"title\":\"t\",\"link\":\"file:///C:/Windows/System32/calc.exe\"}"
        };
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(WidgetFile.Folder, name + ".json"), text);
        var threw = new List<string>();
        foreach (var name in files.Keys)
            try { AppContent.FromFile(name + ".json", DateTime.Now); }
            catch (Exception e) { threw.Add($"{name}: {e.GetType().Name}"); }
        check(threw.Count == 0, $"no widget file makes reading it fail ({string.Join(", ", threw)})");
        check(AppContent.FromFile("local-link.json", DateTime.Now)!.Tap is null && AppContent.FromFile(@"..\..\board.json", DateTime.Now) is null,
            "a widget file opens no local program and is read from its own folder only");

        // ---- weather replies and calendars that are not what they should be ----
        foreach (var reply in new[] { "", "{}", "[]", "null", "<html>", "{\"current\":{\"temperature_2m\":null,\"weather_code\":1},\"daily\":{\"time\":[]}}",
                     "{\"current\":{\"temperature_2m\":1,\"weather_code\":1},\"daily\":{\"time\":[\"x\"],\"weather_code\":[],\"temperature_2m_max\":[],\"temperature_2m_min\":[]}}" })
            if (Widgets.ReadForecast(reply) is not null) threw.Add("forecast from " + reply);
        check(threw.Count == 0, $"a weather reply without figures is no forecast ({string.Join(", ", threw)})");

        var rules = new[]
        {
            "FREQ=DAILY;INTERVAL=1000000", "FREQ=MONTHLY;INTERVAL=1000;COUNT=5;BYMONTHDAY=31", "FREQ=YEARLY;BYMONTH=13,0,-4", "FREQ=WEEKLY;BYDAY=XX,,99MO",
            "FREQ=MONTHLY;BYSETPOS=400;BYDAY=MO", "FREQ=YEARLY;BYDAY=-53SU;COUNT=999999999", "FREQ=DAILY;UNTIL=banana", "FREQ=;;;=", "FREQ=SECONDLY"
        };
        var random = new Random(7);
        var alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789:;=,\"\\ -\r\n\t";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var start in new[] { "16010101T000000", "20200229T235959Z", "29991231T230000" })
            foreach (var rule in rules)
                try { Ics.Read($"BEGIN:VEVENT\nDTSTART:{start}\nDURATION:P99999999W\nRRULE:{rule}\nEXDATE:{start}\nEND:VEVENT", DateTime.Today, DateTime.Today.AddDays(14)); }
                catch (Exception e) { threw.Add($"{start} {rule}: {e.GetType().Name}"); }
        for (var i = 0; i < 400; i++)
        {
            var junk = new StringBuilder("BEGIN:VEVENT\nDTSTART:20260101T100000\n");
            for (var n = random.Next(200); n > 0; n--) junk.Append(alphabet[random.Next(alphabet.Length)]);
            junk.Append("\nRRULE:FREQ=DAILY\nEND:VEVENT");
            try { Ics.Read(junk.ToString(), DateTime.Today, DateTime.Today.AddDays(14)); }
            catch (Exception e) { threw.Add($"junk {i}: {e.GetType().Name}"); }
        }
        check(threw.Count == 0 && clock.Elapsed.TotalSeconds < 30, $"hostile calendars are read in time without failing ({clock.Elapsed.TotalSeconds:F1} s; {string.Join(", ", threw.Take(4))})");

        // ---- every widget at every size, with settings that make no sense ----
        var junkOptions = new[]
        {
            new Dictionary<string, string>(),
            new()
            {
                ["face"] = "?", ["hours"] = "banana", ["sort"] = "", ["text"] = new string('n', 100_000), ["lat"] = "NaN", ["lon"] = "1e400", ["city"] = new string('C', 500),
                ["unit"] = "K", ["source"] = "not a sealed link", ["app"] = @"Z:\gone\nothing.exe", ["file"] = @"..\..\nothing"
            },
            new() { ["face"] = "Digital", ["hours"] = "12", ["lat"] = "51.5", ["lon"] = "-0.1", ["app"] = editor, ["file"] = "half-character.json",
                ["source"] = Widgets.Seal(Path.Combine(output, "no-such.ics")) },
            new() { ["face"] = "Analog", ["app"] = "", ["file"] = "long.json", ["source"] = Widgets.Seal("https://example.invalid/cal.ics") }
        };
        Feed.Fetch = _ => Task.FromResult("not what anyone expected");
        Feed.Forget();
        var blocks = new List<Block>
        {
            new() { Source = Sources.System, Piece = "stat:nope", X = -5, Y = -5, W = -1, H = 0 },
            new() { Source = "", Piece = "", X = 1000, Y = 1000, W = 1000, H = 1000 },
            new() { Source = Sources.Button, Piece = Sources.Button, Target = @"Z:\gone.exe", Text = new string('b', 2000), W = 2, H = 2 },
            new() { Source = Sources.Text, Piece = Sources.Text, Text = "" },
            new() { Source = Sources.App + @"Z:\gone.exe", Piece = "list", W = 8, H = 8 },
            new() { Source = Sources.File + "vanished.json", Piece = "headline", W = 2, H = 2 },
            new() { Source = Sources.File + "half-character.json", Piece = "list", W = 4, H = 4 }
        };
        var wall = new WrapPanel();
        var built = 0;
        foreach (var kind in Widgets.All)
            foreach (var (w, h) in kind.Sizes)
                foreach (var options in junkOptions)
                {
                    var tile = new Tile { Kind = kind.Id, W = w, H = h, Options = new(options), Blocks = kind.Id == "custom" ? blocks : null };
                    try
                    {
                        wall.Children.Add(new Border { Width = w * 104, Height = h * 104, Child = Widgets.Build(tile, () => { }, () => { }) });
                        built++;
                    }
                    catch (Exception e) { threw.Add($"{kind.Id} {w}x{h}: {e.GetType().Name}"); }
                }
        var stage = new Window { Content = new ScrollViewer { Content = wall }, Width = 900, Height = 600, ShowInTaskbar = false, ShowActivated = false, Background = Brushes.Black };
        stage.Show();
        await Task.Delay(8000); // several refreshes of everything
        check(threw.Count == 0 && built == Widgets.All.Sum(k => k.Sizes.Length) * junkOptions.Length, $"every widget builds at every size from any settings ({built}; {string.Join(", ", threw.Take(4))})");
        check(Faults() == faults, $"and keeps refreshing without a fault ({Faults() - faults} logged)");
        stage.Content = null; // taken off the screen: the timers stop
        stage.Close();

        // ---- staleness ----
        Feed.Forget();
        var at = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Feed.Now = () => at;
        var online = true;
        Feed.Fetch = _ => online ? Task.FromResult("figures") : Task.FromException<string>(new System.Net.Http.HttpRequestException());
        var address = new Uri("https://example.invalid/weather");
        Task<(string? Text, bool Failed)> Ask() => Feed.Read(address, TimeSpan.FromMinutes(30), TimeSpan.FromHours(3));
        var first = await Ask();
        online = false;
        at = at.AddHours(1);
        var soon = await Ask();
        at = at.AddHours(5);
        var late = await Ask();
        online = true;
        at = at.AddMinutes(2);
        var back = await Ask();
        check(first.Text == "figures" && soon is { Text: "figures", Failed: true } && late is { Text: null, Failed: true } && back is { Text: "figures", Failed: false },
            "offline, the weather stands for a while, then gives way, and returns with the network");
        (Feed.Fetch, Feed.Now) = feeds;
        Feed.Forget();

        // ---- found by a second pair of eyes ----
        var zone = "BEGIN:VEVENT\nDTSTART:20260308T070000Z\nDTEND;TZID=America/Chicago:20260308T023000\nSUMMARY:spring\nEND:VEVENT\n"
            + "BEGIN:VEVENT\nDTEND;TZID=Europe/Paris:20260310T120000\nDTSTART;TZID=Europe/Paris:20260310T110000\nSUMMARY:end first\nEND:VEVENT";
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var events = Ics.Read(zone, new DateTime(2026, 3, 1), new DateTime(2026, 3, 20), chicago);
        check(events.Count == 2 && events.All(e => e.End > e.Start) && events.Any(e => e.End - e.Start == TimeSpan.FromHours(1)),
            $"an end in an hour the clocks skip, or written before its start, is read ({events.Count})");

        var file = Path.Combine(WidgetFile.Folder, "pair.json");
        File.WriteAllText(file, "{\"title\":\"" + new string('a', 79) + "\ud83d\ude00tail\"}");
        var cut = AppContent.FromFile("pair.json", DateTime.Now)!.Title;
        check(cut.EndsWith('…') && !cut.Any(char.IsSurrogate), "a long title is never cut through the middle of a character");

        var small = new Tile { Kind = "custom", W = 1, H = 1, Blocks = new()
        {
            new() { Source = Sources.Text, Piece = Sources.Text, Text = "one", X = 0, Y = 0, W = 2, H = 2 },
            new() { Source = Sources.Text, Piece = Sources.Text, Text = "two", X = 2, Y = 0, W = 2, H = 2 }
        } };
        check(((Grid)Widgets.Build(small, () => { }, () => { })).Children.Count == 1 && small.Blocks.Count == 2,
            "a built widget made smaller shows what fits, without piling up, and forgets nothing");

        var steady = new Widgets.Steady();
        var said = new[] { ("Song one", 0), ("Some Site", 700), ("Song two", 1400), ("Song two", 2100), ("Song two", 2800), ("Nothing playing", 3500), ("Song two", 4200) }
            .Select(s => steady.Take((s.Item1, ""), s.Item2).Title).ToList();
        check(said.SequenceEqual(new[] { "Song one", "Song one", "Song one", "Song one", "Song two", "Song two", "Song two" }),
            $"a name seen only between two tracks is never shown ({string.Join(", ", said)})");

        // ---- typing into a note survives the board being redrawn ----
        var note = new Tile { Kind = "notes", W = 2, H = 2 };
        var window = new BoardWindow(new Board { Tiles = { note } }, Path.Combine(output, "notes.json")) { Simulating = true };
        window.Show();
        TextBox? Box() => Find<TextBox>(window);
        var box = Box()!;
        box.Text = "half a sen";
        window.Rebuild();
        check(ReferenceEquals(Box(), box) && box.Text == "half a sen" && note.Options["text"] == "half a sen", "a note keeps its box and its words when the board is redrawn");
        window.Retire();

        await BluetoothChecks(check, turned, removed, () => searching, () => answered);
        (AppProbe.Windows, AppProbe.Recent) = real;
        (BluetoothDevices.Read, BluetoothDevices.Turn, BluetoothDevices.Search, BluetoothDevices.Pair, BluetoothDevices.Remove) = radio;
        var actual = await BluetoothDevices.Read(); // only counted: the person's devices are not written down
        check(actual.On is not null || actual.Paired.Count == 0, $"this computer's Bluetooth is read ({(actual.On is null ? "none" : actual.On == true ? "on" : "off")}, {actual.Paired.Count} paired)");
    }

    private static async Task BluetoothChecks(Action<bool, string> check, List<bool> turned, List<string> removed, Func<int> searching, Func<string?> answered)
    {
        Button Named(DependencyObject root, string text) => All<Button>(root).First(b => b.Content is TextBlock t && t.Text == text);
        string Words(DependencyObject root) => string.Join("|", All<TextBlock>(root).Select(t => t.Text));
        void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        var opened = 0;
        var widget = Widgets.Build(new Tile { Kind = "bluetooth", W = 2, H = 2 }, () => { }, () => opened++);
        await Task.Delay(50);
        check(Words(widget).Contains("Headphones") && Words(widget).Contains("15%"), "the Bluetooth widget lists what is paired, with its battery");
        Press(Named(widget, "ON"));
        check(turned.Count == 0 && Words(widget).Contains("TURN OFF?"), "one press does not turn Bluetooth off");
        Press(Named(widget, "TURN OFF?"));
        check(turned.Count == 0, "nor does a double-click");
        var sure = Widgets.SureAfter;
        Widgets.SureAfter = 0;
        Press(Named(widget, "TURN OFF?"));
        await Task.Delay(50);
        check(turned.SequenceEqual(new[] { false }) && Words(widget).Contains("OFF"), "the second does");
        Press(Named(widget, "OFF"));
        await Task.Delay(50);
        check(turned.SequenceEqual(new[] { false, true }), "and one press turns it on again");
        Press(Named(widget, "+"));
        check(opened == 1, "+ opens the devices panel");

        var panel = new PairingView();
        await Task.Delay(50);
        check(searching() == 1 && Words(panel.View).Contains("Speaker") && Words(panel.View).Contains("Headphones"), "the panel looks for new devices and lists the paired ones");
        Press(Named(panel.View, "PAIR"));
        await Task.Delay(50);
        check(Words(panel.View).Contains("123456") && answered() == "nothing asked", "a number to compare is shown, and nothing is accepted before the answer");
        Press(Named(panel.View, "YES, PAIR"));
        await Task.Delay(100);
        check(answered() == "" && Words(panel.View).Contains("Paired with Speaker."), "yes pairs it");
        Press(All<Button>(panel.View).First(b => b.Content is TextBlock t && t.Text == "REMOVE"));
        check(removed.Count == 0 && Words(panel.View).Contains("CONFIRM REMOVE"), "removing a device is asked twice");
        Press(Named(panel.View, "CONFIRM REMOVE"));
        await Task.Delay(100);
        check(removed.SequenceEqual(new[] { "a" }), "then removes that one");
        panel.Dispose();
        check(searching() == 0, "closing the panel stops the search");

        var closing = new PairingView();
        await Task.Delay(50);
        var stopped = default(CancellationToken);
        BluetoothDevices.Pair = async (_, ask, closed) =>
        {
            stopped = closed;
            var reply = await ask(new BtAsk(BtStep.EnterPin, ""));
            removed.Add(reply ?? "turned down");
            return reply is not null;
        };
        Press(Named(closing.View, "PAIR"));
        await Task.Delay(50);
        var typed = All<TextBox>(closing.View).Single();
        typed.Text = "12";
        closing.Seen(new[] { new BtDevice("late", "Late arrival", false, null) }, pointed: false);
        closing.View.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = System.Windows.Input.Mouse.MouseLeaveEvent });
        check(ReferenceEquals(All<TextBox>(closing.View).Single(), typed) && typed.Text == "12", "a PIN half typed survives new devices and the pointer leaving");
        closing.Dispose();
        await Task.Delay(50);
        check(removed.Last() == "turned down" && stopped.IsCancellationRequested, "closing it while a PIN is asked for turns the pairing down, and stops it");

        BtDevice One(string id) => new(id, id, false, null);
        var still = new PairingView();
        await Task.Delay(50);
        still.Seen(new[] { One("b"), One("c") }, pointed: false);
        var before = All<TextBlock>(still.View).Select(t => t.Text).ToList();
        still.Seen(new[] { One("a"), One("c") }, pointed: true);
        var under = All<TextBlock>(still.View).Select(t => t.Text).ToList();
        check(before.IndexOf("b") < before.IndexOf("c") && under.IndexOf("b") == before.IndexOf("b") && under.IndexOf("c") == before.IndexOf("c") && under.IndexOf("a") > under.IndexOf("c"),
            "no row moves from under the pointer as devices come and go");
        still.Dispose();
        Widgets.SureAfter = sure;
    }

    private sealed class Stop(Action run) : IDisposable { public void Dispose() => run(); }

    private static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) yield return found;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var deeper in All<T>(d)) yield return deeper;
    }

    private static T? Find<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) return found;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d && Find<T>(d) is { } deeper) return deeper;
        return null;
    }
}
