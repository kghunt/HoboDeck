// The next events from calendars that give out an iCalendar (.ics) address, as Google, Outlook and iCloud do.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace HoboDeck
{
    class CalendarEvent
    {
        public string Title = "";
        public DateTime Start, End;   // on this PC's clock
        public bool AllDay;
    }

    class Calendar
    {
        class Events { public List<CalendarEvent> All = new List<CalendarEvent>(); }

        readonly Config config;
        readonly Latest<Events> latest;

        public Calendar(Config config)
        {
            this.config = config;
            latest = new Latest<Events>(Fetch, 300, 6 * 3600);
        }

        public static string[] Addresses(string text) { return Array.ConvertAll(text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), a => a.Trim()); }

        public string Status
        {
            get
            {
                if (config.CalendarEnc == null) return "not set up (optional)";
                string why;
                Events e = latest.Get(out why);
                return e != null ? "connected, " + e.All.Count + " events in the next month" : why == null ? "connecting..." : why.ToLowerInvariant();
            }
        }

        public void Save(string addresses)
        {
            config.Change(c => c.CalendarEnc = addresses.Trim() == "" ? null : Config.Encrypt(addresses.Trim()));
            latest.Forget();
        }

        Events Fetch()
        {
            var e = new Events();
            foreach (string a in Addresses(config.Calendars))
            {
                if (a == "") continue;
                string url = a.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) ? "https://" + a.Substring(9) : a;
                string text = Http.Send("GET", url);
                if (text.IndexOf("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase) < 0) throw new Trouble("Not a calendar");
                e.All.AddRange(Ics.Read(text, DateTime.Today.AddDays(-1), DateTime.Today.AddDays(31)));
            }
            return e;
        }

        // A tile's setting is empty for the next event, 2 for the one after, or timed to leave out all-day ones.
        public TileView Describe(string arg, bool named, DateTime now)
        {
            if (config.CalendarEnc == null) return new TileView { Value = "--", Detail = "Not set up" };
            string why;
            Events e = latest.Get(out why);
            if (e == null) return new TileView { Value = "--", Detail = why ?? "Loading" };
            return Show(e.All, arg, named, now);
        }

        // Everything coming up, or null while that is not known.
        public List<CalendarEvent> Coming()
        {
            string why;
            Events e = config.CalendarEnc == null ? null : latest.Get(out why);
            return e == null ? null : e.All;
        }

        public static TileView Show(List<CalendarEvent> all, string arg, bool named, DateTime now)
        {
            List<CalendarEvent> next = all.FindAll(x => x.End > now && !(arg == "timed" && x.AllDay));
            // An all-day event waits its turn at the end of its first day, so it does not hide the day's meetings.
            next.Sort((a, b) => Turn(a, now).CompareTo(Turn(b, now)));
            int which = arg == "2" ? 1 : 0;
            if (next.Count <= which) return new TileView { Value = "--", Detail = "Nothing soon" };
            CalendarEvent n = next[which];
            var v = new TileView { Label = named ? n.Title : null };
            string day = n.Start.Date <= now.Date ? "Today" : n.Start.Date == now.Date.AddDays(1) ? "Tomorrow" : n.Start.ToString("ddd d MMM", CultureInfo.InvariantCulture);
            if (n.AllDay) { v.Value = "All day"; v.Detail = day; return v; }
            v.Value = Time(n.Start);
            double wait = (n.Start - now).TotalMinutes;
            v.Detail = wait <= 0 ? "Until " + Time(n.End) : wait < 60 ? "In " + Math.Ceiling(wait) + " min" : day;
            v.Lit = wait <= 5 && wait > -5;
            return v;
        }

        static DateTime Turn(CalendarEvent e, DateTime now) { return !e.AllDay ? e.Start : (e.Start.Date > now.Date ? e.Start.Date : now.Date).AddHours(23.99); }

        // As this PC shows the time.
        static string Time(DateTime t) { return t.ToString(CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("t") ? "h:mm tt" : "HH:mm", CultureInfo.InvariantCulture); }
    }

    // Reads iCalendar files (RFC 5545): enough for events, the ways they repeat, and time zones.
    static class Ics
    {
        class Line { public string Name, Value; public Dictionary<string, string> With = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }
        class Part { public string Kind; public List<Line> Lines = new List<Line>(); public List<Part> Parts = new List<Part>();
            public Line Get(string name) { return Lines.Find(l => l.Name == name); }
            public string Text(string name) { Line l = Get(name); return l == null ? "" : l.Value; } }

        static Part Parse(string text)
        {
            text = Regex.Replace(text.Replace("\r\n", "\n"), "\n[ \t]", "");   // long lines are folded
            var top = new Part { Kind = "" };
            var open = new Stack<Part>();
            open.Push(top);
            foreach (string raw in text.Split('\n'))
            {
                Match m = Regex.Match(raw, "^([A-Za-z0-9-]+)((?:;[^=:;]+=(?:\"[^\"]*\"|[^;:]*))*):(.*)$");
                if (!m.Success) continue;
                var l = new Line { Name = m.Groups[1].Value.ToUpperInvariant(), Value = m.Groups[3].Value.Trim() };
                foreach (Match p in Regex.Matches(m.Groups[2].Value, ";([^=]+)=(\"[^\"]*\"|[^;]*)")) l.With[p.Groups[1].Value] = p.Groups[2].Value.Trim('"');
                if (l.Name == "BEGIN") { var p = new Part { Kind = l.Value.ToUpperInvariant() }; open.Peek().Parts.Add(p); open.Push(p); }
                else if (l.Name == "END") { if (open.Count > 1) open.Pop(); }
                else open.Peek().Lines.Add(l);
            }
            return top;
        }

        // A time zone described in the file itself: when each offset begins.
        class Zone
        {
            public List<Part> Rules;
            readonly Dictionary<int, List<KeyValuePair<DateTime, TimeSpan>>> years = new Dictionary<int, List<KeyValuePair<DateTime, TimeSpan>>>();

            public TimeSpan At(DateTime wall)
            {
                List<KeyValuePair<DateTime, TimeSpan>> on;
                if (!years.TryGetValue(wall.Year, out on))
                {
                    years[wall.Year] = on = new List<KeyValuePair<DateTime, TimeSpan>>();
                    foreach (Part r in Rules)
                    {
                        DateTime start = Wall(r.Text("DTSTART"));
                        TimeSpan to = Offset(r.Text("TZOFFSETTO"));
                        // The last change before this year still counts at the start of it.
                        DateTime from = new DateTime(Math.Max(2, wall.Year - 1), 1, 1), until = new DateTime(wall.Year, 12, 31, 23, 59, 59);
                        List<DateTime> times = r.Get("RRULE") != null ? Repeat(start, r.Text("RRULE"), from, until, null) : new List<DateTime> { start };
                        foreach (Line l in r.Lines) if (l.Name == "RDATE") foreach (string d in l.Value.Split(',')) times.Add(Wall(d));
                        foreach (DateTime t in times) if (t <= until) on.Add(new KeyValuePair<DateTime, TimeSpan>(t, to));
                    }
                    on.Sort((a, b) => a.Key.CompareTo(b.Key));
                }
                TimeSpan got = on.Count > 0 ? on[0].Value : TimeSpan.Zero;
                foreach (KeyValuePair<DateTime, TimeSpan> o in on) if (o.Key <= wall) got = o.Value;
                return got;
            }
        }

        static TimeSpan Offset(string s)
        {
            Match m = Regex.Match(s, @"^([+-])(\d\d)(\d\d)");
            if (!m.Success) return TimeSpan.Zero;
            var t = new TimeSpan(int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 0);
            return m.Groups[1].Value == "-" ? -t : t;
        }

        static DateTime Wall(string s)
        {
            s = s.TrimEnd('Z');
            return DateTime.ParseExact(s, s.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        }

        class Reader
        {
            public Dictionary<string, Zone> Zones = new Dictionary<string, Zone>();

            TimeSpan OffsetOf(DateTime wall, string zone)
            {
                Zone z;
                if (zone != null && Zones.TryGetValue(zone, out z)) return z.At(wall);
                if (zone != null)
                    try { return TimeZoneInfo.FindSystemTimeZoneById(zone).GetUtcOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified)); }
                    catch (TimeZoneNotFoundException) { }
                    catch (InvalidTimeZoneException) { }
                return TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified));   // no zone means the time wherever you are
            }

            // To this PC's clock from the clock the event was written with.
            public DateTime Local(DateTime wall, string zone, bool utc)
            {
                DateTime u = DateTime.SpecifyKind(utc ? wall : wall - OffsetOf(wall, zone), DateTimeKind.Utc);
                return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(u, TimeZoneInfo.Local), DateTimeKind.Unspecified);
            }

            public DateTime FromUtc(DateTime utc, string zone) { return utc + OffsetOf(utc, zone); }
        }

        public static List<CalendarEvent> Read(string text, DateTime from, DateTime to)
        {
            var found = new List<CalendarEvent>();
            var r = new Reader();
            var events = new List<Part>();
            foreach (Part cal in Parse(text).Parts)
                foreach (Part p in cal.Parts)
                {
                    if (p.Kind == "VTIMEZONE" && p.Text("TZID") != "") r.Zones[p.Text("TZID")] = new Zone { Rules = p.Parts };
                    if (p.Kind == "VEVENT") events.Add(p);
                }
            // One occurrence of a repeating event that was moved or changed is written as an event of its own.
            var moved = new HashSet<string>();
            foreach (Part e in events)
            {
                Line id = e.Get("RECURRENCE-ID");
                if (id != null) moved.Add(e.Text("UID") + "|" + When(r, id).ToString("s"));
            }
            foreach (Part e in events)
                try { Add(found, r, e, moved, from, to); }
                catch (FormatException) { }   // one odd event should not hide the rest
                catch (ArgumentException) { }
                catch (OverflowException) { }
            return found;
        }

        static bool AllDay(Line l) { return l.Value.Length == 8; }
        static string ZoneOf(Line l) { string z; return l.With.TryGetValue("TZID", out z) ? z : null; }
        static DateTime When(Reader r, Line l) { return AllDay(l) ? Wall(l.Value) : r.Local(Wall(l.Value), ZoneOf(l), l.Value.EndsWith("Z")); }

        static void Add(List<CalendarEvent> found, Reader r, Part e, HashSet<string> moved, DateTime from, DateTime to)
        {
            Line start = e.Get("DTSTART"), end = e.Get("DTEND");
            if (start == null || e.Text("STATUS").ToUpperInvariant() == "CANCELLED") return;
            bool allDay = AllDay(start), utc = start.Value.EndsWith("Z");
            string zone = ZoneOf(start), title = Regex.Replace(e.Text("SUMMARY"), @"\\(.)", m => m.Groups[1].Value == "n" || m.Groups[1].Value == "N" ? " " : m.Groups[1].Value);
            DateTime first = Wall(start.Value);
            TimeSpan length = end != null ? When(r, end) - When(r, start) : e.Get("DURATION") != null ? Duration(e.Text("DURATION")) : allDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
            var times = new List<DateTime> { first };
            string rule = e.Text("RRULE"), uid = e.Text("UID");
            bool master = e.Get("RECURRENCE-ID") == null;
            // A day either side, as these are not on this PC's clock yet.
            if (rule != "" && master) times = Repeat(first, rule, from - length - TimeSpan.FromDays(1), to.AddDays(1), u => utc || allDay ? u : r.FromUtc(u, zone));
            var skip = new HashSet<DateTime>();
            foreach (Line l in e.Lines)
            {
                if (l.Name != "EXDATE" && l.Name != "RDATE") continue;
                foreach (string d in l.Value.Split(','))
                {
                    if (l.Name == "RDATE") { if (!d.Contains("/")) times.Add(Wall(d)); }
                    else skip.Add(d.Length == 8 ? Wall(d) : r.Local(Wall(d), ZoneOf(l), d.EndsWith("Z")));
                }
            }
            foreach (DateTime t in times)
            {
                DateTime at = allDay ? t : r.Local(t, zone, utc);
                if (at >= to || at + length <= from || skip.Contains(at)) continue;
                if (master && moved.Contains(uid + "|" + at.ToString("s"))) continue;
                found.Add(new CalendarEvent { Title = title.Trim() == "" ? "Busy" : title.Trim(), Start = at, End = at + length, AllDay = allDay });
            }
        }

        static TimeSpan Duration(string s)
        {
            Match m = Regex.Match(s, @"^\+?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$");
            Func<int, int> n = i => m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0;
            return m.Success ? new TimeSpan(n(1) * 7 + n(2), n(3), n(4), n(5)) : TimeSpan.Zero;
        }

        static readonly string[] Days = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

        // The times a rule gives, between two others, all on the clock of the event itself.
        public static List<DateTime> Repeat(DateTime start, string rule, DateTime from, DateTime to, Func<DateTime, DateTime> fromUtc)
        {
            var by = new Dictionary<string, string>();
            foreach (string p in rule.ToUpperInvariant().Split(';')) { int eq = p.IndexOf('='); if (eq > 0) by[p.Substring(0, eq)] = p.Substring(eq + 1); }
            string v;
            string freq = by.TryGetValue("FREQ", out v) ? v : "";
            int every = by.TryGetValue("INTERVAL", out v) ? Math.Max(1, int.Parse(v)) : 1, count = by.TryGetValue("COUNT", out v) ? int.Parse(v) : int.MaxValue;
            DateTime until = DateTime.MaxValue;
            if (by.TryGetValue("UNTIL", out v))
            {
                until = Wall(v);
                if (v.Length == 8) until = until.AddDays(1).AddSeconds(-1);
                else if (v.EndsWith("Z") && fromUtc != null) until = fromUtc(until);
            }
            var months = Numbers(by, "BYMONTH");
            var monthDays = Numbers(by, "BYMONTHDAY");
            var places = Numbers(by, "BYSETPOS");
            var days = new List<KeyValuePair<int, DayOfWeek>>();   // which one in the month (0 is all of them), and the day
            if (by.TryGetValue("BYDAY", out v))
                foreach (Match m in Regex.Matches(v, @"([+-]?\d+)?(SU|MO|TU|WE|TH|FR|SA)"))
                    days.Add(new KeyValuePair<int, DayOfWeek>(m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0, (DayOfWeek)Array.IndexOf(Days, m.Groups[2].Value)));

            var times = new List<DateTime>();
            int used = 0;
            for (int i = 0; i < 40000; i++)
            {
                var set = new List<DateTime>();
                DateTime period;
                switch (freq)
                {
                    case "DAILY":
                        period = start.AddDays((double)i * every);
                        if ((days.Count == 0 || days.Exists(d => d.Value == period.DayOfWeek)) && (months.Count == 0 || months.Contains(period.Month))
                            && (monthDays.Count == 0 || InMonth(period, monthDays))) set.Add(period);
                        break;
                    case "WEEKLY":
                        int first = by.TryGetValue("WKST", out v) && v == "SU" ? 0 : 1;
                        period = start.AddDays(-(((int)start.DayOfWeek - first + 7) % 7)).AddDays(7.0 * i * every);
                        for (int d = 0; d < 7; d++)
                        {
                            DateTime day = period.AddDays(d);
                            if ((days.Count == 0 ? day.DayOfWeek == start.DayOfWeek : days.Exists(x => x.Value == day.DayOfWeek)) && (months.Count == 0 || months.Contains(day.Month))) set.Add(day);
                        }
                        break;
                    case "MONTHLY":
                        period = new DateTime(start.Year, start.Month, 1).AddMonths(i * every);
                        if (months.Count == 0 || months.Contains(period.Month)) Month(set, period, start, days, monthDays);
                        break;
                    case "YEARLY":
                        period = new DateTime(start.Year, 1, 1).AddYears(i * every);
                        foreach (int m in months.Count > 0 ? months : new List<int> { start.Month }) Month(set, period.AddMonths(m - 1), start, days, monthDays);
                        break;
                    default: return new List<DateTime> { start };   // hourly and the like are not for calendars
                }
                set.Sort();
                if (places.Count > 0)
                {
                    var some = new List<DateTime>();
                    foreach (int p in places) { int at = p > 0 ? p - 1 : set.Count + p; if (at >= 0 && at < set.Count) some.Add(set[at]); }
                    some.Sort();
                    set = some;
                }
                foreach (DateTime t in set)
                {
                    if (t < start) continue;
                    if (t > until || t > to || ++used > count) return times;
                    if (t >= from) times.Add(t);
                }
                if (period > to) return times;
            }
            return times;
        }

        static List<int> Numbers(Dictionary<string, string> by, string name)
        {
            var n = new List<int>();
            string v;
            if (by.TryGetValue(name, out v)) foreach (string p in v.Split(',')) n.Add(int.Parse(p, CultureInfo.InvariantCulture));
            return n;
        }

        static bool InMonth(DateTime d, List<int> monthDays) { int last = DateTime.DaysInMonth(d.Year, d.Month); return monthDays.Exists(n => n == d.Day || (n < 0 && last + n + 1 == d.Day)); }

        static void Month(List<DateTime> set, DateTime month, DateTime start, List<KeyValuePair<int, DayOfWeek>> days, List<int> monthDays)
        {
            int last = DateTime.DaysInMonth(month.Year, month.Month);
            for (int d = 1; d <= last; d++)
            {
                DateTime day = new DateTime(month.Year, month.Month, d) + start.TimeOfDay;
                int nth = (d - 1) / 7 + 1, fromEnd = -((last - d) / 7 + 1);
                bool on = days.Count == 0 && monthDays.Count == 0 ? d == start.Day
                        : (days.Count == 0 || days.Exists(x => x.Value == day.DayOfWeek && (x.Key == 0 || x.Key == nth || x.Key == fromEnd))) && (monthDays.Count == 0 || InMonth(day, monthDays));
                if (on) set.Add(day);
            }
        }
    }
}
