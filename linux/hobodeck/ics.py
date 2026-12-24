"""Reads iCalendar files (RFC 5545): enough for events, the ways they repeat, and time zones."""
import io
import re
from datetime import datetime, timedelta, timezone

from dateutil import rrule, tz


class Event:
    def __init__(self, title, start, end, all_day):
        self.title, self.start, self.end, self.all_day = title, start, end, all_day   # on this PC's clock


def _lines(text):
    for raw in re.sub(r"\r?\n[ \t]", "", text).splitlines():   # long lines are folded
        m = re.match(r'([A-Za-z0-9-]+)((?:;[^=:;]+=(?:"[^"]*"|[^;:]*))*):(.*)$', raw)
        if m:
            with_ = {k.upper(): v.strip('"') for k, v in re.findall(r';([^=]+)=("[^"]*"|[^;]*)', m.group(2))}
            yield m.group(1).upper(), with_, m.group(3).strip()


def _wall(s):
    s = s.rstrip("Z")
    return datetime.strptime(s, "%Y%m%d" if len(s) == 8 else "%Y%m%dT%H%M%S")


def _duration(s):
    m = re.fullmatch(r"\+?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?", s)
    w, d, h, n, sec = [int(x or 0) for x in m.groups()] if m else [0] * 5
    return timedelta(weeks=w, days=d, hours=h, minutes=n, seconds=sec)


def read(text, start, end, local=None):
    """The events between two times on this PC's clock, repeats included."""
    local = local or tz.tzlocal()
    own = {}   # time zones the file describes itself
    for block in re.findall(r"BEGIN:VTIMEZONE.*?END:VTIMEZONE", re.sub(r"\r\n", "\n", text), re.S):
        try:
            cal = tz.tzical(io.StringIO(block + "\n"))
            for k in cal.keys():
                own[k] = cal.get(k)
        except ValueError:
            pass

    def zone(name):
        return own.get(name) or tz.gettz(name) or local if name else local   # no zone means the time wherever you are

    def here(wall, name, utc):
        return wall.replace(tzinfo=timezone.utc if utc else zone(name)).astimezone(local).replace(tzinfo=None)

    def when(with_, value):
        return _wall(value) if len(value) == 8 else here(_wall(value), with_.get("TZID"), value.endswith("Z"))

    events, inside, nested = [], None, 0
    for name, with_, value in _lines(text):
        if name == "BEGIN":
            if value.upper() == "VEVENT":
                inside, nested = [], 0
            elif inside is not None:
                nested += 1   # such as an alarm
        elif name == "END":
            if value.upper() == "VEVENT" and inside is not None:
                events.append(inside)
                inside = None
            elif inside is not None:
                nested -= 1
        elif inside is not None and not nested:
            inside.append((name, with_, value))

    first = lambda e, n: next(((w, v) for name, w, v in e if name == n), None)
    text_of = lambda e, n: (first(e, n) or ({}, ""))[1]
    # One occurrence of a repeating event that was moved or changed is written as an event of its own.
    moved = {(text_of(e, "UID"), when(*first(e, "RECURRENCE-ID"))) for e in events if first(e, "RECURRENCE-ID")}
    found = []
    for e in events:
        try:
            found += _occurrences(e, first, text_of, when, here, zone, moved, start, end)
        except (ValueError, OverflowError, TypeError):
            pass   # one odd event should not hide the rest
    return found


def _occurrences(e, first, text_of, when, here, zone, moved, start, end):
    begins = first(e, "DTSTART")
    if not begins or text_of(e, "STATUS").upper() == "CANCELLED":
        return
    with_, value = begins
    all_day, utc, name = len(value) == 8, value.endswith("Z"), with_.get("TZID")
    title = re.sub(r"\\(.)", lambda m: " " if m.group(1) in "nN" else m.group(1), text_of(e, "SUMMARY")).strip() or "Busy"
    wall = _wall(value)
    ends = first(e, "DTEND")
    length = when(*ends) - when(*begins) if ends else _duration(text_of(e, "DURATION")) if first(e, "DURATION") else timedelta(days=1 if all_day else 0)
    times = [wall]
    master = not first(e, "RECURRENCE-ID")
    rule = text_of(e, "RRULE").upper()
    if rule and master:
        # Repeats are worked out on the event's own clock, so an end given in UTC is put on that first.
        m = re.search(r"UNTIL=(\d{8}(?:T\d{6})?)(Z?)", rule)
        if m:
            until = _wall(m.group(1))
            if len(m.group(1)) == 8:
                until += timedelta(days=1, seconds=-1)
            elif m.group(2) and not utc:
                until = until.replace(tzinfo=timezone.utc).astimezone(zone(name)).replace(tzinfo=None)
            rule = rule.replace(m.group(0), "UNTIL=" + until.strftime("%Y%m%dT%H%M%S"))
        # A day either side, as these are not on this PC's clock yet.
        times = rrule.rrulestr(rule, dtstart=wall).between(start - length - timedelta(days=1), end + timedelta(days=1), inc=True)
    skip = set()
    for n, w, v in e:
        if n in ("RDATE", "EXDATE"):
            for d in v.split(","):
                if n == "EXDATE":
                    skip.add(when(w, d))
                elif "/" not in d:
                    times.append(_wall(d))
    for t in times:
        at = t if all_day else here(t, name, utc)
        if at < end and at + length > start and at not in skip and not (master and (text_of(e, "UID"), at) in moved):
            yield Event(title, at, at + length, all_day)
