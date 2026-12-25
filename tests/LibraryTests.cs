using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskShelf;

/// <summary>What a hostile contributor would try.</summary>
internal static class LibraryTests
{
    public static async Task Run(Action<bool, string> check, string output)
    {
        var wrong = new List<string>();
        void Refused(string what, string json)
        {
            try
            {
                var (item, problem) = Library.Read(json);
                if (item is not null || problem.Length == 0) wrong.Add(what);
            }
            catch (Exception e) { wrong.Add($"{what} (threw {e.GetType().Name})"); }
        }

        const string colours = "\"tile\":\"#101012\",\"ink\":\"#F2F2F2\",\"accent\":\"#D71921\",\"back1\":\"#333333\",\"back2\":\"#111111\"";
        static string Theme(string inner = colours, string extra = "", string name = "Calm") =>
            $"{{\"format\":1,\"type\":\"theme\",\"name\":\"{name}\",\"author\":\"a\"{extra},\"theme\":{{{inner}}}}}";
        static string Widget(string block, string size = "[2,2]") => $"{{\"format\":1,\"type\":\"widget\",\"name\":\"W\",\"author\":\"a\",\"size\":{size},\"blocks\":[{block}]}}";
        static string Button(string url) => Widget($"{{\"source\":\"button\",\"text\":\"Go\",\"url\":{System.Text.Json.JsonSerializer.Serialize(url)},\"x\":0,\"y\":0,\"w\":2,\"h\":2}}");

        check(Library.Read(Theme()).Item is { Theme: { Photo: "", Custom: true } } && Library.Read(Button("https://example.com/a?b=1#c")).Item is { Blocks.Count: 1 },
            "a good theme and a good widget are accepted");

        Refused("a picture on a network share", Theme(colours + ",\"photo\":\"\\\\\\\\evil\\\\share\\\\a.png\""));
        Refused("a photo pattern", Theme(colours + ",\"pattern\":\"Photo\""));
        Refused("an unknown key", Theme(colours, ",\"run\":\"calc\""));
        Refused("a repeated key", Theme(colours + ",\"ink\":\"#000000\""));
        Refused("a named colour", Theme(colours.Replace("#D71921", "Red")));
        Refused("unreadable text", Theme(colours.Replace("#F2F2F2", "#151517")));
        Refused("an endless number", Theme(colours + ",\"glass\":1e400"));
        Refused("a direction mark in a name", Theme(name: "abc\u202Egnp"));
        Refused("a new line in a name", Theme(name: "a\\nb"));
        Refused("half a character", Theme(name: "a\\ud800"));
        Refused("a zero-width name", Theme(name: "\u200B"));
        Refused("a long name", Theme(name: new string('x', 31)));
        Refused("a huge file", Theme(extra: ",\"description\":\"" + new string('x', 20_000) + "\""));
        Refused("deep nesting", new string('[', 5000) + new string(']', 5000));
        Refused("deep nesting in an object", "{\"a\":" + new string('[', 100) + new string(']', 100) + "}");
        foreach (var junk in new[] { "", "null", "[]", "7", "\"x\"", "{", "{}", "{\"type\":\"theme\"}", "{\"type\":5}", "<html>", "\0\0", "{\"format\":1,\"type\":\"theme\",\"name\":\"a\",\"author\":\"a\",\"theme\":null}" })
            Refused("junk " + junk, junk);

        foreach (var url in new[]
        {
            "http://example.com", "file:///C:/Windows/System32/calc.exe", "C:\\Windows\\System32\\calc.exe", "\\\\evil\\share\\x.exe", "https:\\\\evil.com",
            "ms-settings:bluetooth", "javascript:alert(1)", "https://bank.example.com@evil.example/", "https://user:pw@example.com/", "https://127.0.0.1/",
            "https://[::1]/", "https://2130706433/", "https://localhost/", "https://router.local/", "https://intranet/", "https://xn--pple-43d.com/", "https://аpple.com/",
            "https://exa%6dple.com/", "https://example.com:8443/", "https://example.com./", " https://example.com", "https://example.com/ a", "https://example.com/\"",
            "shell:startup", "https://" + new string('a', 250) + ".com", "https://localhost.localdomain/", "https://metadata.google.internal/",
            "https://nas.home.arpa/", "https://127.0.0.1.nip.io/", "https://printer.lan/"
        })
            Refused("a button to " + url, Button(url));

        Refused("a button that starts a program", Widget("{\"source\":\"app\",\"app\":\"Windows PowerShell\",\"piece\":\"open\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("a label posing as an address", Widget("{\"source\":\"button\",\"text\":\"opens https://github.com/\",\"url\":\"https://evil.example.net/\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("an app given as a path", Widget("{\"source\":\"app\",\"app\":\"C:\\\\evil.exe\",\"piece\":\"open\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("a widget file as a source", Widget("{\"source\":\"file\",\"piece\":\"headline\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("a button with a target", Widget("{\"source\":\"button\",\"text\":\"a\",\"target\":\"calc\",\"url\":\"https://a.com\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("a block outside", Widget("{\"source\":\"text\",\"text\":\"a\",\"x\":3,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("a negative block", Widget("{\"source\":\"text\",\"text\":\"a\",\"x\":-1,\"y\":0,\"w\":2,\"h\":2}"));
        Refused("a block of nothing", Widget("{\"source\":\"text\",\"text\":\"a\",\"x\":0,\"y\":0,\"w\":0,\"h\":2}"));
        var over = "{\"source\":\"text\",\"text\":\"a\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}";
        Refused("blocks on each other", Widget(over + "," + over));
        Refused("no blocks", Widget(""));
        Refused("a size nothing has", Widget(over, "[9,9]"));
        Refused("too many blocks", Widget(string.Join(",", Enumerable.Repeat(over, 40))));
        check(wrong.Count == 0, $"every hostile file is turned away ({string.Join("; ", wrong.Take(5))})");

        var listed = Library.ReadList("{\"format\":1,\"items\":[{\"type\":\"theme\",\"id\":\"../../secrets\",\"name\":\"a\",\"author\":\"b\"}]}");
        check(listed.Items is null && !Library.Id("..") && !Library.Id("con") && !Library.Id("a/b") && !Library.Id("a\n") && !Library.Id("A") && Library.Id("my-theme2"),
            "a list cannot point outside the library");

        // ---- a library folder, as a pull request leaves it ----
        var folder = Path.Combine(output, "library");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(Path.Combine(folder, "themes"));
        File.WriteAllText(Path.Combine(folder, "themes", "calm.json"), Theme());
        check(Library.Lint(folder, write: true).Count == 0 && Library.Lint(folder).Count == 0, "a good folder passes, and its list is made for it");
        void Adds(string file, string text, string what)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            var faults = Library.Lint(folder, write: true);
            check(faults.Any(f => f.Contains(Path.GetFileName(file)) || f.Contains(file.Split('/')[0])), $"the folder check catches {what} ({faults.FirstOrDefault()})");
            File.Delete(path);
        }
        Adds("themes/run.ps1", "calc", "a script");
        Adds("themes/Bad Name.json", Theme(name: "Other"), "a bad file name");
        Adds("themes/copy.json", Theme(), "a second item of one name");
        Adds("themes/nothing.json", Theme(name: "Nothing"), "a theme posing as a built-in one");
        Adds("themes/wrong.json", Widget(over), "a widget among the themes");
        Adds("themes/deep/a.json", Theme(), "a folder inside");
        Adds("autorun.inf", "x", "a stray file");

        // ---- into the app: clipboard, library, picture ----
        var (read, write, fetch) = (BoardWindow.ReadClipboard, BoardWindow.WriteClipboard, Feed.Fetch);
        var copied = "";
        BoardWindow.WriteClipboard = text => copied = text;
        var window = new BoardWindow(new Board(), Path.Combine(output, "library.json")) { Simulating = true };
        window.Show();
        Feed.Forget();
        Feed.Fetch = address => Task.FromResult(
            !address.AbsoluteUri.StartsWith(Library.Home, StringComparison.Ordinal) ? throw new InvalidOperationException("asked elsewhere")
            : address.AbsoluteUri.EndsWith("index.json") ? Library.ListFor(new[] { new Listed("theme", "calm", "Calm", "a"), new Listed("theme", "liar", "Liar", "a"), new Listed("widget", "w", "W", "a") })
            : address.AbsoluteUri.EndsWith("calm.json") ? Theme() : Widget(over));
        string Words() => string.Join("|", All<TextBlock>(window.Surface).Select(t => t.Text));
        window.ShowLibrary("theme");
        await Task.Delay(100);
        check(Words().Contains("Calm  ·  a") && !Words().Contains("W  ·  a"), "the theme library lists themes");
        await window.Choose(new Listed("theme", "liar", "Liar", "a"));
        check(Words().Contains("turned away") && window.Board.MyThemes.Count == 0, "a file that is not what the list says is turned away");
        await window.Choose(new Listed("theme", "calm", "Calm", "a"));
        check(Words().Contains("USE THIS THEME") && window.Board.MyThemes.Count == 0, "seeing a theme adds nothing");

        BoardWindow.ReadClipboard = () => "```json\n" + Theme(name: "Pasted") + "\n```";
        window.PasteShared();
        check(Words().Contains("Pasted"), "an assistant's answer pastes, code block and all");
        BoardWindow.ReadClipboard = () => Button("file:///C:/x");
        window.PasteShared();
        check(Words().Contains("Not added") && !Words().Contains("ADD WIDGET"), "a bad paste says why and offers nothing");
        window.CopyShareRequest();
        check(copied.Contains("Reply with only one JSON object"), "instructions for an assistant are copied");

        BoardWindow.ReadClipboard = () => Button("https://example.com/docs");
        window.PasteShared();
        check(Words().Contains("A button opens https://example.com/docs") && window.Board.Tiles.Count == 0, "where a button goes is shown before it is added");

        window.AddTheme(Library.Read(Theme()).Item!.Theme!);
        check(window.Board.Theme.Name == "Calm" && window.Board.Held is not null, "an added theme is previewed, to keep or cancel");
        window.CloseOverlay();
        check(window.Board.Theme.Name != "Calm" && window.Board.MyThemes.Count == 0, "and cancelling puts the look back, and keeps nothing of it");

        var missing = window.Blocks(Library.Read(Widget("{\"source\":\"app\",\"app\":\"No Such Program 77\",\"piece\":\"list\",\"x\":0,\"y\":0,\"w\":2,\"h\":2}")).Item!);
        check(missing is [{ Source: "text" }] && missing[0].Text.Contains("not installed"), "a program that is not here is said to be missing");

        // ---- sharing one's own ----
        var mine = new Tile { Kind = "custom", W = 2, H = 2, Blocks = new() { new Block { Source = "button", Text = "Notes", Target = @"C:\Users\someone\notes.txt", W = 2, H = 2 } } };
        check(Library.Write(mine, "Mine", "me", p => p) is (null, { Length: > 0 }), "a widget that opens a file on this computer is not shared");
        mine.Blocks = new() { new Block { Source = "app:C:\\Users\\someone\\Tool.lnk", Piece = "list", W = 4, H = 2 }, new Block { Source = "system", Piece = "stat:cpu", Y = 2, W = 2, H = 2 } };
        var shared = Library.Write(mine, "Mine", "me", _ => "Tool");
        check(shared.Json is { } text && !text.Contains("someone") && text.Contains("\"Tool\""), "a shared widget names its apps and carries no paths");
        var photo = new Theme { Name = "Holiday\u202E", Pattern = "Photo", Photo = @"C:\Users\someone\me.jpg", Custom = true };
        var written = Library.Write(photo, "me");
        check(Library.Read(written).Item is not null && !written.Contains("someone"), "a shared theme leaves the picture behind");

        // ---- from a picture ----
        foreach (var (colour, name) in new[] { (Colors.White, "white"), (Colors.Black, "black"), (Color.FromRgb(128, 128, 128), "grey"), (Color.FromRgb(140, 30, 40), "red") })
        {
            var theme = Palette.From(Enumerable.Repeat(colour, 100).ToList())!;
            check(Library.Contrast(theme.Ink, theme.Tile) >= 4.5 && Library.Read(Library.Write(theme, "me")).Item is not null, $"a theme from a {name} picture can be read");
        }
        var random = new Random(5);
        var faint = 0;
        for (var i = 0; i < 300; i++)
        {
            var pixels = Enumerable.Range(0, 200).Select(_ => Color.FromRgb((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256))).ToList();
            var theme = Palette.From(pixels)!;
            if (Library.Contrast(theme.Ink, theme.Tile) < 4.5 || Library.Contrast(theme.Accent, theme.Tile) < 3) faint++;
        }
        check(faint == 0, $"and from 300 random ones ({faint} too faint)");
        var broken = Path.Combine(output, "broken.png");
        File.WriteAllBytes(broken, new byte[] { 137, 80, 78, 71, 1, 2, 3 });
        var empty = Path.Combine(output, "empty.jpg");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        check(Palette.FromFile(broken) is null && Palette.FromFile(empty) is null && Palette.FromFile(Path.Combine(output, "none.png")) is null && Palette.From(Array.Empty<Color>()) is null,
            "a broken, empty or missing picture gives nothing and breaks nothing");

        (BoardWindow.ReadClipboard, BoardWindow.WriteClipboard, Feed.Fetch) = (read, write, fetch);
        Feed.Forget();
        window.Retire();
    }

    private static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) yield return found;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var deeper in All<T>(d)) yield return deeper;
    }
}
