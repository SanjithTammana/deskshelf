using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- agenda ----

    // A calendar's private link is as good as its password, so the layout file only holds it encrypted
    // for this Windows account.
    public static string Seal(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));

    public static string Unseal(string sealed_)
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(sealed_), null, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; } // a layout from another account
    }

    private const long MostCalendarBytes = 6_000_000;

    // A link, or a .ics file on this computer.
    private static async Task<(string? Text, bool Failed)> CalendarText(string source)
    {
        if (Feed.Https(source) is { } address) return await Feed.Read(address, TimeSpan.FromMinutes(15), keep: TimeSpan.FromHours(12)); // a revoked link must not show old meetings for ever
        // Off the screen's thread: the file may be on a drive that takes a minute to say it is away.
        return await Task.Run<(string?, bool)>(() =>
        {
            try
            {
                if (new FileInfo(source) is not { Exists: true, Length: <= MostCalendarBytes }) return (null, true);
                return (File.ReadAllText(source), false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (null, true); }
        });
    }

    private static FrameworkElement Agenda(Tile t, Action? setUp)
    {
        var box = new Grid { Margin = new Thickness(14, 10, 14, 10), ClipToBounds = true };
        var source = Unseal(Option(t, "source", ""));
        if (source.Length == 0)
        {
            box.Children.Add(Ask("Agenda", "Add calendar", setUp));
            return box;
        }
        var busy = false;
        (string? Text, DateTime Day, string Zone, List<Ics.Event> Events) read = (null, default, "", new());
        Live(box, 60, async () =>
        {
            if (busy) return; // the last round is still reading
            busy = true;
            try
            {
                var (text, failed) = await CalendarText(source);
                var now = DateTime.Now;
                // Reading a large calendar takes a moment; do it off the thread that draws, and only
                // when there is something new to read.
                var zone = TimeZoneInfo.Local.Id;
                if (text is not null && (text != read.Text || now.Date != read.Day || zone != read.Zone))
                    read = (text, now.Date, zone, await Task.Run(() => Ics.Read(text, now.Date, now.Date.AddDays(14))));
                box.Children.Clear();
                box.Children.Add(text is null ? Waiting("Agenda", failed)
                    : List(read.Events.Where(e => e.End > now || (e.End == e.Start && e.Start >= now)).ToList(), now, t.W, t.H));
            }
            catch (Exception e) { Log.Write($"agenda: {e.GetType().Name} {e.HResult:X8}"); }
            finally { busy = false; }
        });
        return box;
    }

    private static FrameworkElement List(List<Ics.Event> events, DateTime now, int w, int h)
    {
        var list = new StackPanel { VerticalAlignment = h == 1 ? VerticalAlignment.Center : VerticalAlignment.Top };
        var width = w * 104 - 40;
        TextBlock Line(string text, double size, bool dim = false)
        {
            var line = Look.Text(text, size, dim ? Look.Dim : Look.Ink);
            line.MaxWidth = width;
            return line;
        }
        if (events.Count == 0)
        {
            list.VerticalAlignment = VerticalAlignment.Center;
            var free = Look.Label("Nothing coming up", 9);
            free.MaxWidth = width;
            list.Children.Add(free);
            return list;
        }
        var room = h * 104 - 32; // what is left after the margins
        var used = 0;
        DateTime? heading = null;
        foreach (var e in events)
        {
            // An event that began earlier and is still going belongs under today.
            var day = e.Start.Date < now.Date ? now.Date : e.Start.Date;
            var title = day != heading;
            var needs = 29 + (title && h > 1 ? 17 : 0);
            if (used + needs > room && used > 0) break;
            used += needs;
            var name = day == now.Date ? "Today" : day == now.Date.AddDays(1) ? "Tomorrow" : day.ToString("ddd d MMM", CultureInfo.CurrentCulture);
            if (title && h > 1)
            {
                var label = Line(name.ToUpperInvariant(), 8, true);
                label.Margin = new Thickness(0, heading is null ? 0 : 5, 0, 1);
                list.Children.Add(label);
            }
            heading = day;
            var running = !e.AllDay && e.Start <= now;
            var time = e.AllDay ? "All day" : running ? "Now, until " + e.End.ToString("t", CultureInfo.CurrentCulture) : e.Start.ToString("t", CultureInfo.CurrentCulture);
            if (h == 1) time = $"{name} · {time}";
            list.Children.Add(Line(e.Title, 10.5));
            var detail = Line(e.Where.Length > 0 && w > 2 ? $"{time} · {e.Where}" : time, 8.5, true);
            if (running) detail.Foreground = Look.Red;
            detail.Margin = new Thickness(0, 0, 0, 3);
            list.Children.Add(detail);
            if (h == 1) break;
        }
        return list;
    }
}
