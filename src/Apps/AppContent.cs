namespace DeskShelf;

/// <summary>What a click in a widget does. Nothing else can be done from one.</summary>
internal sealed record Tap(string? Open = null, string? With = null, IntPtr Window = default, string? App = null);

internal sealed record Item(string Label, string Value = "", double? Progress = null, bool Live = false, Tap? Tap = null, string Key = "");

/// <summary>
/// What one widget shows. Every app widget, whatever the app and whoever wrote its data, is one of these,
/// drawn the same way at every size: a headline, then rows. The stats are single figures a person can put
/// on a widget of their own, each found again by its key.
/// </summary>
internal sealed record Content(string Title, string Value = "", string Caption = "", IReadOnlyList<Item>? Items = null, Tap? Tap = null, IReadOnlyList<Item>? Stats = null)
{
    public IReadOnlyList<Item> Rows => Items ?? Array.Empty<Item>();
    public IReadOnlyList<Item> Figures => Stats ?? Array.Empty<Item>();
}

/// <summary>Something an app keeps that is worth more than its list of windows.</summary>
internal interface IExtra
{
    bool Fits(AppRef app);

    /// <summary>The headline and the rows that come before the app's open windows.</summary>
    Content Add(AppRef app, Content basic, DateTime now);
}

/// <summary>Puts an app's widget together: what Windows knows about it, plus any extra it has.</summary>
internal static class AppContent
{
    private const int Most = 12;

    public static readonly IExtra[] Extras = { new ClaudeExtra(), new CodexExtra(), new JetBrainsExtra() };

    public static bool HasExtra(AppRef app) => Extras.Any(e => e.Fits(app));

    public static Content Of(AppRef app, DateTime now)
    {
        var windows = AppProbe.Windows().Where(w => AppProbe.Owns(app, w) && w.Title.Length > 0).ToList();
        var rows = windows.Take(Most).Select(w => new Item(w.Title, Live: true, Tap: new Tap(Window: w.Handle))).ToList();
        if (app.AppId is { } id)
            rows.AddRange(AppProbe.Recent(id, Most - Math.Min(rows.Count, 6))
                .Where(r => windows.All(w => !w.Title.StartsWith(r.Name, StringComparison.OrdinalIgnoreCase)) && Opening.Allowed(r.Target, app.Exe))
                .Select(r => new Item(r.Name, Tap: new Tap(Open: r.Target, With: app.Exe))));
        var basic = new Content(app.Name, "",
            windows.Count == 0 ? "not open" : $"{windows.Count} open",
            rows,
            // The widget's face takes you to the app: its window if it has one, else it starts it.
            windows.Count > 0 ? new Tap(Window: windows[0].Handle) : new Tap(App: app.Path));
        foreach (var extra in Extras.Where(e => e.Fits(app)))
        {
            try { return extra.Add(app, basic, now); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"app widget: {e.GetType().Name}"); }
        }
        return basic;
    }

    /// <summary>A widget file written by any program or script.</summary>
    public static Content? FromFile(string name, DateTime now) =>
        WidgetFile.Read(name, now) is not { } feed ? null : new Content(feed.Title, feed.Value, feed.Caption,
            feed.Rows.Select(r => new Item(r.Label, r.Value, r.Progress)).ToList(), feed.Link is null ? null : new Tap(Open: feed.Link));

    internal static string Short(long n) => n >= 1_000_000 ? $"{n / 1e6:0.0}M" : n >= 1000 ? $"{n / 1e3:0}k" : n.ToString();

    internal static string Ago(DateTime then, DateTime now)
    {
        var d = now - then;
        return d < AppSources.Working ? "now" : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes} min" : d.TotalHours < 24 ? $"{(int)d.TotalHours} h" : $"{(int)d.TotalDays} d";
    }
}

internal sealed class ClaudeExtra : IExtra
{
    private readonly ClaudeReader _reader = new();

    public bool Fits(AppRef app) =>
        (app.AppId?.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase) == true || app.Name.Equals("Claude", StringComparison.OrdinalIgnoreCase))
        && Directory.Exists(AppSources.ClaudeFolder);

    public Content Add(AppRef app, Content basic, DateTime now)
    {
        var today = _reader.Read(AppSources.ClaudeFolder, now);
        var busy = today.Sessions.Count(s => s.Busy);
        var sessions = today.Sessions.GroupBy(s => s.Project).Select(g => g.OrderByDescending(s => s.LastWrite).First())
            .Take(8).Select(s => new Item(s.Project, AppContent.Ago(s.LastWrite, now), Live: s.Busy)).ToList();
        return basic with
        {
            Value = AppContent.Short(today.Tokens),
            Caption = busy > 0 ? $"tokens today · {busy} working" : "tokens today",
            Items = sessions,
            Stats = new Item[]
            {
                new("tokens today", AppContent.Short(today.Tokens), Key: "tokens"),
                new("written today", AppContent.Short(today.Output), Key: "output"),
                new("working now", busy.ToString(), Key: "working")
            }
        };
    }
}

internal sealed class CodexExtra : IExtra
{
    public bool Fits(AppRef app) =>
        (app.AppId?.StartsWith("OpenAI.Codex", StringComparison.OrdinalIgnoreCase) == true || app.Name.Equals("Codex", StringComparison.OrdinalIgnoreCase))
        && Directory.Exists(AppSources.CodexFolder);

    public Content Add(AppRef app, Content basic, DateTime now)
    {
        if (CodexReader.Read(AppSources.CodexFolder, now) is not { } codex || (codex.First is null && codex.Second is null))
            return basic with { Value = "", Caption = "no usage figures yet" };
        var rows = new List<Item>();
        var stats = new[] { (codex.First, "short"), (codex.Second, "week") }.Where(l => l.Item1 is not null)
            .Select(l => new Item($"{Window(l.Item1!).ToLowerInvariant()} limit", $"{l.Item1!.Used:0}%", l.Item1.Used / 100, Key: l.Item2)).ToList();
        foreach (var limit in new[] { codex.First, codex.Second })
        {
            if (limit is null) continue;
            var resets = limit.Resets <= now ? "" : limit.Resets.Date == now.Date ? $" · resets {limit.Resets:t}" : $" · resets {limit.Resets:ddd}";
            rows.Add(new Item(Window(limit) + resets, $"{limit.Used:0}%", limit.Used / 100));
        }
        var first = codex.First ?? codex.Second!;
        var age = AppContent.Ago(codex.AsOf, now);
        return basic with
        {
            Value = $"{first.Used:0}%",
            Caption = $"of the {Window(first).ToLowerInvariant()} limit" + (age == "now" ? "" : $" · {age} ago"),
            Items = rows,
            Stats = stats
        };
    }

    private static string Window(Limit l) => l.Window.TotalDays >= 6 ? "Weekly" : l.Window.TotalHours >= 1 ? $"{l.Window.TotalHours:0}-hour" : "Current";
}

internal sealed class JetBrainsExtra : IExtra
{
    private static (string Folder, string Name, string Program)? Product(AppRef app)
    {
        var program = app.Exe is { } exe ? System.IO.Path.GetFileName(exe) : null;
        foreach (var p in JetBrainsReader.Products)
            if (p.Program.Equals(program, StringComparison.OrdinalIgnoreCase) || (program is null && app.Name.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)))
                return p;
        return null;
    }

    public bool Fits(AppRef app) => Product(app) is not null && Directory.Exists(AppSources.JetBrainsFolder);

    public Content Add(AppRef app, Content basic, DateTime now)
    {
        var name = Product(app)!.Value.Name;
        var projects = JetBrainsReader.Read(AppSources.JetBrainsFolder, AppSources.Home).Where(p => p.Product == name && Opening.Allowed(p.Path, app.Exe)).Take(10).ToList();
        if (projects.Count == 0) return basic;
        var open = basic.Rows.Where(r => r.Live).ToList();
        // An open project is its window; the others are started in the IDE.
        var rows = projects.Select(p => open.FirstOrDefault(w => w.Label.StartsWith(p.Name + " ", StringComparison.OrdinalIgnoreCase) || w.Label.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) is { } window
            ? new Item(p.Name, Live: true, Tap: window.Tap)
            : new Item(p.Name, AppContent.Ago(p.Opened, now), Tap: new Tap(Open: p.Path, With: app.Exe))).ToList();
        var latest = rows[0];
        return basic with
        {
            Items = rows.OrderByDescending(r => r.Live).ToList(),
            Stats = new Item[] { new("latest project", latest.Label, Tap: latest.Tap, Key: "latest") }
        };
    }
}
