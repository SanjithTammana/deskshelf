using System.Globalization;
using System.Text;

namespace DeskShelf;

/// <summary>
/// Reads calendar files (RFC 5545) far enough for an agenda: single and repeating events, moved and
/// cancelled occurrences, time zones. Pure, so it can be tested without a calendar.
/// </summary>
internal static class Ics
{
    /// <summary>One occurrence, in the person's local time. All-day events end at the following midnight.</summary>
    public sealed record Event(string Title, DateTime Start, DateTime End, bool AllDay, string Where);

    // Limits on work and results, whatever the file says. Work is shared by all events in one reading.
    private const int MostEvents = 20_000, MostPeriods = 40_000, MostWork = 600_000, MostFound = 2_000;

    private sealed class Budget { public int Left = MostWork; }

    private sealed class Raw
    {
        public string Uid = "", Title = "", Where = "", Rule = "";
        public DateTime Start, End;
        public bool AllDay, Cancelled, HasStart, HasEnd;
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
        public TimeSpan? Length;
        public readonly List<DateTime> Skip = new(), Extra = new(); // instants in UTC, or dates
        public DateTime? Replaces;
        // Lines that depend on the start's time zone, which may come after them.
        public readonly List<(string Name, Dictionary<string, string> Parameters, string Value)> Later = new();
    }

    public static List<Event> Read(string text, DateTime from, DateTime to, TimeZoneInfo? local = null)
    {
        local ??= TimeZoneInfo.Local;
        var all = Parse(text, local);
        // A moved or cancelled occurrence is listed again under the same id; it stands in for the original.
        var moved = all.Where(e => e.Replaces is not null).Select(e => (e.Uid, e.Replaces!.Value)).ToHashSet();
        var found = new List<Event>();
        var work = new Budget();
        foreach (var e in all)
        {
            if (found.Count >= MostFound) break;
            if (!e.HasStart || e.Cancelled) continue;
            var length = e.Length ?? (e.HasEnd ? e.End - e.Start : e.AllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero);
            if (length < TimeSpan.Zero) length = TimeSpan.Zero;
            var skip = e.Skip.ToHashSet();

            void Offer(DateTime wall)
            {
                var instant = Instant(wall, e);
                if (e.Replaces is null && (skip.Contains(instant) || moved.Contains((e.Uid, instant)))) return;
                var start = e.AllDay ? wall.Date : TimeZoneInfo.ConvertTimeFromUtc(instant, local);
                var end = start + length;
                if (end <= from && !(length == TimeSpan.Zero && start >= from)) return;
                if (start >= to) return;
                found.Add(new Event(e.Title.Length > 0 ? e.Title : "(no title)", start, end, e.AllDay, e.Where));
            }

            if (e.Rule.Length == 0 || e.Replaces is not null) Offer(e.Start);
            else
                // A day of slack each side covers any difference between the event's zone and ours.
                foreach (var wall in Repeats(e, from - length - TimeSpan.FromDays(2), to + TimeSpan.FromDays(2), work))
                {
                    Offer(wall);
                    if (found.Count >= MostFound) break;
                }
            foreach (var extra in e.Extra) Offer(extra);
        }
        return found.Distinct().OrderBy(e => e.Start.Date).ThenBy(e => !e.AllDay).ThenBy(e => e.Start).ThenBy(e => e.Title, StringComparer.CurrentCulture).ToList();
    }

    private static DateTime Instant(DateTime wall, Raw e)
    {
        if (e.AllDay) return wall.Date;
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (e.Zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // the hour the clocks skip
        return TimeZoneInfo.ConvertTimeToUtc(wall, e.Zone);
    }

    // ---- reading the file ----

    private static List<Raw> Parse(string text, TimeZoneInfo local)
    {
        var events = new List<Raw>();
        Raw? now = null;
        var depth = 0; // alarms and the like sit inside events and have their own fields
        foreach (var line in Unfold(text))
        {
            var (name, parameters, value) = Split(line);
            if (name == "BEGIN")
            {
                if (now is not null) depth++;
                else if (value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)) now = new Raw { Zone = local };
                continue;
            }
            if (name == "END")
            {
                if (depth > 0) depth--;
                else if (now is not null && value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var (kind, how, written) in now.Later) Occasions(now, kind, how, written, local);
                    if (events.Count < MostEvents) events.Add(now);
                    now = null;
                }
                continue;
            }
            if (now is null || depth > 0) continue;
            switch (name)
            {
                case "UID": now.Uid = value; break;
                case "SUMMARY": now.Title = Unescape(value); break;
                case "LOCATION": now.Where = Unescape(value); break;
                case "STATUS": now.Cancelled = value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase); break;
                case "RRULE": now.Rule = value; break;
                case "DURATION": now.Length = Duration(value); break;
                case "DTSTART":
                    if (Time(value, parameters, local) is var (start, zone, allDay)) (now.Start, now.Zone, now.AllDay, now.HasStart) = (start, zone, allDay, true);
                    break;
                // Read once the whole event is known: the start, whose zone the end is kept in, may come later.
                case "DTEND" or "EXDATE" or "RDATE" or "RECURRENCE-ID":
                    now.Later.Add((name, parameters, value));
                    break;
            }
        }
        return events;
    }

    // Dates left out, added, or replaced by this event.
    private static void Occasions(Raw e, string name, Dictionary<string, string> parameters, string value, TimeZoneInfo local)
    {
        if (name == "DTEND")
        {
            if (Time(value, parameters, local) is not var (end, endZone, endDay)) return;
            var written = DateTime.SpecifyKind(end, DateTimeKind.Unspecified);
            if (!endDay && endZone.IsInvalidTime(written)) written = written.AddHours(1); // skipped by the clocks
            e.End = endDay || endZone.Equals(e.Zone) ? end : TimeZoneInfo.ConvertTime(written, endZone, e.Zone);
            e.HasEnd = true;
            return;
        }
        foreach (var one in value.Split(','))
        {
            if (Time(one, parameters, local) is not var (at, zone, day)) continue;
            var wall = DateTime.SpecifyKind(at, DateTimeKind.Unspecified);
            if (!day && zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
            var instant = day ? at.Date : TimeZoneInfo.ConvertTimeToUtc(wall, zone);
            if (name == "EXDATE") e.Skip.Add(instant);
            else if (name == "RECURRENCE-ID") e.Replaces = instant;
            else if (e.Extra.Count < MostFound) e.Extra.Add(day ? at : TimeZoneInfo.ConvertTime(wall, zone, e.Zone));
        }
    }

    // Long lines are folded onto following lines that begin with a space.
    private static IEnumerable<string> Unfold(string text)
    {
        var whole = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            var plain = line.TrimEnd('\r');
            if (plain.Length > 0 && plain[0] is ' ' or '\t') { whole.Append(plain, 1, plain.Length - 1); continue; }
            if (whole.Length > 0) yield return whole.ToString();
            whole.Clear().Append(plain);
        }
        if (whole.Length > 0) yield return whole.ToString();
    }

    // NAME;PARAM=value;PARAM="quoted: value":the rest
    private static (string Name, Dictionary<string, string> Parameters, string Value) Split(string line)
    {
        var parts = new List<string>();
        var quoted = false;
        var last = 0;
        var colon = -1;
        for (var i = 0; i < line.Length && colon < 0; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (!quoted && line[i] is ';' or ':')
            {
                parts.Add(line[last..i]);
                last = i + 1;
                if (line[i] == ':') colon = i;
            }
        }
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (colon < 0) return ("", parameters, "");
        foreach (var p in parts.Skip(1))
            if (p.Split('=', 2) is [var key, var v]) parameters[key] = v.Trim('"');
        return (parts[0].ToUpperInvariant(), parameters, line[(colon + 1)..]);
    }

    // Anyone can send an invitation: what it says is shown on one line, at a sensible length.
    private static string Unescape(string value) => BluetoothDevices.Clean(
        value.Replace("\\\\", "\u0001").Replace("\\n", " ").Replace("\\N", " ").Replace("\\,", ",").Replace("\\;", ";").Replace("\u0001", "\\"), 300).Trim();

    private static (DateTime Time, TimeZoneInfo Zone, bool AllDay)? Time(string value, Dictionary<string, string> parameters, TimeZoneInfo local)
    {
        value = value.Trim();
        var culture = CultureInfo.InvariantCulture;
        if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", culture, DateTimeStyles.None, out var day))
            return Sensible(day) ? (day, local, true) : null;
        var utc = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", culture, DateTimeStyles.None, out var time) || !Sensible(time)) return null;
        if (utc) return (time, TimeZoneInfo.Utc, false);
        var zone = local;
        if (parameters.TryGetValue("TZID", out var id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var named)) zone = named;
        return (time, zone, false);
    }

    // Years at the very ends of the range would overflow when shifted between zones.
    private static bool Sensible(DateTime t) => t.Year is > 1600 and < 3000;

    private static TimeSpan? Duration(string value)
    {
        var total = TimeSpan.Zero;
        var number = 0L;
        foreach (var c in value.ToUpperInvariant())
        {
            if (char.IsAsciiDigit(c)) { number = Math.Min(number * 10 + (c - '0'), 1_000_000); continue; }
            total += c switch
            {
                'W' => TimeSpan.FromDays(7 * number), 'D' => TimeSpan.FromDays(number),
                'H' => TimeSpan.FromHours(number), 'M' => TimeSpan.FromMinutes(number), 'S' => TimeSpan.FromSeconds(number),
                _ => TimeSpan.Zero
            };
            number = 0;
            if (total > TimeSpan.FromDays(3650)) return TimeSpan.FromDays(3650);
        }
        return value.StartsWith('-') ? TimeSpan.Zero : total;
    }

    // ---- repeating events ----

    private static IEnumerable<DateTime> Repeats(Raw e, DateTime from, DateTime to, Budget work)
    {
        var rule = e.Rule.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First()[1].ToUpperInvariant());
        string Get(string key) => rule.GetValueOrDefault(key, "");
        var frequency = Get("FREQ");
        // Rule parts we do not work out: better the first date alone than wrong ones.
        var unknown = rule.Keys.Any(k => k is "BYWEEKNO" or "BYYEARDAY" or "BYHOUR" or "BYMINUTE" or "BYSECOND");
        if (unknown || frequency is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) { yield return e.Start; yield break; }
        var every = int.TryParse(Get("INTERVAL"), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var i) && i > 0 ? Math.Min(i, 1000) : 1;
        var count = int.TryParse(Get("COUNT"), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var c) && c > 0 ? c : int.MaxValue;
        var until = DateTime.MaxValue;
        if (Get("UNTIL") is { Length: > 0 } last && Time(last, new(), e.Zone) is var (limit, limitZone, limitDay))
            until = limitDay ? limit.AddDays(1).AddSeconds(-1)
                : limitZone.Equals(e.Zone) ? limit : TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(limit, DateTimeKind.Unspecified), limitZone, e.Zone);

        var days = new List<(int Nth, DayOfWeek Day)>();
        foreach (var d in Get("BYDAY").Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (d.Length >= 2 && Weekday(d[^2..]) is { } weekday && (int.TryParse(d[..^2], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var nth) ? nth : 0) is >= -53 and <= 53
                && !days.Contains((nth, weekday)))
                days.Add((nth, weekday));
        var dates = Numbers(Get("BYMONTHDAY"));
        var months = Numbers(Get("BYMONTH"));
        var positions = Numbers(Get("BYSETPOS"));
        var weekStarts = Weekday(Get("WKST")) ?? DayOfWeek.Monday;
        var first = e.Start.Date;
        var firstWeek = first.AddDays(-(((int)first.DayOfWeek - (int)weekStarts + 7) % 7));

        // Without a COUNT there is no need to walk from the beginning: jump to the period before the window.
        var skip = 0;
        if (count == int.MaxValue && from > e.Start)
            skip = Math.Max(0, frequency switch
            {
                "DAILY" => (int)((from.Date - first).TotalDays / every),
                "WEEKLY" => (int)((from.Date - firstWeek).TotalDays / 7 / every),
                "MONTHLY" => ((from.Year - first.Year) * 12 + from.Month - first.Month) / every,
                _ => (from.Year - first.Year) / every
            } - 1);

        // A rule that names many days costs more to work out, and is charged for it.
        var cost = (1 + days.Count + dates.Count + positions.Count) * (frequency == "YEARLY" ? Math.Max(1, months.Count) : 1);
        var seen = 0;
        for (var k = skip; k < skip + MostPeriods && work.Left > 0; k++)
        {
            work.Left -= cost;
            DateTime period;
            var candidates = new List<DateTime>();
            switch (frequency)
            {
                case "DAILY":
                    period = first.AddDays((double)k * every);
                    if ((days.Count == 0 || days.Any(d => d.Day == period.DayOfWeek)) && (dates.Count == 0 || dates.Any(n => Matches(period, n)))
                        && (months.Count == 0 || months.Contains(period.Month))) candidates.Add(period);
                    break;
                case "WEEKLY":
                    period = firstWeek.AddDays(7.0 * k * every);
                    foreach (var (_, day) in days.Count > 0 ? days : new() { (0, first.DayOfWeek) })
                        candidates.Add(period.AddDays(((int)day - (int)weekStarts + 7) % 7));
                    if (months.Count > 0) candidates.RemoveAll(d => !months.Contains(d.Month));
                    break;
                case "MONTHLY":
                    period = new DateTime(first.Year, first.Month, 1).AddMonths(k * every);
                    if (months.Count == 0 || months.Contains(period.Month)) candidates.AddRange(InMonth(period, days, dates, first.Day));
                    break;
                default:
                    period = new DateTime(Math.Min(first.Year + k * every, 9000), 1, 1);
                    // "Every Monday" or "the 20th Monday" with no month named counts through the whole year.
                    if (months.Count == 0 && days.Count > 0 && dates.Count == 0)
                        candidates.AddRange(Weekdays(Enumerable.Range(0, DateTime.IsLeapYear(period.Year) ? 366 : 365).Select(n => period.AddDays(n)).ToList(), days));
                    else
                        foreach (var month in months.Count > 0 ? months.Where(m => m is >= 1 and <= 12)
                                     : dates.Count > 0 ? Enumerable.Range(1, 12) : new[] { first.Month })
                            candidates.AddRange(InMonth(new DateTime(period.Year, month, 1), days, dates, first.Day));
                    break;
            }
            if (period > to || period > until) yield break;

            candidates = candidates.Distinct().OrderBy(d => d).ToList();
            if (positions.Count > 0)
                candidates = positions.Select(p => p > 0 ? p - 1 : candidates.Count + p).Where(p => p >= 0 && p < candidates.Count).Select(p => candidates[p]).Distinct().OrderBy(d => d).ToList();
            foreach (var date in candidates)
            {
                var when = date + e.Start.TimeOfDay;
                if (when < e.Start) continue;
                // A repeat that lands in the hour the clocks skip does not happen, and does not count.
                if (!e.AllDay && when != e.Start && e.Zone.IsInvalidTime(DateTime.SpecifyKind(when, DateTimeKind.Unspecified))) continue;
                if (when > until || ++seen > count) yield break;
                if (when >= from && when <= to) yield return when;
            }
        }
    }

    private static IEnumerable<DateTime> InMonth(DateTime month, List<(int Nth, DayOfWeek Day)> days, List<int> dates, int usual)
    {
        var length = DateTime.DaysInMonth(month.Year, month.Month);
        var all = Enumerable.Range(0, length).Select(n => month.AddDays(n)).ToList();
        if (days.Count > 0)
        {
            var chosen = Weekdays(all, days);
            return dates.Count > 0 ? chosen.Where(x => dates.Any(n => Matches(x, n))) : chosen;
        }
        if (dates.Count > 0) return all.Where(x => dates.Any(n => Matches(x, n)));
        return usual <= length ? new[] { all[usual - 1] } : Array.Empty<DateTime>(); // no 31st of June
    }

    // "TU", "2TU" or "-1TU" within a run of days.
    private static IEnumerable<DateTime> Weekdays(List<DateTime> span, List<(int Nth, DayOfWeek Day)> days) => days.SelectMany(d =>
    {
        var matching = span.Where(x => x.DayOfWeek == d.Day).ToList();
        if (d.Nth == 0) return matching;
        var at = d.Nth > 0 ? d.Nth - 1 : matching.Count + d.Nth;
        return at >= 0 && at < matching.Count ? new List<DateTime> { matching[at] } : new List<DateTime>();
    });

    // Day of the month, counting from the end when negative.
    private static bool Matches(DateTime date, int n) =>
        n > 0 ? date.Day == n : date.Day == DateTime.DaysInMonth(date.Year, date.Month) + n + 1;

    private static List<int> Numbers(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0).Where(n => n is not 0 and >= -366 and <= 366).Distinct().ToList();

    private static DayOfWeek? Weekday(string code) => code switch
    {
        "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday,
        "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday, "SU" => DayOfWeek.Sunday, _ => null
    };
}
