using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace DeskShelf;

/// <summary>
/// What other programs already keep on this computer, read for their widgets. Only numbers, times, project
/// names and paths are taken; nothing anyone typed is read out, and nothing is sent anywhere.
/// </summary>
internal static class AppSources
{
    // Where the programs keep their files. Tests and demo pictures point these at made-up folders.
    public static string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static string ClaudeFolder => Path.Combine(Home, ".claude", "projects");
    public static string CodexFolder => Path.Combine(Home, ".codex", "sessions");
    public static string JetBrainsFolder => Path.Combine(Roaming, "JetBrains");

    internal static readonly TimeSpan Working = TimeSpan.FromMinutes(2); // written to this recently

    internal static FileStream Shared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static List<FileInfo> Files(string folder, string pattern)
    {
        try { return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles(pattern, SearchOption.AllDirectories).ToList() : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    // A property of a JSON object, or nothing: these files belong to other programs and can change shape.
    internal static JsonElement? Get(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    internal static double? Number(this JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var d) ? d : null;

    internal static string? Text(this JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.String } s) return null;
        try { return s.GetString(); }
        catch (InvalidOperationException) { return null; } // half of a two-part character
    }
}

// ---- Claude: today's tokens and the sessions at work ----

internal sealed record Session(string Project, DateTime LastWrite, bool Busy);

internal sealed record ClaudeToday(long Tokens, long Output, IReadOnlyList<Session> Sessions);

/// <summary>Reads Claude Code's transcripts a piece at a time: only what was added since the last look.</summary>
internal sealed class ClaudeReader
{
    private sealed class Seen { public long Offset; public string? Project; public bool Skipping; }

    internal const int LongestLine = 4 << 20; // a longer one (a picture, a huge result) is passed over

    private readonly Dictionary<string, Seen> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal); // one reply is written over several lines
    private DateTime _day;
    private long _tokens, _output;

    public ClaudeToday Read(string folder, DateTime now)
    {
        lock (_files)
        {
            if (now.Date != _day)
            {
                _files.Clear();
                _counted.Clear();
                (_day, _tokens, _output) = (now.Date, 0, 0);
            }
            var sessions = new List<Session>();
            foreach (var file in AppSources.Files(folder, "*.jsonl").Where(f => f.LastWriteTime >= now.Date))
            {
                var seen = _files.TryGetValue(file.FullName, out var known) ? known : _files[file.FullName] = new Seen();
                try { ReadNew(file, seen, now.Date); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                // Helpers spawned by a session write their own files; they are not sessions of their own.
                if (!Path.GetRelativePath(folder, file.FullName).Contains("subagents", StringComparison.OrdinalIgnoreCase) && seen.Project is not null)
                    sessions.Add(new Session(seen.Project, file.LastWriteTime, now - file.LastWriteTime < AppSources.Working));
            }
            return new ClaudeToday(_tokens, _output, sessions.OrderByDescending(s => s.LastWrite).ToList());
        }
    }

    private void ReadNew(FileInfo file, Seen seen, DateTime today)
    {
        using var stream = AppSources.Shared(file.FullName);
        if (stream.Length < seen.Offset) seen.Offset = 0; // rewritten
        stream.Position = seen.Offset;
        var buffer = new MemoryStream();
        var chunk = new byte[1 << 16];
        int got;
        while ((got = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            var from = 0;
            for (var i = 0; i < got; i++)
            {
                if (chunk[i] != (byte)'\n') continue;
                buffer.Write(chunk, from, i - from);
                if (!seen.Skipping && buffer.Length <= LongestLine) Line(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), seen, today);
                seen.Skipping = false;
                seen.Offset += buffer.Length + 1;
                buffer.SetLength(0);
                from = i + 1;
            }
            buffer.Write(chunk, from, got - from); // a line still being written is left for next time
            if (seen.Skipping || buffer.Length > LongestLine)
            {
                seen.Skipping = true;
                seen.Offset += buffer.Length;
                buffer.SetLength(0);
            }
        }
    }

    private void Line(ReadOnlyMemory<byte> line, Seen seen, DateTime today)
    {
        var bytes = line.Span;
        var usage = bytes.IndexOf("\"usage\""u8) >= 0;
        if (!usage && (seen.Project is not null || bytes.IndexOf("\"cwd\""u8) < 0)) return;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (seen.Project is null && root.Get("cwd").Text() is { Length: > 0 } cwd)
                seen.Project = Path.GetFileName(cwd.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : cwd;
            if (!usage || root.Get("message") is not { } message || message.Get("usage") is not { } used) return;
            if (!DateTime.TryParse(root.Get("timestamp").Text(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                || at.ToLocalTime() < today) return;
            var id = message.Get("id").Text() ?? root.Get("requestId").Text();
            if (id is not null && !_counted.Add(id)) return;
            long Count(string name) => (long)Math.Clamp(used.Get(name).Number() ?? 0, 0, 1e12);
            var output = Count("output_tokens");
            _output += output;
            // Text read back from the cache is left out: it would swamp everything else.
            _tokens += output + Count("input_tokens") + Count("cache_creation_input_tokens");
        }
        catch (JsonException) { }
    }
}

// ---- Codex: how much of the plan's limits is used ----

internal sealed record Limit(double Used, TimeSpan Window, DateTime Resets);

internal sealed record CodexNow(Limit? First, Limit? Second, DateTime AsOf, int Busy);

internal static class CodexReader
{
    private const int Tail = 1 << 19; // the latest figures are near the end of a session file

    public static CodexNow? Read(string folder, DateTime now)
    {
        var files = AppSources.Files(folder, "rollout-*.jsonl").OrderByDescending(f => f.LastWriteTime).ToList();
        if (files.Count == 0) return null;
        var busy = files.Count(f => now - f.LastWriteTime < AppSources.Working);
        foreach (var file in files.Take(12))
        {
            try
            {
                using var stream = AppSources.Shared(file.FullName);
                stream.Position = Math.Max(0, stream.Length - Tail);
                using var reader = new StreamReader(stream);
                foreach (var line in reader.ReadToEnd().Split('\n').Reverse())
                {
                    if (!line.Contains("\"rate_limits\"")) continue;
                    try
                    {
                        using var json = JsonDocument.Parse(line);
                        if (json.RootElement.Get("payload")?.Get("rate_limits") is not { } limits) continue;
                        var (first, second) = (One(limits.Get("primary"), now), One(limits.Get("secondary"), now));
                        if (first is not null || second is not null) return new CodexNow(first, second, file.LastWriteTime, busy);
                    }
                    catch (JsonException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new CodexNow(null, null, files[0].LastWriteTime, busy);
    }

    private static Limit? One(JsonElement? limit, DateTime now)
    {
        if (limit is not { } l || l.Get("used_percent").Number() is not { } used) return null;
        var window = TimeSpan.FromMinutes(Math.Clamp(l.Get("window_minutes").Number() ?? 0, 0, 525_600));
        var resets = l.Get("resets_at").Number() is { } at && at is > 0 and < 100_000_000_000
            ? DateTimeOffset.FromUnixTimeSeconds((long)at).LocalDateTime : DateTime.MinValue;
        // A window that has run out since the figure was written is empty again.
        return new Limit(resets != DateTime.MinValue && resets <= now ? 0 : Math.Clamp(used, 0, 100), window, resets);
    }
}

// ---- JetBrains: recent projects ----

internal sealed record Project(string Name, string Path, string Product, DateTime Opened);

internal static class JetBrainsReader
{
    /// <summary>The program each product runs as.</summary>
    public static readonly (string Folder, string Name, string Program)[] Products =
    {
        ("IntelliJIdea", "IntelliJ IDEA", "idea64.exe"), ("IdeaIC", "IntelliJ IDEA", "idea64.exe"), ("PyCharmCE", "PyCharm", "pycharm64.exe"),
        ("PyCharm", "PyCharm", "pycharm64.exe"), ("WebStorm", "WebStorm", "webstorm64.exe"), ("CLion", "CLion", "clion64.exe"),
        ("Rider", "Rider", "rider64.exe"), ("GoLand", "GoLand", "goland64.exe"), ("RustRover", "RustRover", "rustrover64.exe"),
        ("DataGrip", "DataGrip", "datagrip64.exe"), ("DataSpell", "DataSpell", "dataspell64.exe"), ("PhpStorm", "PhpStorm", "phpstorm64.exe"),
        ("RubyMine", "RubyMine", "rubymine64.exe")
    };

    public static List<Project> Read(string folder, string home)
    {
        var latest = new Dictionary<string, Project>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(folder)) return new();
        foreach (var product in Directory.GetDirectories(folder))
        {
            var file = Path.Combine(product, "options", "recentProjects.xml");
            if (Products.FirstOrDefault(p => Path.GetFileName(product).StartsWith(p.Folder, StringComparison.OrdinalIgnoreCase)) is not { Name: { } name } || !File.Exists(file)) continue;
            try
            {
                using var stream = AppSources.Shared(file);
                foreach (var entry in XDocument.Load(stream).Descendants("entry"))
                {
                    if (entry.Attribute("key")?.Value is not { } key || entry.Descendants("RecentProjectMetaInfo").FirstOrDefault() is not { } info) continue;
                    if ((string?)info.Attribute("hidden") == "true") continue;
                    string? Option(string option) => info.Elements("option").FirstOrDefault(o => (string?)o.Attribute("name") == option)?.Attribute("value")?.Value;
                    var path = key.Replace("$USER_HOME$", home).Replace('/', Path.DirectorySeparatorChar);
                    // A share that cannot be reached would hold up every other widget while Windows looks for it.
                    if (path.Contains('$') || path.StartsWith(@"\\", StringComparison.Ordinal) || !(Directory.Exists(path) || File.Exists(path))) continue;
                    long.TryParse(Option("activationTimestamp") ?? Option("projectOpenTimestamp"), out var stamp);
                    var opened = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(stamp, 0, 100_000_000_000_000)).LocalDateTime;
                    if (!latest.TryGetValue(path, out var known) || known.Opened < opened)
                        latest[path] = new Project(Option("customProjectName") ?? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)), path, name, opened);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        return latest.Values.OrderByDescending(p => p.Opened).ToList();
    }
}

// ---- any other program: a small file it keeps up to date ----

internal sealed record FeedRow(string Label, string Value, double? Progress);

internal sealed record FeedEntry(string Title, string Value, string Caption, IReadOnlyList<FeedRow> Rows, string? Link);

/// <summary>
/// The widget file other programs and scripts can write (see docs/widgets.md). Like a phone's widgets, the
/// program hands over what to show, dated if it likes, and DeskShelf draws it. It is data only: nothing in
/// it is run, and the one thing it can open is a web address.
/// </summary>
internal static class WidgetFile
{
    public const int MostBytes = 64 * 1024, MostRows = 20, MostText = 80, MostEntries = 200;

    public static string Folder => Path.Combine(Paths.Data, "widgets");

    public static List<string> Names()
    {
        try { return Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json").Select(f => Path.GetFileName(f)!).OrderBy(n => n).Take(50).ToList() : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    public static FeedEntry? Read(string name, DateTime now)
    {
        var path = Path.Combine(Folder, Path.GetFileName(name)); // a file in that folder, nowhere else
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MostBytes) return null;
            using var stream = AppSources.Shared(path);
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = json.RootElement;
            var shown = root;
            // A timeline: the latest entry whose time has come replaces what it names.
            if (root.Get("timeline") is { ValueKind: JsonValueKind.Array } timeline)
            {
                var best = DateTimeOffset.MinValue;
                foreach (var entry in timeline.EnumerateArray().Take(MostEntries))
                    if (DateTimeOffset.TryParse(entry.Get("date").Text(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at)
                        && at <= now && at >= best)
                        (best, shown) = (at, entry);
            }
            string Take(string key) => Cut(shown.Get(key).Text() ?? root.Get(key).Text() ?? "");
            var rows = new List<FeedRow>();
            if ((shown.Get("rows") ?? root.Get("rows")) is { ValueKind: JsonValueKind.Array } list)
                foreach (var row in list.EnumerateArray().Take(MostRows))
                    rows.Add(new FeedRow(Cut(row.Get("label").Text() ?? ""), Cut(row.Get("value").Text() ?? ""),
                        row.Get("progress").Number() is { } p ? Math.Clamp(p, 0, 1) : null));
            var link = shown.Get("link").Text() ?? root.Get("link").Text();
            var web = Uri.TryCreate(link, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp);
            return new FeedEntry(Take("title") is { Length: > 0 } title ? title : Path.GetFileNameWithoutExtension(name), Take("value"), Take("caption"), rows, web ? address!.AbsoluteUri : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string Cut(string text)
    {
        var clean = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
        if (clean.Length <= MostText) return clean;
        var end = char.IsHighSurrogate(clean[MostText - 1]) ? MostText - 1 : MostText; // never half a character
        return clean[..end] + "…";
    }
}
