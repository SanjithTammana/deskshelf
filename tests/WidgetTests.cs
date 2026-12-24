using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace DeskShelf;

/// <summary>The calendar reader, the weather reader and their widgets, fed from memory: nothing is fetched.</summary>
internal static class WidgetTests
{
    private static readonly TimeZoneInfo Central = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    private static string Calendar(params string[] events) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Concat(events.Select(e => "BEGIN:VEVENT\r\n" + e.Replace("\n", "\r\n") + "\r\nEND:VEVENT\r\n")) + "END:VCALENDAR\r\n";

    private static List<Ics.Event> Read(string text, string from, string to) =>
        Ics.Read(text, DateTime.Parse(from, CultureInfo.InvariantCulture), DateTime.Parse(to, CultureInfo.InvariantCulture), Central);

    private static string Days(IEnumerable<Ics.Event> events) => string.Join(" ", events.Select(e => e.Start.ToString("MM-dd", CultureInfo.InvariantCulture)));

    public static void Calendars(Action<bool, string> check)
    {
        var one = Read(Calendar("UID:a\nSUMMARY:Call\nDTSTART:20261224T180000Z\nDTEND:20261224T190000Z"), "2026-12-24", "2026-12-26");
        check(one is [{ Title: "Call" }] && one[0].Start == new DateTime(2026, 12, 24, 12, 0, 0) && one[0].End.Hour == 13, "a UTC time is shown in local time");

        var day = Read(Calendar("UID:b\nSUMMARY:Holiday\nDTSTART;VALUE=DATE:20261225\nDTEND;VALUE=DATE:20261226"), "2026-12-24", "2026-12-28");
        check(day is [{ AllDay: true }] && day[0].Start == new DateTime(2026, 12, 25) && day[0].End == new DateTime(2026, 12, 26), "an all-day event keeps its date");

        var east = Read(Calendar("UID:c\nSUMMARY:East\nDTSTART;TZID=America/New_York:20261224T100000\nDURATION:PT45M"), "2026-12-24", "2026-12-25");
        var windows = Read(Calendar("UID:c\nSUMMARY:East\nDTSTART;TZID=Eastern Standard Time:20261224T100000\nDTEND;TZID=Eastern Standard Time:20261224T110000"), "2026-12-24", "2026-12-25");
        check(east.Count == 1 && east[0].Start.Hour == 9 && east[0].End == east[0].Start.AddMinutes(45) && windows.Count == 1 && windows[0].Start.Hour == 9, "other time zones are converted, by either kind of zone name, with a duration or an end");

        const string weekly = "UID:w\nSUMMARY:Class\nDTSTART:20261207T090000\nDTEND:20261207T100000\nRRULE:FREQ=WEEKLY;BYDAY=MO,WE,FR;COUNT=5";
        check(Days(Read(Calendar(weekly), "2026-12-01", "2027-02-01")) == "12-07 12-09 12-11 12-14 12-16", "a weekly class on set days stops after its count");
        check(Days(Read(Calendar(weekly + "\nEXDATE:20261209T090000,20261214T090000"), "2026-12-01", "2027-02-01")) == "12-07 12-11 12-16", "skipped dates are left out");

        var changed = Read(Calendar(weekly,
            "UID:w\nSUMMARY:Class moved\nRECURRENCE-ID:20261209T090000\nDTSTART:20261210T140000\nDTEND:20261210T150000",
            "UID:w\nSUMMARY:Class\nRECURRENCE-ID:20261211T090000\nDTSTART:20261211T090000\nSTATUS:CANCELLED"), "2026-12-01", "2027-02-01");
        check(Days(changed) == "12-07 12-10 12-14 12-16" && changed[1].Title == "Class moved" && changed[1].Start.Hour == 14, "a moved occurrence appears once, at its new time; a cancelled one not at all");

        string Rule(string start, string rule) => Calendar($"UID:r\nSUMMARY:R\nDTSTART;VALUE=DATE:{start}\nRRULE:{rule}");
        check(Days(Read(Rule("20260113", "FREQ=MONTHLY;BYDAY=2TU"), "2026-01-01", "2026-04-01")) == "01-13 02-10 03-10", "the second Tuesday of each month");
        check(Days(Read(Rule("20260130", "FREQ=MONTHLY;BYDAY=-1FR"), "2026-01-01", "2026-04-01")) == "01-30 02-27 03-27", "the last Friday of each month");
        check(Days(Read(Rule("20260131", "FREQ=MONTHLY;BYMONTHDAY=-1"), "2026-01-01", "2026-04-01")) == "01-31 02-28 03-31", "the last day of each month");
        check(Days(Read(Rule("20260131", "FREQ=MONTHLY"), "2026-01-01", "2026-06-01")) == "01-31 03-31 05-31", "monthly on the 31st skips short months");
        check(Days(Read(Rule("20260129", "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1"), "2026-02-01", "2026-05-01")) == "02-27 03-31 04-30", "the last working day of each month");
        check(Read(Rule("20240229", "FREQ=YEARLY"), "2024-01-01", "2033-01-01").Select(e => e.Start.Year).SequenceEqual(new[] { 2024, 2028, 2032 }), "a leap-day anniversary only in leap years");
        check(Days(Read(Rule("20000101", "FREQ=DAILY"), "2026-12-24", "2026-12-27")) == "12-24 12-25 12-26", "a daily event begun decades ago is found at once");
        check(Days(Read(Rule("20260105", "FREQ=WEEKLY;INTERVAL=2"), "2026-12-01", "2026-12-31")) == "12-07 12-21", "every other week keeps its step far from the start");
        check(Days(Read(Rule("20261201", "FREQ=DAILY;UNTIL=20261203"), "2026-12-01", "2026-12-31")) == "12-01 12-02 12-03", "a repeat ends on its last date");
        check(Days(Read(Rule("20261223", "FREQ=DAILY;INTERVAL=3;COUNT=3"), "2026-12-25", "2027-01-31")) == "12-26 12-29", "a counted repeat counts from its first day, seen or not");

        var clocks = Read(Calendar("UID:d\nSUMMARY:Nine\nDTSTART;TZID=America/Chicago:20260301T090000\nRRULE:FREQ=WEEKLY;COUNT=3"), "2026-03-01", "2026-04-01");
        check(clocks.Count == 3 && clocks.All(e => e.Start.Hour == 9), "a weekly time stays put when the clocks change");
        var gap = Read(Calendar("UID:g\nSUMMARY:Gap\nDTSTART;TZID=America/Chicago:20260308T023000"), "2026-03-08", "2026-03-09");
        check(gap is [{ Start.Hour: 3 }], "a time the clocks skip over still appears");

        var folded = Read(Calendar("UID:f\nSUMMARY:Study group\\, room\n  4\\; bring notes\nLOCATION:GDC\\n2.216\nDTSTART:20261224T090000\nBEGIN:VALARM\nSUMMARY:Alarm\nTRIGGER:-PT10M\nEND:VALARM"), "2026-12-24", "2026-12-25");
        check(folded is [{ Title: "Study group, room 4; bring notes", Where: "GDC 2.216" }], "folded lines and escapes are read, and a reminder inside the event is ignored");

        var early = Read(Calendar("UID:e\nSUMMARY:Extra\nRDATE:20261228T180000Z\nDTSTART:20261224T180000Z"), "2026-12-24", "2026-12-30");
        check(Days(early) == "12-24 12-28" && early.All(e => e.Start.Hour == 12), "extra dates written before the start are read the same way");
        check(Read(Rule("20260105", "FREQ=YEARLY;BYDAY=MO"), "2026-01-01", "2027-01-01").Count == 52, "a yearly rule naming only a weekday covers the whole year");
        var skipped = Read(Calendar("UID:s\nSUMMARY:S\nDTSTART;TZID=America/Chicago:20260307T023000\nRRULE:FREQ=DAILY;COUNT=3"), "2026-03-01", "2026-04-01");
        check(Days(skipped) == "03-07 03-09 03-10", "a repeat that lands in the skipped hour does not use up a turn");
        check(Days(Read(Rule("20260105", "FREQ=YEARLY;BYWEEKNO=20"), "2026-01-01", "2030-01-01")) == "01-05", "a rule we do not work out shows its first date, not invented ones");
        var heavy = Calendar(Enumerable.Range(0, 4000).Select(i => $"UID:h{i}\nSUMMARY:H\nDTSTART:19000101T090000\nRRULE:FREQ=DAILY;COUNT=100000").ToArray());
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var capped = Read(heavy, "2026-12-01", "2027-01-01");
        check(capped.Count <= 2000 && clock.ElapsedMilliseconds < 5000, $"a calendar built to be slow is cut off ({clock.ElapsedMilliseconds} ms)");

        var greedy = Calendar(Enumerable.Range(0, 200).Select(i => $"UID:g{i}\nSUMMARY:G\nDTSTART:19000101T090000\nRRULE:FREQ=YEARLY;COUNT=100000;BYDAY={string.Join(",", Enumerable.Repeat("MO,TU,WE", 700))}").ToArray());
        clock.Restart();
        var bounded = Read(greedy, "2026-12-01", "2027-01-01");
        check(bounded.Count <= 2000 && clock.ElapsedMilliseconds < 8000, $"a rule that repeats its own days is cut off too ({clock.ElapsedMilliseconds} ms)");

        var junk = new[] { "", "not a calendar", "BEGIN:VEVENT", "BEGIN:VEVENT\nDTSTART:soon\nEND:VEVENT",
            Calendar("UID:x\nSUMMARY:X\nDTSTART:99991231T235959Z"), Calendar("UID:y\nDTSTART:20261224T090000\nRRULE:FREQ=NEVER"),
            Calendar("UID:z\nDTSTART:20261224T090000\nRRULE:FREQ=YEARLY;INTERVAL=999999999;BYMONTH=13;BYDAY=XX\nDURATION:P999999999999W") };
        var survived = 0;
        foreach (var text in junk)
            try { Read(text, "2026-12-01", "2027-01-01"); survived++; }
            catch (Exception e) { Log.Write("junk calendar: " + e); }
        check(survived == junk.Length, $"damaged calendars are read as far as they can be, never a crash ({survived} of {junk.Length})");
    }

    private const string Forecast = """
        {"current":{"temperature_2m":71.6,"weather_code":2},"daily":{"time":["2026-12-24","2026-12-25","2026-12-26","2026-12-27"],
        "weather_code":[2,61,0,95],"temperature_2m_max":[74.4,65.2,58.9,61.0],"temperature_2m_min":[55.1,48.7,40.2,44.0]}}
        """;

    private const string Places = """{"results":[{"name":"Austin","admin1":"Texas","country":"United States","latitude":30.26715,"longitude":-97.74306}]}""";

    public static async Task Run(Action<bool, string> check, BoardWindow window, string output, Action<FrameworkElement, string> snapshot)
    {
        Calendars(check);

        var read = Widgets.ReadForecast(Forecast);
        check(read is { Now: 72, Code: 2 } && read.Days.Count == 4 && read.Days[1] is { High: 65, Low: 49, Code: 61 }, "a forecast is read");
        check(Widgets.ReadForecast("{}") is null && Widgets.ReadForecast("<html>") is null && Widgets.ReadForecast("""{"current":1,"daily":2}""") is null, "a bad reply shows nothing rather than failing");
        var places = Widgets.ReadPlaces(Places);
        check(places is [{ Name: "Austin", Detail: "Texas, United States" }] && Widgets.ReadPlaces("""{"generationtime_ms":1}""").Count == 0 && Widgets.ReadPlaces("oops").Count == 0, "a city search is read, including an empty one");
        check(Feed.Https("webcal://example.com/a.ics")?.Scheme == "https" && Feed.Https("http://example.com/a.ics") is null && Feed.Https(@"C:\a.ics") is null && Feed.Https("nonsense") is null, "only encrypted addresses are fetched");

        const string secret = "https://calendar.example.invalid/private-abc123/basic.ics";
        var sealed_ = Widgets.Seal(secret);
        check(!sealed_.Contains("private-abc123") && Widgets.Unseal(sealed_) == secret && Widgets.Unseal("bm90IHNlYWxlZA==") == "" && Widgets.Unseal("%%%") == "", "a calendar link is stored encrypted, and an unreadable one is treated as unset");

        var now = DateTime.Now;
        string At(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        var calendar = Calendar(
            $"UID:1\nSUMMARY:Office hours\nLOCATION:GDC 2.216\nDTSTART:{At(now.AddMinutes(-20))}\nDTEND:{At(now.AddMinutes(40))}",
            $"UID:2\nSUMMARY:Gym\nDTSTART:{At(now.Date.AddDays(1).AddHours(17))}\nDTEND:{At(now.Date.AddDays(1).AddHours(18))}",
            $"UID:3\nSUMMARY:Project due\nDTSTART;VALUE=DATE:{now.Date.AddDays(3):yyyyMMdd}");
        var asked = new List<string>();
        var online = true;
        var real = Feed.Fetch;
        Feed.Fetch = address =>
        {
            asked.Add(address.Host);
            if (!online) return Task.FromException<string>(new System.Net.Http.HttpRequestException("offline"));
            return Task.FromResult(address.Host.StartsWith("geocoding") ? Places : address.Host == "api.open-meteo.com" ? Forecast : calendar);
        };
        Feed.Forget();

        var board = window.Board;
        board.Tiles.Clear();
        board.Page = 0;
        var x = 0;
        Tile Add(string kind, int w, int h, int y)
        {
            var tile = board.Put(new Tile { Kind = kind, W = w, H = h }, x, y);
            x += w;
            return tile;
        }
        var weather = new[] { Add("weather", 1, 1, 0), Add("weather", 2, 1, 0), Add("weather", 2, 2, 0), Add("weather", 4, 2, 0) };
        x = 0;
        var agenda = new[] { Add("agenda", 2, 1, 2), Add("agenda", 2, 2, 2), Add("agenda", 3, 3, 2), Add("agenda", 4, 2, 2) };
        window.Rebuild();
        check(asked.Count == 0, "a widget that has not been set up asks the network for nothing");

        foreach (var t in weather) window.SetCity(t, places[0]);
        check(weather[0].Options["lat"] == "30.267" && Widgets.ForecastAddress(weather[0])!.Query.Contains("latitude=30.267&longitude=-97.743"), "only a rounded city position is sent");
        check(!window.SetCalendar(agenda[0], "http://example.com/a.ics") && !window.SetCalendar(agenda[0], "hello") && !agenda[0].Options.ContainsKey("source"), "an unencrypted or meaningless address is refused");
        foreach (var t in agenda) check(window.SetCalendar(t, secret), $"calendar set on the {t.W}x{t.H} agenda");
        await Task.Delay(1500);
        snapshot(window.Surface, Path.Combine(output, "feeds.png"));
        var words = string.Join(" | ", Texts(window.Surface));
        check(words.Contains("72°") && words.Contains("AUSTIN") && words.Contains("Office hours") && words.Contains("Gym") && words.Contains("Project due"), "weather and agenda show what they were given");
        var saved = Path.Combine(output, "feeds.json");
        board.Save(saved);
        check(!File.ReadAllText(saved).Contains("private-abc123"), "the layout file does not hold the calendar link");

        var ics = Path.Combine(output, "term.ics");
        File.WriteAllText(ics, calendar);
        check(window.SetCalendar(agenda[1], ics), "a calendar file on this computer works too");

        online = false;
        var (kept, failed) = await Feed.Read(Widgets.ForecastAddress(weather[0])!, TimeSpan.Zero);
        check(failed && kept == Forecast, "when the network drops, the last forecast stays");
        var (none, down) = await Feed.Read(new Uri("https://never.example.invalid/"), TimeSpan.Zero);
        check(down && none is null, "and an address that never answered shows as not connected");

        Feed.Fetch = real;
        Feed.Forget();
        board.Tiles.Clear();
        window.Rebuild();
    }

    private static IEnumerable<string> Texts(DependencyObject root)
    {
        if (root is TextBlock text) yield return text.Text;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var found in Texts(child)) yield return found;
    }
}
