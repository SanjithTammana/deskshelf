using System.Globalization;

namespace DeskShelf;

/// <summary>Made-up files of other programs, for the tests and the demo pictures.</summary>
internal static class FakeApps
{
    public static readonly Func<List<OpenWindow>> RealWindows = AppProbe.Windows;
    public static readonly Func<string, int, List<RecentItem>> RealRecent = AppProbe.Recent;

    /// <summary>Points every reader at made-up data, so nothing of the person's own is read or drawn.</summary>
    public static void Make(string root, DateTime now)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        AppSources.Home = Path.Combine(root, "home");
        AppSources.Roaming = Path.Combine(root, "roaming");
        AppProbe.Windows = () => new();
        AppProbe.Recent = (_, _) => new();
        string Stamp(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string Reply(string id, DateTime at, long input, long output, string cwd) =>
            $"{{\"cwd\":{System.Text.Json.JsonSerializer.Serialize(cwd)},\"timestamp\":\"{Stamp(at)}\",\"message\":{{\"id\":\"{id}\",\"usage\":{{\"input_tokens\":{input},\"output_tokens\":{output},\"cache_creation_input_tokens\":1000,\"cache_read_input_tokens\":999999}}}}}}\n";

        var order = 4;
        foreach (var (name, minutes, input) in new[] { ("weather-app", 0, 800_000L), ("notes-site", 40, 350_000L), ("game-jam", 190, 90_000L) })
        {
            var folder = Directory.CreateDirectory(Path.Combine(AppSources.ClaudeFolder, "C--code-" + name)).FullName;
            var file = Path.Combine(folder, "session.jsonl");
            // Kept in order, and in today, even just after midnight.
            var earliest = now.Date.AddSeconds(--order);
            var when = now.AddMinutes(-minutes) < earliest ? earliest : now.AddMinutes(-minutes);
            File.WriteAllText(file, Reply(name + "-1", when, input, 2000, @"C:\code\" + name));
            File.SetLastWriteTime(file, when);
        }

        var sessions = Directory.CreateDirectory(Path.Combine(AppSources.CodexFolder, "2026", "01", "01")).FullName;
        var reset = DateTimeOffset.Now.AddHours(3).ToUnixTimeSeconds();
        var week = DateTimeOffset.Now.AddDays(4).ToUnixTimeSeconds();
        File.WriteAllText(Path.Combine(sessions, "rollout-2026-01-01T00-00-00-a.jsonl"),
            $"{{\"payload\":{{\"type\":\"token_count\",\"rate_limits\":{{\"primary\":{{\"used_percent\":46.0,\"window_minutes\":300,\"resets_at\":{reset}}},\"secondary\":{{\"used_percent\":88.0,\"window_minutes\":10080,\"resets_at\":{week}}}}}}}}}\n");

        var options = Directory.CreateDirectory(Path.Combine(AppSources.JetBrainsFolder, "PyCharm2026.1", "options")).FullName;
        var entries = "";
        var i = 0;
        foreach (var name in new[] { "weather-app", "notes-site", "game-jam", "old-homework" })
        {
            Directory.CreateDirectory(Path.Combine(AppSources.Home, "code", name));
            entries += $"<entry key=\"$USER_HOME$/code/{name}\"><value><RecentProjectMetaInfo><option name=\"activationTimestamp\" value=\"{DateTimeOffset.Now.AddHours(-++i).ToUnixTimeMilliseconds()}\" /></RecentProjectMetaInfo></value></entry>";
        }
        entries += "<entry key=\"$USER_HOME$/code/deleted-long-ago\"><value><RecentProjectMetaInfo /></value></entry>";
        File.WriteAllText(Path.Combine(options, "recentProjects.xml"), $"<application><component name=\"RecentProjectsManager\"><option name=\"additionalInfo\"><map>{entries}</map></option></component></application>");
    }

    public static void Feed(string name, string json)
    {
        Directory.CreateDirectory(WidgetFile.Folder);
        File.WriteAllText(Path.Combine(WidgetFile.Folder, name), json);
    }
}

internal static class AppTests
{
    private static List<string> Words(object node)
    {
        var found = new List<string>();
        void Walk(object o)
        {
            if (o is System.Windows.Controls.TextBlock text) found.Add(text.Text);
            if (o is System.Windows.DependencyObject d)
                foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(d)) Walk(child);
        }
        Walk(node);
        return found;
    }

    private static async Task Builder(Action<bool, string> check, BoardWindow window, string editor, string output)
    {
        var now = DateTime.Now;
        var app = Sources.App + editor;
        var system = Sources.Read(Sources.System, now)!;
        check(new[] { "time", "cpu", "memory", "uptime" }.All(k => system.Figures.Any(f => f.Key == k)) && Sources.Read("nothing", now) is null,
            "this computer offers its figures one by one");
        var pieces = Sources.Pieces(app, Sources.Read(app, now)).Select(p => p.Id).ToList();
        check(new[] { "stat:windows", "list", "open" }.All(pieces.Contains), "any app offers its window count, its list and a button");
        var codex = Sources.Pieces(Sources.App + "ChatGPT.exe", AppContent.Of(new AppRef("o", "ChatGPT", "OpenAI.Codex_abc!App", null), now)).Select(p => p.Id).ToList();
        check(new[] { "headline", "stat:short", "stat:week", "list" }.All(codex.Contains), "an app with more to say offers more pieces");
        var file = Sources.File + "build.json";
        FakeApps.Feed("build.json", "{ \"title\": \"Build\", \"rows\": [ { \"label\": \"tests\", \"value\": \"209\" } ] }");
        check(Sources.Pieces(file, Sources.Read(file, now)).Any(p => p.Id == "stat:tests"), "a widget file's rows can each be placed");

        window.BuildWidget();
        await window.Pick(Sources.System);
        var first = window.AddBlock(Sources.System, "stat:memory", 2, 2)!;
        var second = window.AddBlock(Sources.System, "stat:cpu", 2, 2)!;
        check(first is { X: 0, Y: 0 } && second is { X: 2, Y: 0 }, "pieces go into the first free space");
        check(!window.Reshape(second, 1, 0, 2, 2) && !window.Reshape(second, 3, 0, 2, 2) && !window.Reshape(second, 2, 0, 2, 5)
            && window.Reshape(second, 0, 2, 4, 2) && second is { X: 0, Y: 2, W: 4 }, "a piece moves and grows only into free space on the widget");
        var third = window.AddBlock(Sources.Button, Sources.Button, 2, 2, "Notes", "https://example.com")!;
        check(third is { X: 2, Y: 0 } && window.AddBlock(Sources.Text, Sources.Text, 4, 1, "full") is null, "a full widget takes no more");
        window.RemoveBlock(third);
        var fourth = window.AddBlock(Sources.Text, Sources.Text, 4, 2, "hello")!;
        check(fourth is { X: 2, Y: 0, W: 2, H: 2 }, "a piece too big for the gap is made smaller");
        window.Resize(2, 1);
        check(window.Drafting!.Blocks!.All(b => b.X + b.W <= 4 && b.Y + b.H <= 2) && window.Drafting.Blocks.Count == 2, "a smaller widget keeps what still fits");
        window.Resize(2, 2);
        check(window.Drafting.Blocks.Count == 3, "and gets the rest back when there is room again");
        var before = window.Board.Tiles.Count;
        window.SaveWidget();
        var made = window.Board.Tiles.Last();
        check(window.Board.Tiles.Count == before + 1 && made is { Kind: "custom", W: 2, H: 2 } && made.Blocks!.Count == 3, "saving puts the widget on the screen");

        window.Board.Save(Path.Combine(output, "custom.json"));
        var loaded = Board.Load(Path.Combine(output, "custom.json"))!.Tiles.Single(t => t.Kind == "custom");
        check(loaded.Blocks!.Select(b => b.ToString()).SequenceEqual(made.Blocks!.Select(b => b.ToString())), "a built widget survives a restart");

        window.BuildWidget(made);
        window.RemoveBlock(window.Drafting!.Blocks![0]);
        window.CloseOverlay();
        check(made.Blocks!.Count == 3, "closing the builder leaves the widget as it was");
        window.BuildWidget(made);
        window.RemoveBlock(window.Drafting!.Blocks![0]);
        window.SaveWidget();
        check(made.Blocks!.Count == 2 && window.Board.Tiles.Count == before + 1, "editing changes the same widget");

        var wall = new Tile { Kind = "custom", W = 1, H = 1, Page = made.Page, Blocks = new() };
        window.Board.Put(wall, made.X + made.W, made.Y);
        window.BuildWidget(made);
        window.Resize(4, 4);
        window.SaveWidget();
        check(window.Drafting is not null && (made.W, made.H) == (2, 2) && made.Blocks!.Count == 2,
            "a size with no room leaves the widget as it was and the builder open");
        window.CloseOverlay();
        window.Board.Tiles.Remove(wall);

        var full = Widgets.BlockView(new Block { Source = Sources.System, Piece = "stat:memory", W = 2, H = 2 }, system);
        var listed = Widgets.BlockView(new Block { Source = app, Piece = "list", W = 4, H = 3 }, Sources.Read(app, now));
        var headline = Widgets.BlockView(new Block { Source = file, Piece = "headline", W = 4, H = 2 }, Sources.Read(file, now));
        check(Words(full).Contains("memory") && Words(listed).Count > 0 && !Words(listed).Contains("…") && Words(headline).Count > 0 && !Words(headline).Contains("…"),
            "a figure, a list and a headline draw what was read");

        var drawn = 0;
        foreach (var (w, h) in Widgets.Find("custom")!.Sizes)
        {
            var tile = new Tile { Kind = "custom", W = w, H = h, Blocks = new()
            {
                new() { Source = Sources.System, Piece = "stat:memory", W = 2, H = 2 }, new() { Source = app, Piece = "list", X = 9, Y = 9, W = 9, H = 9 },
                new() { Source = app, Piece = "open", W = 2, H = 1 }, new() { Source = file, Piece = "headline" }, new() { Source = "gone", Piece = "stat:x" }
            } };
            Widgets.Build(tile, () => { }).Measure(new System.Windows.Size(400, 400));
            drawn++;
        }
        check(drawn == 7, "a built widget draws at every size, whatever it was told to hold");

        var face = Widgets.Build(new Tile { Kind = "app", W = 2, H = 2, Options = { ["app"] = editor } }, () => { });
        await Task.Delay(1500);
        check(face.Tag is Action, "an app widget's face is clicked through its tile, so it can still be dragged");

        var board = new Board();
        board.Discover(new[] { ("Old", "old") });
        board.Discover(new[] { ("Old", "old"), ("Fresh", "fresh") });
        check(board.Newest.SequenceEqual(new[] { Board.StorePrefix + "fresh" }), "a newly installed app is remembered as new");
        check(window.Board.Tiles.Count > 0 && BoardWindow.AssistantRequest.Contains(@"%LOCALAPPDATA%\DeskShelf\widgets"), "the request for an assistant names the widget folder");
    }

    public static async Task Run(Action<bool, string> check, string output)
    {
        var now = DateTime.Now;
        var root = Path.Combine(output, "apps");
        FakeApps.Make(root, now);

        var reader = new ClaudeReader();
        var today = reader.Read(AppSources.ClaudeFolder, now);
        check(today.Tokens == 1_240_000 + 3 * 3000 && today.Output == 6000, $"Claude's tokens today are added up, without cache reads ({today.Tokens})");
        check(today.Sessions.Count == 3 && today.Sessions[0] is { Project: "weather-app", Busy: true }, "sessions are listed by project, newest first");

        var file = Path.Combine(AppSources.ClaudeFolder, "C--code-weather-app", "session.jsonl");
        var again = File.ReadAllText(file);
        File.AppendAllText(file, again); // the same reply written again
        File.AppendAllText(file, again.Replace("weather-app-1", "weather-app-2")[..40]); // and half a line, still being written
        check(reader.Read(AppSources.ClaudeFolder, now).Tokens == today.Tokens, "a reply counts once, and an unfinished line waits");
        File.AppendAllText(file, again.Replace("weather-app-1", "weather-app-2")[40..]);
        check(reader.Read(AppSources.ClaudeFolder, now).Tokens == today.Tokens + 803_000, "what is added later is counted when it is complete");
        var held = reader.Read(AppSources.ClaudeFolder, now).Tokens;
        // A reply that would count, made longer than any line that is read.
        var reply = again.Replace("weather-app-1", "weather-app-3").TrimEnd();
        var huge = "{\"padding\":\"" + new string('x', ClaudeReader.LongestLine + 100) + "\"," + reply[1..];
        File.AppendAllText(file, huge[..^10]);
        check(reader.Read(AppSources.ClaudeFolder, now).Tokens == held, "a very long line being written waits");
        File.AppendAllText(file, huge[^10..] + "\n" + again.Replace("weather-app-1", "weather-app-4"));
        check(reader.Read(AppSources.ClaudeFolder, now).Tokens == held + 803_000, "it is passed over, and what follows is counted");
        check(reader.Read(AppSources.ClaudeFolder, now.AddDays(1)).Tokens == 0, "a new day starts from nothing");
        File.AppendAllText(file, "not json \"usage\"\n{\"usage\":1}\n{\"message\":{\"usage\":\"x\"},\"usage\":[]}\n");
        check(new ClaudeReader().Read(AppSources.ClaudeFolder, now).Tokens > 0, "damaged lines are passed over");

        var codex = CodexReader.Read(AppSources.CodexFolder, now)!;
        check(codex.First is { Used: 46 } && codex.First.Window.TotalHours == 5 && codex.Second is { Used: 88 }, "Codex's limits are read from its latest session");
        check(CodexReader.Read(AppSources.CodexFolder, now.AddHours(4))!.First is { Used: 0 }, "a limit whose window has passed reads as empty");
        check(CodexReader.Read(Path.Combine(root, "none"), now) is null, "no Codex, no figures");

        var projects = JetBrainsReader.Read(AppSources.JetBrainsFolder, AppSources.Home);
        check(projects.Select(p => p.Name).SequenceEqual(new[] { "weather-app", "notes-site", "game-jam", "old-homework" }) && projects[0].Product == "PyCharm",
            "recent JetBrains projects are listed newest first, without deleted ones");
        File.WriteAllText(Path.Combine(AppSources.JetBrainsFolder, "PyCharm2026.1", "options", "recentProjects.xml"), "<application><unclosed>");
        check(JetBrainsReader.Read(AppSources.JetBrainsFolder, AppSources.Home).Count == 0, "a damaged project list reads as empty");

        FakeApps.Feed("build.json", """
            { "title": "Build", "value": "passing", "link": "https://example.com/build",
              "rows": [ { "label": "tests", "value": "182", "progress": 1.4 } ],
              "timeline": [ { "date": "2000-01-01T00:00:00Z", "caption": "last run" }, { "date": "2999-01-01T00:00:00Z", "value": "from the future" } ] }
            """);
        var feed = WidgetFile.Read("build.json", now)!;
        check(feed is { Title: "Build", Value: "passing", Caption: "last run" } && feed.Rows.Single().Progress == 1 && feed.Link == "https://example.com/build",
            "a widget file is drawn from the entry whose time has come");
        FakeApps.Feed("bad.json", "{ \"title\": \"x\", \"link\": \"file:///C:/Windows/System32/calc.exe\", \"value\": \"" + new string('v', 500) + "\" }");
        var bad = WidgetFile.Read("bad.json", now)!;
        check(bad.Link is null && bad.Value.Length <= WidgetFile.MostText + 1, "a widget file can open only web addresses, and long text is cut");
        FakeApps.Feed("huge.json", "{\"title\":\"" + new string('a', WidgetFile.MostBytes) + "\"}");
        FakeApps.Feed("broken.json", "{ nope");
        check(WidgetFile.Read("huge.json", now) is null && WidgetFile.Read("broken.json", now) is null && WidgetFile.Read("missing.json", now) is null
            && WidgetFile.Read(@"..\..\data\board.json", now) is null, "oversized, broken or outside files are refused");

        check(AppContent.Short(950) == "950" && AppContent.Short(12_400) == "12k" && AppContent.Short(1_240_000) == 1.24.ToString("0.0") + "M", "big numbers are shortened");

        // ---- one widget for any app ----
        var (fakeWindows, fakeRecent) = (AppProbe.Windows, AppProbe.Recent);
        var editor = Path.Combine(root, "Editor.exe");
        var recent = Path.Combine(root, "notes.txt");
        var opened = new List<OpenWindow> { new((IntPtr)11, "draft.txt - Editor", editor, null), new((IntPtr)12, "other", @"C:\other.exe", null), new((IntPtr)13, "Chat", null, "Claude_abc!Claude") };
        AppProbe.Windows = () => opened;
        AppProbe.Recent = (id, most) => id == editor ? new() { new("notes.txt", recent), new("draft.txt", recent) } : new();

        var any = AppContent.Of(new AppRef(editor, "Editor", editor, editor), now);
        check(any is { Title: "Editor", Value: "", Caption: "1 open" } && any.Rows.Select(r => r.Label).SequenceEqual(new[] { "draft.txt - Editor", "notes.txt" })
            && any.Rows[0] is { Live: true, Tap.Window: 11 } && any.Rows[1].Tap is { } tap && tap.Open == recent && tap.With == editor,
            "any app shows its open windows, then what it had open lately");
        var shut = AppContent.Of(new AppRef(@"C:\tools\Closed.exe", "Closed", null, @"C:\tools\Closed.exe"), now);
        check(shut is { Caption: "not open" } && shut.Tap?.App == @"C:\tools\Closed.exe", "a closed app's widget starts it");
        check(AppProbe.Owns(new AppRef("x", "Claude", "Claude_abc!Claude", null), opened[2]) && !AppProbe.Owns(new AppRef("x", "Claude", "Claude_abc!Claude", null), opened[0]),
            "windows of a Store app are told apart by its identity");

        var claude = AppContent.Of(new AppRef("c", "Claude", "Claude_abc!Claude", null), now);
        check(claude.Caption.StartsWith("tokens today") && claude.Rows.Count == 3 && claude.Rows[0].Live, "Claude's widget adds today's tokens and sessions");
        var chat = AppContent.Of(new AppRef("o", "ChatGPT", "OpenAI.Codex_abc!App", null), now);
        check(chat.Value == "46%" && chat.Rows.Count == 2 && chat.Rows[1].Progress is > 0.87 and < 0.89, "Codex's widget shows how much of each limit is used");
        var ide = new AppRef("p", "PyCharm 2026.1", "p", Path.Combine(root, "pycharm64.exe"));
        opened.Add(new((IntPtr)14, "notes-site – main.py", ide.Exe, null));
        File.WriteAllText(Path.Combine(AppSources.JetBrainsFolder, "PyCharm2026.1", "options", "recentProjects.xml"),
            "<application><component><option name=\"additionalInfo\"><map>"
            + "<entry key=\"$USER_HOME$/code/weather-app\"><value><RecentProjectMetaInfo><option name=\"activationTimestamp\" value=\"2000000\"/></RecentProjectMetaInfo></value></entry>"
            + "<entry key=\"$USER_HOME$/code/notes-site\"><value><RecentProjectMetaInfo><option name=\"activationTimestamp\" value=\"1000000\"/></RecentProjectMetaInfo></value></entry>"
            + "</map></option></component></application>");
        var pycharm = AppContent.Of(ide, now);
        check(pycharm.Rows.Select(r => r.Label).SequenceEqual(new[] { "notes-site", "weather-app" }) && pycharm.Rows[0] is { Live: true, Tap.Window: 14 }
            && pycharm.Rows[1].Tap?.With == ide.Exe, "a JetBrains widget lists projects, the open one first");

        FakeApps.Feed("build.json", "{ \"title\": \"Build\", \"value\": \"passing\", \"link\": \"https://example.com\" }");
        check(AppContent.FromFile("build.json", now) is { Title: "Build", Value: "passing" } made && made.Tap?.Open == "https://example.com/",
            "a widget file becomes the same kind of widget");
        check(AppProbe.Resolve(Board.StorePrefix + "Microsoft.Windows.Explorer").Exe?.EndsWith("explorer.exe") == true, "File Explorer's windows are recognised");
        check(AppProbe.ExeOf("Chrome") is null && AppProbe.ExeOf(@"{6D809377-6AF0-444B-8957-A3773F02200E}\App\a.exe")?.EndsWith(@"\App\a.exe") == true,
            "Start's folder ids are turned into file paths");

        // every size draws, with and without data, and the gallery offers apps already on the screen
        var window = new BoardWindow(new Board { Tiles = { new Tile { Apps = { editor } } } }, Path.Combine(output, "apps.json")) { Simulating = true };
        File.WriteAllText(editor, "");
        window.Show();
        var drawn = 0;
        foreach (var (w, h) in Widgets.Find("app")!.Sizes)
        {
            foreach (var tile in new[] { new Tile { Kind = "app", W = w, H = h, Options = { ["app"] = editor } }, new Tile { Kind = "feed", W = w, H = h, Options = { ["file"] = "build.json" } } })
            {
                Widgets.Build(tile, () => { }).Measure(new System.Windows.Size(400, 400));
                drawn++;
            }
        }
        var offered = await window.OfferedApps(16);
        check(offered.Contains(editor), "apps on the screen with something to show are offered in the gallery");
        var icons = (AppProbe.Windows, AppProbe.Recent);
        (AppProbe.Windows, AppProbe.Recent) = (() => new(), (_, _) => new());
        check(!(await window.OfferedApps(16)).Contains(editor), "an app with nothing to show is not offered");
        (AppProbe.Windows, AppProbe.Recent) = icons;
        await window.OpenGallery();
        check(drawn == 12 && window.PanelBounds.Width > 0, $"the gallery and every app widget size draw ({drawn})");
        window.CloseOverlay();
        var before = window.Board.Tiles.Count;
        window.AddAppWidget(editor, null);
        check(window.Board.Tiles.Count == before + 1 && window.Board.Tiles.Last() is { Kind: "app", W: 2, H: 2 }, "an app's widget is added from its icon");
        await Builder(check, window, editor, output);
        window.Retire();
        (AppProbe.Windows, AppProbe.Recent) = (fakeWindows, fakeRecent);
        var log = Path.Combine(Paths.Data, "deskshelf.log");
        int Failures() => File.Exists(log) ? File.ReadAllText(log).Split("recent items:").Length : 1;
        var failures = Failures();
        var real = AppProbe.Aside(() => FakeApps.RealRecent("Microsoft.Windows.Explorer", 5)).GetAwaiter().GetResult();
        FakeApps.RealWindows();
        check(real.Count <= 5 && Failures() == failures,
            $"asking Windows for recent items and open windows raises no error ({real.Count} recent)");

        check(Widgets.PowerWords(1, 9, 60) == "charging" && Widgets.PowerWords(1, 1, 100) == "full" && Widgets.PowerWords(1, 1, 80) == "plugged in"
            && Widgets.PowerWords(0, 1, 100) == "on battery" && Widgets.PowerWords(1, 128, 255) == "" && Widgets.PowerWords(255, 255, 255) == "",
            "the battery says charging only while it charges");

        // ---- what a click may open ----
        var folder = AppSources.Home;
        var ide2 = Path.Combine(root, "pycharm64.exe");
        var runner = Path.Combine(root, "explorer.exe");
        foreach (var program in new[] { ide2, runner }) File.WriteAllText(program, "");
        check(Opening.Allowed("https://example.com", null) && Opening.Allowed(folder, null) && Opening.Allowed(Path.Combine(folder, "notes.txt"), null)
            && Opening.Allowed(Path.Combine(folder, "main.py"), ide2), "documents, folders and web addresses open, and code opens in its editor");
        check(new[] { "a.exe", "a.bat", "a.lnk", "a.ps1", "a.exe.", "a.exe " }.All(n => !Opening.Allowed(Path.Combine(folder, n), null) && !Opening.Allowed(Path.Combine(folder, n), ide2))
            && !Opening.Allowed(Path.Combine(folder, "main.py"), null) && !Opening.Allowed(Path.Combine(folder, "a.js"), runner)
            && new[] { "a.chm", "a.pyz", "a.mjs", "a.unknown", "a.cs" }.All(n => !Opening.Allowed(Path.Combine(folder, n), null))
            && !Opening.Allowed(Path.Combine(folder, "main.py"), Path.Combine(root, "moved-away.exe"))
            && new[] { "python3.12.exe", "pythonw3.exe", "node22.exe", "git-bash.exe" }.All(n => { File.WriteAllText(Path.Combine(root, n), ""); return !Opening.Editor(Path.Combine(root, n)); })
            && !Opening.Allowed("-settings", ide2) && !Opening.Allowed("ms-settings:display", null) && !Opening.Allowed("file.txt", null)
            && !Opening.Allowed("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", null), "programs, scripts, options and other addresses are refused");
    }
}
