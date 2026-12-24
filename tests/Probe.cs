using System.Diagnostics;

namespace DeskShelf;

/// <summary>
/// What the app widgets find on this computer: for checking by hand on a real machine. Counts and figures
/// only, never a window title or a file name.
/// </summary>
internal static class Probe
{
    public static void Run(string file, string[] names)
    {
        var lines = new List<string>();
        var installed = Apps.Installed();
        foreach (var wanted in names)
        {
            var match = installed.FirstOrDefault(a => a.Name.StartsWith(wanted, StringComparison.OrdinalIgnoreCase));
            if (match.Id is null) { lines.Add($"{wanted}: not installed"); continue; }
            var path = Board.StorePrefix + match.Id;
            Board.Labels[path] = match.Name;
            var clock = Stopwatch.StartNew();
            var app = AppProbe.Resolve(path);
            var content = AppContent.Of(app, DateTime.Now);
            var first = clock.ElapsedMilliseconds;
            clock.Restart();
            AppContent.Of(app, DateTime.Now);
            lines.Add($"{match.Name}: program={(app.Exe is null ? "-" : Path.GetFileName(app.Exe))} extra={AppContent.HasExtra(app)} value='{content.Value}' caption='{content.Caption}' " +
                      $"rows={content.Rows.Count} open={content.Rows.Count(r => r.Live)} first={first}ms again={clock.ElapsedMilliseconds}ms");
        }
        // What opening the gallery costs: every app on the board is looked up.
        if (Board.Load(Paths.State) is { } board)
        {
            Board.Labels = board.Names;
            var clock = Stopwatch.StartNew();
            var windows = AppProbe.Windows();
            var apps = board.AllTiles.SelectMany(t => t.Apps).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();
            foreach (var path in apps)
            {
                var app = AppProbe.Resolve(path);
                if (!windows.Any(w => AppProbe.Owns(app, w)) && app.AppId is { } id) AppProbe.Recent(id, 1);
            }
            lines.Add($"gallery lookup: {apps.Count} apps on the board in {clock.ElapsedMilliseconds}ms");
        }
        File.WriteAllLines(file, lines);
    }
}
