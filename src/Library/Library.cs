using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeskShelf;

/// <summary>A checked item: a theme, or a widget laid out in blocks.</summary>
internal sealed record Shared(string Type, string Name, string Author, string Description, Theme? Theme, int W, int H, List<SharedBlock> Blocks);

/// <summary>One piece of a shared widget. <see cref="App"/> is a program's name, never a path.</summary>
internal sealed record SharedBlock(string Source, string Piece, string Text, string Url, string App, int X, int Y, int W, int H);

/// <summary>A line of the library's list. Where the item lives is worked out from these, never read from the list.</summary>
internal sealed record Listed(string Type, string Id, string Name, string Author)
{
    public string Path => $"{Type}s/{Id}.json";
}

/// <summary>
/// The community library: themes and widget layouts anyone can offer. They are data only. Nothing in one can
/// name a file on the computer, run a program, or send anything anywhere; a button may open an https address,
/// which is shown before the widget is added. The same check runs on a pull request and again here, on
/// whatever arrives, so neither has to trust the other.
/// </summary>
internal static class Library
{
    public const string Home = "https://raw.githubusercontent.com/SanjithTammana/deskshelf/main/gallery/";
    public const int MostBytes = 16_000, MostListBytes = 200_000, MostItems = 500, MostBlocks = 24;
    public static readonly string[] SystemPieces = { "stat:time", "stat:date", "stat:cpu", "stat:memory", "stat:disk", "stat:free", "stat:battery", "stat:down", "stat:up", "stat:uptime" };
    // No "open": that piece starts the program it names, and a shared item starts nothing.
    public static readonly string[] AppPieces = { "headline", "list", "stat:windows", "stat:memory" };

    private sealed class Refused(string why) : Exception(why);

    private static readonly Regex Ids = new("^[a-z0-9]([a-z0-9-]{0,38}[a-z0-9])?$");
    private static readonly Regex Devices = new("^(con|prn|aux|nul|com[0-9]|lpt[0-9])$");
    private static readonly Regex Hex = new("^#[0-9a-fA-F]{6}$");

    public static bool Id(string id) => Ids.IsMatch(id) && !Devices.IsMatch(id) && !id.Contains('\n');

    // ---- reading ----

    public static (Shared? Item, string Problem) Read(string json)
    {
        try
        {
            using var document = Parse(json, MostBytes);
            var root = document.RootElement;
            var type = Words(root, "type", 10);
            var allowed = type switch
            {
                "theme" => new[] { "format", "type", "name", "author", "description", "theme" },
                "widget" => new[] { "format", "type", "name", "author", "description", "size", "blocks" },
                _ => throw new Refused("type must be \"theme\" or \"widget\"")
            };
            Only(root, allowed, "");
            if (Number(root, "format", 1, 1) != 1) throw new Refused("format must be 1");
            var name = Words(root, "name", 30);
            var author = Words(root, "author", 40);
            var description = Words(root, "description", 120, optional: true);
            if (type == "theme") return (new Shared(type, name, author, description, ReadTheme(root, name), 0, 0, new()), "");

            var size = Need(root, "size", JsonValueKind.Array);
            var sides = size.EnumerateArray().ToList();
            if (sides.Count != 2 || sides.Any(s => s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out _))) throw new Refused("size must be [width, height]");
            var (w, h) = (sides[0].GetInt32(), sides[1].GetInt32());
            if (!Widgets.Find("custom")!.Sizes.Contains((w, h))) throw new Refused($"size [{w}, {h}] is not one a widget can be");
            var list = Need(root, "blocks", JsonValueKind.Array).EnumerateArray().ToList();
            if (list.Count is 0 or > MostBlocks) throw new Refused($"a widget has 1 to {MostBlocks} blocks");
            var blocks = new List<SharedBlock>();
            foreach (var (element, i) in list.Select((e, i) => (e, i)))
            {
                var block = ReadBlock(element, i, w * 2, h * 2);
                if (blocks.Any(o => block.X < o.X + o.W && o.X < block.X + block.W && block.Y < o.Y + o.H && o.Y < block.Y + block.H))
                    throw new Refused($"block {i + 1} lies on another block");
                blocks.Add(block);
            }
            return (new Shared(type, name, author, description, null, w, h, blocks), "");
        }
        catch (Refused e) { return (null, e.Message); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException)
        { return (null, "not a library file (it could not be read as JSON)"); }
    }

    private static Theme ReadTheme(JsonElement root, string name)
    {
        var t = Need(root, "theme", JsonValueKind.Object);
        Only(t, new[] { "tile", "ink", "accent", "back1", "back2", "pattern", "glass", "recolor", "taskbar" }, "theme.");
        string Colour(string key, bool optional = false)
        {
            var value = Words(t, key, 7, optional);
            if (value.Length == 0 && optional) return "";
            return Hex.IsMatch(value) ? value.ToUpperInvariant() : throw new Refused($"theme.{key} must be a colour like #1A2B3C");
        }
        var pattern = t.TryGetProperty("pattern", out _) ? Words(t, "pattern", 5) : "Dots";
        if (pattern is not ("Dots" or "Glow" or "Plain")) throw new Refused("theme.pattern must be Dots, Glow or Plain");
        var glass = 0.34;
        if (t.TryGetProperty("glass", out var g))
            if (g.ValueKind != JsonValueKind.Number || !g.TryGetDouble(out glass) || !(glass >= 0 && glass <= 0.8)) throw new Refused("theme.glass must be 0 to 0.8");
        var recolor = true;
        if (t.TryGetProperty("recolor", out var r))
            recolor = r.ValueKind is JsonValueKind.True or JsonValueKind.False ? r.GetBoolean() : throw new Refused("theme.recolor must be true or false");
        var made = new Theme
        {
            Name = name, Custom = true, Photo = "", Tile = Colour("tile"), Ink = Colour("ink"), Accent = Colour("accent"), Back1 = Colour("back1"), Back2 = Colour("back2"),
            Pattern = pattern, Glass = glass, Recolor = recolor, Taskbar = Colour("taskbar", optional: true)
        };
        var contrast = Contrast(made.Ink, made.Tile);
        if (contrast < 3) throw new Refused($"ink on tile is too faint to read ({contrast.ToString("0.0", CultureInfo.InvariantCulture)} to 1; it needs 3)");
        return made;
    }

    /// <summary>How clearly one colour reads on another, 1 to 21.</summary>
    public static double Contrast(string a, string b)
    {
        static double Light(string hex)
        {
            var c = Theme.Parse(hex);
            static double Linear(byte v) => v / 255.0 <= 0.04045 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        }
        var (x, y) = (Light(a), Light(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static SharedBlock ReadBlock(JsonElement b, int i, int columns, int rows)
    {
        var at = $"blocks[{i}].";
        if (b.ValueKind != JsonValueKind.Object) throw new Refused($"block {i + 1} is not an object");
        var source = Words(b, "source", 6);
        var extra = source switch
        {
            "system" => new[] { "piece" },
            "app" => new[] { "piece", "app" },
            "text" => new[] { "text" },
            "button" => new[] { "text", "url" },
            _ => throw new Refused($"{at}source must be system, app, text or button")
        };
        Only(b, extra.Concat(new[] { "source", "x", "y", "w", "h" }).ToArray(), at);
        var (x, y) = (Number(b, "x", 0, columns - 1), Number(b, "y", 0, rows - 1));
        var (w, h) = (Number(b, "w", 1, columns - x), Number(b, "h", 1, rows - y));
        string piece = "", text = "", url = "", app = "";
        if (source is "system" or "app")
        {
            piece = Words(b, "piece", 20);
            var pieces = source == "system" ? SystemPieces : AppPieces;
            if (!pieces.Contains(piece)) throw new Refused($"{at}piece must be one of: {string.Join(", ", pieces)}");
        }
        if (source == "app")
        {
            app = Words(b, "app", 60);
            if (app.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) throw new Refused($"{at}app is a program's name, not a path or address");
        }
        if (source is "text" or "button") text = Words(b, "text", source == "text" ? 200 : 40);
        if (source == "button" && (text.Contains("://") || text.Contains("www.", StringComparison.OrdinalIgnoreCase)))
            throw new Refused($"{at}text is a label, not an address");
        if (source == "button")
        {
            url = Words(b, "url", 200);
            if (!Link(url)) throw new Refused($"{at}url must be a plain https:// address of a public site");
        }
        return new SharedBlock(source, piece, text, url, app, x, y, w, h);
    }

    /// <summary>An address a shared button may open: https, a named public host, nothing that reads as another.</summary>
    public static bool Link(string address) =>
        address.Length is > 8 and <= 200 && address.All(c => c > ' ' && c < 127 && c is not ('\\' or '"' or '`' or '<' or '>' or '|' or '^' or '{' or '}'))
        && address.StartsWith("https://", StringComparison.Ordinal) && Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsDefaultPort
        && address.Split('/', '?', '#')[2].Equals(uri.Host, StringComparison.OrdinalIgnoreCase) // what is read is where it goes
        && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') && !uri.Host.EndsWith('.')
        && !uri.Host.Split('.').Any(part => part.StartsWith("xn--", StringComparison.Ordinal))
        && !Inside.Any(end => uri.Host.EndsWith(end, StringComparison.Ordinal) || uri.Host == end[1..]);

    // Names that lead to this computer or its network rather than out to a site.
    private static readonly string[] Inside =
    {
        ".local", ".localhost", ".localdomain", ".lan", ".home", ".home.arpa", ".internal", ".intranet", ".private", ".corp", ".test", ".invalid",
        ".nip.io", ".sslip.io", ".xip.io", ".localtest.me", ".lvh.me", ".vcap.me"
    };

    public static (List<Listed>? Items, string Problem) ReadList(string json)
    {
        try
        {
            using var document = Parse(json, MostListBytes);
            var root = document.RootElement;
            Only(root, new[] { "format", "items" }, "");
            Number(root, "format", 1, 1);
            var entries = Need(root, "items", JsonValueKind.Array).EnumerateArray().ToList();
            if (entries.Count > MostItems) throw new Refused("the list is too long");
            var items = new List<Listed>();
            foreach (var e in entries)
            {
                if (e.ValueKind != JsonValueKind.Object) throw new Refused("an entry is not an object");
                Only(e, new[] { "type", "id", "name", "author" }, "items.");
                var item = new Listed(Words(e, "type", 6), Words(e, "id", 40), Words(e, "name", 30), Words(e, "author", 40));
                if (item.Type is not ("theme" or "widget") || !Id(item.Id)) throw new Refused("an entry has a bad type or id");
                items.Add(item);
            }
            return (items, "");
        }
        catch (Refused e) { return (null, e.Message); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException)
        { return (null, "the list could not be read"); }
    }

    private static JsonDocument Parse(string json, int most)
    {
        if (json.Length > most || Encoding.UTF8.GetByteCount(json) > most) throw new Refused($"larger than {most / 1000} KB");
        var document = JsonDocument.Parse(json.TrimStart('\uFEFF'), new JsonDocumentOptions { MaxDepth = 6 });
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new Refused("not a JSON object");
    }

    // Unknown and repeated keys are refused: what is checked must be all there is.
    private static void Only(JsonElement element, string[] allowed, string at)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name)) throw new Refused($"unknown key {at}{Show(property.Name)}");
            if (!seen.Add(property.Name)) throw new Refused($"key {at}{property.Name} appears twice");
        }
    }

    private static string Show(string name) => new(name.Take(20).Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '?').ToArray());

    private static JsonElement Need(JsonElement element, string key, JsonValueKind kind) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == kind ? value : throw new Refused($"{key} is missing or of the wrong type");

    private static int Number(JsonElement element, string key, int least, int most)
    {
        var value = Need(element, key, JsonValueKind.Number);
        return value.TryGetInt32(out var n) && n >= least && n <= most ? n : throw new Refused($"{key} must be a whole number from {least} to {most}");
    }

    private static string Words(JsonElement element, string key, int most, bool optional = false)
    {
        if (optional && !element.TryGetProperty(key, out _)) return "";
        var value = Need(element, key, JsonValueKind.String).GetString()!;
        if (value.Length == 0 && optional) return "";
        if (!Plain(value) || value.Length > most) throw new Refused($"{key} must be 1 to {most} characters of plain, single-line text");
        return value;
    }

    /// <summary>One line with nothing invisible in it: no control, direction or private-use characters.</summary>
    public static bool Plain(string text)
    {
        if (text.Length == 0 || text != text.Trim()) return false;
        for (var i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune)) return false; // half of a character
            var kind = Rune.GetUnicodeCategory(rune);
            if (rune.Value != ' ' && (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune) || kind is UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    // ---- writing, for sharing one's own ----

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Fit(string text, int most, string otherwise)
    {
        var line = string.Concat(text.EnumerateRunes().Select(r => Plain("a" + r + "a") ? r.ToString() : " ")).Trim();
        if (line.Length > most) line = line[..(char.IsHighSurrogate(line[most - 1]) ? most - 1 : most)].Trim();
        return Plain(line) ? line : otherwise;
    }

    public static string Write(Theme t, string author)
    {
        var theme = new Dictionary<string, object>
        {
            ["tile"] = t.Tile, ["ink"] = t.Ink, ["accent"] = t.Accent, ["back1"] = t.Back1, ["back2"] = t.Back2,
            ["pattern"] = t.Pattern is "Dots" or "Glow" or "Plain" ? t.Pattern : "Glow", // a photo stays on this computer
            ["glass"] = Math.Round(Math.Clamp(t.Glass, 0, 0.8), 2), ["recolor"] = t.Recolor
        };
        if (t.Taskbar.Length > 0) theme["taskbar"] = t.Taskbar;
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["format"] = 1, ["type"] = "theme", ["name"] = Fit(t.Name, 30, "My theme"), ["author"] = Fit(author, 40, "me"), ["theme"] = theme }, Pretty);
    }

    /// <summary>A hand-built widget as a library file. Null, with why, when it holds something that stays here.</summary>
    public static (string? Json, string Problem) Write(Tile tile, string name, string author, Func<string, string> appName)
    {
        var blocks = new List<Dictionary<string, object>>();
        foreach (var b in tile.Blocks ?? new())
        {
            var made = new Dictionary<string, object>();
            if (b.Source == Sources.System) (made["source"], made["piece"]) = ("system", b.Piece);
            else if (b.Source == Sources.Text) (made["source"], made["text"]) = ("text", Fit(b.Text, 200, "…"));
            else if (b.Source == Sources.Button)
            {
                if (!Link(b.Target)) return (null, $"The button \"{Fit(b.Text, 40, "?")}\" opens something on this computer. Only https:// links can be shared.");
                (made["source"], made["text"], made["url"]) = ("button", Fit(b.Text, 40, "Open"), b.Target);
            }
            else if (b.Source.StartsWith(Sources.App, StringComparison.Ordinal))
            {
                if (!AppPieces.Contains(b.Piece)) return (null, "One piece of an app is only on this computer, so it cannot be shared.");
                (made["source"], made["app"], made["piece"]) = ("app", Fit(appName(b.Source[Sources.App.Length..]), 60, "App").Replace('/', ' ').Replace('\\', ' ').Replace(':', ' '), b.Piece);
            }
            else return (null, "Pieces from a widget file come from a program on this computer, so they cannot be shared.");
            (made["x"], made["y"], made["w"], made["h"]) = (b.X, b.Y, b.W, b.H);
            blocks.Add(made);
        }
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["format"] = 1, ["type"] = "widget", ["name"] = Fit(name, 30, "My widget"), ["author"] = Fit(author, 40, "me"), ["size"] = new[] { tile.W, tile.H }, ["blocks"] = blocks
        }, Pretty);
        var (item, problem) = Read(json); // nothing is handed out that would be turned away
        return item is null ? (null, problem) : (json, "");
    }

    // ---- checking a whole library folder, as a pull request is ----

    public static string ListFor(IEnumerable<Listed> items) => JsonSerializer.Serialize(new
    {
        format = 1,
        items = items.OrderBy(i => i.Type, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal).Select(i => new { type = i.Type, id = i.Id, name = i.Name, author = i.Author })
    }, Pretty).Replace("\r\n", "\n") + "\n";

    /// <summary>Every fault in a library folder, one line each. With <paramref name="write"/>, the list is remade.</summary>
    public static List<string> Lint(string folder, bool write = false)
    {
        var problems = new List<string>();
        if (!Directory.Exists(folder)) return new() { "there is no library folder" };
        var root = new DirectoryInfo(folder);
        foreach (var entry in root.GetFileSystemInfos())
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) problems.Add($"{entry.Name}: links are not allowed");
            else if (entry is DirectoryInfo ? entry.Name is not ("themes" or "widgets") : entry.Name is not ("README.md" or "index.json"))
                problems.Add($"{entry.Name}: does not belong in the library");

        var items = new List<Listed>();
        var names = new HashSet<string>(Theme.Presets().Select(t => "theme|" + t.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var type in new[] { "theme", "widget" })
        {
            var sub = new DirectoryInfo(System.IO.Path.Combine(folder, type + "s"));
            if (!sub.Exists || sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var entry in sub.GetFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                var at = $"{type}s/{entry.Name}";
                var id = System.IO.Path.GetFileNameWithoutExtension(entry.Name);
                if (entry is not FileInfo file || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.Extension != ".json" || !Id(id))
                { problems.Add($"{at}: only files named like my-item.json (small letters, digits and -)"); continue; }
                if (file.Length > MostBytes) { problems.Add($"{at}: larger than {MostBytes / 1000} KB"); continue; }
                string text;
                try { text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file.FullName)); }
                catch (DecoderFallbackException) { problems.Add($"{at}: not UTF-8 text"); continue; }
                var (item, problem) = Read(text);
                if (item is null) problems.Add($"{at}: {problem}");
                else if (item.Type != type) problems.Add($"{at}: a {item.Type} belongs in {item.Type}s/");
                else if (!names.Add($"{type}|{item.Name}")) problems.Add($"{at}: another {type} is already called {item.Name}");
                else items.Add(new Listed(type, id, item.Name, item.Author));
            }
        }
        if (items.Count > MostItems) problems.Add($"more than {MostItems} items");

        var list = System.IO.Path.Combine(folder, "index.json");
        var wanted = ListFor(items);
        if (File.Exists(list) && new FileInfo(list).Length > MostListBytes) problems.Add("index.json: too large");
        else if (write && problems.Count == 0) File.WriteAllText(list, wanted);
        else if (!File.Exists(list) || File.ReadAllText(list).Replace("\r\n", "\n") != wanted)
            problems.Add("index.json: out of date; run DeskShelf --lint <gallery folder> <report> --write");
        return problems;
    }

    // ---- fetching ----

    public static async Task<(List<Listed>? Items, string Problem)> Browse()
    {
        var (text, _) = await Feed.Read(new Uri(Home + "index.json"), TimeSpan.FromMinutes(5));
        return text is null ? (null, "The library could not be reached.") : ReadList(text);
    }

    public static async Task<(Shared? Item, string Problem)> Get(Listed listed)
    {
        if (!Id(listed.Id) || listed.Type is not ("theme" or "widget")) return (null, "not an item of the library");
        var (text, _) = await Feed.Read(new Uri(Home + listed.Path), TimeSpan.FromMinutes(5));
        if (text is null) return (null, "The item could not be fetched.");
        var (item, problem) = Read(text);
        return item is not null && item.Type != listed.Type ? (null, "the list and the file disagree") : (item, problem);
    }
}
