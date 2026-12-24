using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;

namespace DeskShelf;

/// <summary>Something a block of a hand-built widget can show: its label and its usual size in grid units.</summary>
internal sealed record Piece(string Id, string Label, int W, int H);

/// <summary>
/// Where the blocks of a hand-built widget get their data. Every source gives the same Content as an app
/// widget, and its pieces are whatever is in it, so a new source needs no new drawing.
/// </summary>
internal static class Sources
{
    public const string System = "system", App = "app:", File = "file:", Button = "button", Text = "text";

    private static readonly Dictionary<string, AppRef> Known = new(StringComparer.OrdinalIgnoreCase);

    public static Content? Read(string source, DateTime now)
    {
        if (source == System) return SystemContent(now);
        if (source.StartsWith(App, StringComparison.Ordinal)) return ForApp(source[App.Length..], now);
        if (!source.StartsWith(File, StringComparison.Ordinal) || AppContent.FromFile(source[File.Length..], now) is not { } feed) return null;
        return feed with { Stats = feed.Rows.Where(r => r.Label.Length > 0).Select(r => r with { Key = r.Label }).ToList() };
    }

    public static List<Piece> Pieces(string source, Content? content)
    {
        var pieces = new List<Piece>();
        if (content is null) return pieces;
        var app = source.StartsWith(App, StringComparison.Ordinal);
        if (content.Value.Length > 0) pieces.Add(new Piece("headline", "Headline", 4, 2));
        pieces.AddRange(content.Figures.Select(f => new Piece("stat:" + f.Key, f.Label, 2, 2)));
        if (app || content.Rows.Count > 0) pieces.Add(new Piece("list", app ? "Windows and recent" : "List", 4, 3));
        if (content.Tap is not null) pieces.Add(new Piece("open", "Open button", 2, 2));
        return pieces;
    }

    private static Content ForApp(string path, DateTime now)
    {
        AppRef? app;
        lock (Known)
            if (!Known.TryGetValue(path, out app) || (app.Exe is not null && !global::System.IO.File.Exists(app.Exe)))
            {
                app = AppProbe.Resolve(path);
                if (Apps.Latest is not null) Known[path] = app;
            }
        var content = AppContent.Of(app, now);
        var stats = content.Figures.ToList();
        stats.Add(new Item("windows open", content.Rows.Count(r => r.Live).ToString(), Key: "windows"));
        if (MemoryOf(app) is var bytes and > 0)
            stats.Add(new Item("memory", bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes >> 20} MB", Key: "memory"));
        return content with { Stats = stats };
    }

    private static readonly Dictionary<string, (long At, long Bytes)> Weighed = new(StringComparer.OrdinalIgnoreCase);

    // Going through every process is costly, so each app is weighed once in a while.
    private static long MemoryOf(AppRef app)
    {
        var now = Environment.TickCount64;
        lock (Weighed)
            if (Weighed.TryGetValue(app.Path, out var last) && now - last.At < 15000) return last.Bytes;
        var bytes = Weigh(app);
        lock (Weighed) Weighed[app.Path] = (now, bytes);
        return bytes;
    }

    // What all of the app's processes hold, as Task Manager's working set would add up.
    private static long Weigh(AppRef app)
    {
        var store = app.AppId?.Contains('!') == true;
        if (!store && app.Exe is null) return 0;
        var name = store ? null : global::System.IO.Path.GetFileNameWithoutExtension(app.Exe);
        long total = 0;
        foreach (var process in name is null ? Process.GetProcesses() : Process.GetProcessesByName(name))
            using (process)
            {
                try
                {
                    var same = store ? string.Equals(RunningIcons.PackagedId((uint)process.Id), app.AppId, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(RunningIcons.ImagePath((uint)process.Id), app.Exe, StringComparison.OrdinalIgnoreCase);
                    if (same) total += process.WorkingSet64;
                }
                catch (InvalidOperationException) { } // ended meanwhile
            }
        return total;
    }

    // ---- this computer ----

    private static long _idle, _busy, _down, _up, _at;

    private static readonly object Gate = new();
    private static Content? _system;

    // Rates are the change since the last reading, so every widget shares one reading.
    private static Content SystemContent(DateTime now)
    {
        lock (Gate)
        {
            if (_system is null || Environment.TickCount64 - _at >= 2000) _system = Measure(now);
            return _system;
        }
    }

    private static Content Measure(DateTime now)
    {
        var stats = new List<Item>
        {
            new("time", now.ToString("t", CultureInfo.CurrentCulture), Key: "time"),
            new("date", now.ToString("ddd d MMM", CultureInfo.CurrentCulture), Key: "date")
        };
        var (idle, busy) = Widgets.ProcessorTimes();
        var share = _busy > 0 && busy > _busy ? Math.Clamp(1 - (double)(idle - _idle) / (busy - _busy), 0, 1) : 0;
        (_idle, _busy) = (idle, busy);
        stats.Add(new Item("processor", $"{share * 100:0}%", share, Key: "cpu"));
        var memory = Widgets.MemoryLoad();
        stats.Add(new Item("memory", $"{memory}%", memory / 100.0, Key: "memory"));
        try
        {
            var drive = new DriveInfo(global::System.IO.Path.GetPathRoot(Environment.SystemDirectory)!);
            var used = drive.TotalSize > 0 ? 1 - (double)drive.AvailableFreeSpace / drive.TotalSize : 0;
            stats.Add(new Item("disk used", $"{used * 100:0}%", used, Key: "disk"));
            stats.Add(new Item("disk free", $"{drive.AvailableFreeSpace >> 30} GB", Key: "free"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (Widgets.BatteryLevel() is { } battery) stats.Add(new Item("battery", $"{battery}%", battery / 100.0, Key: "battery"));
        try
        {
            long down = 0, up = 0;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var s = n.GetIPStatistics();
                (down, up) = (down + s.BytesReceived, up + s.BytesSent);
            }
            var tick = Environment.TickCount64;
            var seconds = Math.Max(0.1, (tick - _at) / 1000.0);
            stats.Add(new Item("download", Widgets.Rate(_at == 0 ? 0 : Math.Max(0, down - _down) / seconds), Key: "down"));
            stats.Add(new Item("upload", Widgets.Rate(_at == 0 ? 0 : Math.Max(0, up - _up) / seconds), Key: "up"));
            (_down, _up, _at) = (down, up, tick);
        }
        catch (NetworkInformationException) { } // an adapter went away mid-read
        var awake = TimeSpan.FromMilliseconds(Environment.TickCount64);
        stats.Add(new Item("up for", awake.TotalDays >= 1 ? $"{(int)awake.TotalDays} d {awake.Hours} h" : $"{awake.Hours} h {awake.Minutes} m", Key: "uptime"));
        return new Content("This computer", Stats: stats);
    }
}
