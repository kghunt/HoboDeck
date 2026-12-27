// What a deck does while there is no PC: tells the time, and runs the tiles that need nothing but the home network.
// Offline.h in the sketch is the other end, and explains the lines.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HoboDeck
{
    static class OfflineMode
    {
        public const int Since = 25;            // the first firmware that can
        public const string Clock = "clock";    // in place of a page: only the time and date
        const int Most = 250;                   // letters in one line, which is all the deck has room for

        // The line for a tile that the deck can run by itself, or null. find: gives a light's box by its id.
        public static string Line(int slot, TileDef t, Func<string, LightBox> find)
        {
            string kind, action = "", address = "", path = "", body = "";
            if (t.Kind == "clock") { kind = "c"; action = t.Arg == "12h" ? "12h" : ""; }
            else if (t.Kind == "date") kind = "d";
            else if (t.Kind == "light")
            {
                // Hue would need its key to be kept on the deck, and Govee speaks another way.
                LightBox b = find(Lights.BoxOf(Lights.LampIn(t.Arg)));
                if (b == null || (b.Kind != "wled" && b.Kind != "elgato")) return null;
                kind = b.Kind == "wled" ? "w" : "e";
                action = Lights.ActionIn(t.Arg);
                address = b.Address ?? "";
            }
            else if (t.Kind == "webhook")
            {
                if (!Webhook.Plain(t.Arg, out action, out address, out path, out body)) return null;
                kind = "r";
            }
            else return null;
            if (address.Length > 63 || path.Length > 127 || action.Length > 7 || Encoding.UTF8.GetByteCount(body) > 127) return null;
            string icon = Icons.Resolve(t), key = "";
            if (Pictures.Is(icon)) key = Pictures.Key(icon);
            else { IconData d = Icons.Get(icon); if (d != null) key = d.Key; }
            string line = string.Join("\t", "OFFT", slot, kind, Text.Field(TileKinds.Label(t), 30), t.Colour % 6, key, action, address, path, Convert.ToBase64String(Encoding.UTF8.GetBytes(body)));
            return line.Length > Most || Regex.IsMatch(line, "[^\t -~]") ? null : line;
        }

        // All that a deck is told, but for the first line, which has the time. tiles: its page's, or null for only a clock.
        public static List<string> Tiles(IList<TileDef> tiles, Func<string, LightBox> find)
        {
            var lines = new List<string>();
            for (int i = 0; tiles != null && i < tiles.Count && i < 6; i++)
            {
                string line = tiles[i].Kind == "" ? null : Line(i, tiles[i], find);
                if (line != null) lines.Add(line);
            }
            return lines;
        }

        public static string Head(bool on, bool stay, DateTime utc)
        {
            if (!on) return "OFF\t0";
            int ahead, next;
            long change;
            Zone(TimeZoneInfo.Local, utc, out ahead, out change, out next);
            return string.Join("\t", "OFF", 1, stay ? 1 : 0, Seconds(utc), ahead, change, next);
        }

        static long Seconds(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        // Seconds ahead of UTC now, when that next changes for summer time (0 for not within the year), and what it is then.
        public static void Zone(TimeZoneInfo zone, DateTime utc, out int ahead, out long change, out int next)
        {
            TimeSpan now = zone.GetUtcOffset(utc);
            ahead = next = (int)now.TotalSeconds;
            change = 0;
            for (int d = 1; d <= 366; d++)
            {
                DateTime after = utc.AddDays(d), before = utc.AddDays(d - 1);
                if (zone.GetUtcOffset(after) == now) continue;
                while (after - before > TimeSpan.FromSeconds(1))
                {
                    DateTime mid = before.AddTicks((after - before).Ticks / 2);
                    if (zone.GetUtcOffset(mid) == now) before = mid; else after = mid;
                }
                // Clocks change on the minute.
                change = (Seconds(after) + 30) / 60 * 60;
                next = (int)zone.GetUtcOffset(after.AddMinutes(1)).TotalSeconds;
                return;
            }
        }

        // What the Settings tab says of the choice.
        public static string Says(string choice, int firmware, bool wifi, IList<TileDef> tiles, Func<string, LightBox> find)
        {
            if (firmware < Since) return "Needs firmware " + Since + " on the deck.";
            if (string.IsNullOrEmpty(choice)) return "The deck shows its logo for a minute, then turns its screen off.";
            if (choice == Clock || tiles == null) return "The time and date. The deck still needs power, such as from a USB charger.";
            int all = 0, net = 0, works = 0;
            foreach (TileDef t in tiles) if (t.Kind != "") all++;
            foreach (string line in Tiles(tiles, find)) { works++; if ("wer".Contains(line.Split('\t')[2])) net++; }
            if (works == 0) return "None of that page's tiles work without the PC, so it shows a clock. Clock, date, WLED and Elgato light tiles do, and simple webhooks.";
            return works + " of " + all + (all == 1 ? " tile" : " tiles") + " on that page work" + (works == 1 && all == 1 ? "s" : "") + " without the PC." + (net > 0 && !wifi ? " Lights and webhooks need the deck to be set up for Wi-Fi." : "");
        }
    }
}
