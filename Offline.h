// What the deck does by itself while there is no PC: tell the time, and run the tiles that need nothing but the home network.
//
// The PC sends what to show whenever that changes, and it is kept in flash, so it is still there after a power cut:
//   OFF   <1, or 0 for no offline mode> <1 to keep the screen on> <time, UTC seconds> <seconds ahead of UTC> <when that next changes, or 0>
//         <seconds ahead from then>
//   OFFT  <slot 0-5> <kind> <label> <colour 0-5> <icon's key> <action> <address> <path> <body, base64>
//   OFFE  (that was all)
// Kinds are c = clock (action 12h for that), d = date, w = a WLED light, e = an Elgato one, r = a web request (action = its method).
// A light's action is empty to switch it, level, up, down or a percentage. All is kept unencrypted, so nothing here needs a password.
#pragma once
#include <WiFi.h>
#include <esp_partition.h>
#include <esp_rom_crc.h>
#include <sys/time.h>
#include <time.h>

struct OffTile {
  char kind, action[8], label[32], icon[9], host[64], path[128], body[128];
  uint8_t colour;
};

class Offline {
 public:
  static const uint32_t MAGIC = 0x3146464F, ICONS_AT = 4096;   // the first sector of its place has the tiles, the other two their icons
  struct Saved {
    uint32_t magic;
    int32_t on, stay, ahead, aheadNext;
    uint32_t change;
    OffTile tiles[6];
    uint32_t crc;
  } saved = {};
  struct State { int8_t known; bool on; int bright; char note[16]; uint32_t noteAt; };   // known: 1, 0 = not yet, -1 = no answer

  // place: where its three sectors of the flash start.
  void begin(const esp_partition_t *flash, uint32_t place) {
    part = flash;
    at = place;
    gate = xSemaphoreCreateMutex();
    if (part && !esp_partition_read(part, at, &saved, sizeof saved) && saved.magic == MAGIC && saved.crc == crcOf(saved)) return;
    memset(&saved, 0, sizeof saved);
  }

  // ---- What the PC says ----

  void head(int n, char **f) {
    memset(&coming, 0, sizeof coming);
    coming.magic = MAGIC;
    coming.on = n >= 7 && f[1][0] == '1';
    if (!coming.on) return;
    coming.stay = f[2][0] == '1';
    timeval now = {(time_t)strtoul(f[3], nullptr, 10), 0};
    settimeofday(&now, nullptr);
    coming.ahead = atoi(f[4]);
    coming.change = strtoul(f[5], nullptr, 10);
    coming.aheadNext = atoi(f[6]);
  }

  void tile(int n, char **f) {
    int slot = n >= 10 ? atoi(f[1]) : -1;
    if (slot < 0 || slot > 5) return;
    OffTile &t = coming.tiles[slot];
    t.kind = f[2][0];
    strlcpy(t.label, f[3], sizeof t.label);
    t.colour = atoi(f[4]) % 6;
    strlcpy(t.icon, f[5], sizeof t.icon);
    strlcpy(t.action, f[6], sizeof t.action);
    strlcpy(t.host, f[7], sizeof t.host);
    strlcpy(t.path, f[8], sizeof t.path);
    size_t len = 0;
    if (mbedtls_base64_decode((uint8_t *)t.body, sizeof t.body - 1, &len, (const uint8_t *)f[9], strlen(f[9]))) len = 0;
    t.body[len] = 0;
  }

  // Only written when something is different, to spare the flash.
  void done() {
    if (coming.magic != MAGIC) return;
    coming.crc = crcOf(coming);
    if (!memcmp(&coming, &saved, sizeof saved)) return;
    xSemaphoreTake(gate, portMAX_DELAY);
    saved = coming;
    xSemaphoreGive(gate);
    if (!part) return;
    esp_partition_erase_range(part, at, 4096);
    esp_partition_write(part, at, &saved, sizeof saved);
  }

  // ---- The time ----

  bool knowsTime() { return time(nullptr) > 1750000000; }
  tm local() {
    time_t t = time(nullptr);
    t += saved.change && (uint32_t)t >= saved.change ? saved.aheadNext : saved.ahead;
    tm now;
    gmtime_r(&t, &now);
    return now;
  }
  static void clock(const tm &t, bool half, char *out, size_t size) {
    if (half) snprintf(out, size, "%d:%02d", (t.tm_hour + 11) % 12 + 1, t.tm_min);
    else snprintf(out, size, "%02d:%02d", t.tm_hour, t.tm_min);
  }
  static void day(const tm &t, char *out, size_t size) {
    static const char *const days[] = {"Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"};
    snprintf(out, size, "%s %d %s", days[t.tm_wday], t.tm_mday, month(t));
  }
  static const char *month(const tm &t) {
    static const char *const months[] = {"Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"};
    return months[t.tm_mon];
  }

  // ---- Working by itself ----

  void start() {
    xSemaphoreTake(gate, portMAX_DELAY);
    memset(states, 0, sizeof states);
    memset(wants, 0, sizeof wants);
    lookedAt = 0;
    active = true;
    xSemaphoreGive(gate);
    // Requests have a task of their own, as a light that is off at the wall would hold up the screen.
    if (!task) xTaskCreate([](void *me) { ((Offline *)me)->run(); }, "offline", 6144, this, 1, &task);
  }
  void stop() { active = false; }

  // Call now and then: sets the clock from the internet once it can.
  void loop(bool joined) {
    if (!saved.on || !joined || asked) return;
    asked = true;
    configTime(0, 0, "pool.ntp.org", "time.google.com");
  }

  static bool isLight(const OffTile &t) { return t.kind == 'w' || t.kind == 'e'; }

  State state(int slot) {
    xSemaphoreTake(gate, portMAX_DELAY);
    State s = states[slot];
    xSemaphoreGive(gate);
    return s;
  }

  // action: p = tapped, + - m as on a volume, or = with a level. The same rules as the PC's.
  void act(int slot, char action, int level = 0) {
    if (slot < 0 || slot > 5) return;
    const OffTile &t = saved.tiles[slot];
    if (!isLight(t) && t.kind != 'r') return;
    xSemaphoreTake(gate, portMAX_DELAY);
    State &s = states[slot];
    Want &w = wants[slot];
    if (t.kind == 'r') {
      w.has = true;
      say(s, "Sending");
    } else if (s.known == 1) {
      bool on = true;
      int bright = -1;
      const char *a = t.action;
      if (action == '=') {
        on = level > 0;
        if (on) bright = min(level, 100);
      } else if (action == '+' || action == '-') {
        if (s.on) bright = constrain(s.bright + (action == '+' ? 10 : -10), 5, 100);
        else on = action == '+';
      } else if (action == 'm' || !a[0] || !strcmp(a, "level")) on = !s.on;
      else if (isdigit(a[0])) bright = atoi(a);
      else if (!s.on) on = strcmp(a, "down");
      else bright = constrain(s.bright + (strcmp(a, "up") ? -20 : 20), 5, 100);
      if (on && bright < 0 && w.has) bright = w.bright;
      w.has = true;
      w.on = s.on = on;
      w.bright = bright;
      if (bright > 0) s.bright = bright;   // shown at once
    } else lookedAt = 0;                   // it may be back
    xSemaphoreGive(gate);
    if (task) xTaskNotifyGive(task);
  }

 private:
  struct Want { bool has, on; int bright; };
  const esp_partition_t *part = nullptr;
  uint32_t at = 0;
  Saved coming = {};
  SemaphoreHandle_t gate = nullptr;
  TaskHandle_t task = nullptr;
  volatile bool active = false;
  bool asked = false;
  State states[6];
  Want wants[6];
  volatile uint32_t lookedAt = 0;
  char got[1024];

  static uint32_t crcOf(const Saved &s) { return esp_rom_crc32_le(0, (const uint8_t *)&s, offsetof(Saved, crc)); }

  static void say(State &s, const char *what) {
    strlcpy(s.note, what, sizeof s.note);
    s.noteAt = millis();
  }

  void run() {
    static OffTile t;
    while (true) {
      ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(250));
      if (!active) continue;
      bool look = !lookedAt || millis() - lookedAt > 5000;
      if (look) lookedAt = millis() | 1;
      for (int i = 0; i < 6 && active; i++) {
        xSemaphoreTake(gate, portMAX_DELAY);
        t = saved.tiles[i];
        Want w = wants[i];
        wants[i].has = false;
        xSemaphoreGive(gate);
        if (t.kind == 'r' && w.has) request(i, t);
        else if (isLight(t) && (w.has || look)) light(i, t, w);
      }
    }
  }

  void request(int slot, const OffTile &t) {
    int code = ask(t.host, t.action, t.path, t.body);
    char says[16];
    if (code && code < 400) strcpy(says, "Sent");
    else if (code) snprintf(says, sizeof says, "Error %d", code);
    else strcpy(says, "No answer");
    xSemaphoreTake(gate, portMAX_DELAY);
    say(states[slot], says);
    xSemaphoreGive(gate);
  }

  void light(int slot, const OffTile &t, const Want &w) {
    const char *path = t.kind == 'w' ? "/json/state" : "/elgato/lights";
    int code;
    bool on = w.on;
    int bright = -1;
    if (w.has) {
      char part[40], body[96];
      int n = t.kind == 'w' ? snprintf(part, sizeof part, "{\"on\":%s", w.on ? "true" : "false") : snprintf(part, sizeof part, "{\"on\":%d", w.on);
      if (w.on && w.bright > 0) {
        if (t.kind == 'w') snprintf(part + n, sizeof part - n, ",\"bri\":%d}", max(1, (w.bright * 255 + 50) / 100));
        else snprintf(part + n, sizeof part - n, ",\"brightness\":%d}", w.bright);
      } else strcpy(part + n, "}");
      if (t.kind == 'w') strcpy(body, part);
      else snprintf(body, sizeof body, "{\"numberOfLights\":1,\"lights\":[%s]}", part);
      code = ask(t.host, t.kind == 'w' ? "POST" : "PUT", path, body);
    } else {
      code = ask(t.host, "GET", path, "");
      // The first of each is the whole light's.
      const char *is = strstr(got, "\"on\":"), *b = strstr(got, t.kind == 'w' ? "\"bri\":" : "\"brightness\":");
      if (code < 400 && !is) code = 0;
      if (is) {
        for (is += 5; *is == ' '; is++) {}
        on = *is == 't' || *is == '1';
      }
      if (b) {
        int v = atoi(strchr(b, ':') + 1);
        bright = max(1, t.kind == 'w' ? (v * 100 + 127) / 255 : v);
      }
    }
    xSemaphoreTake(gate, portMAX_DELAY);
    State &s = states[slot];
    if (!code || code >= 400) s.known = -1;
    else {
      s.known = 1;
      if (!w.has && !wants[slot].has) {   // otherwise what was just asked for is newer
        s.on = on;
        s.bright = bright < 0 ? 100 : bright;
      }
    }
    xSemaphoreGive(gate);
  }

  // One request. Returns the answer's code, or 0 for none, and leaves the start of the answer in got.
  int ask(const char *where, const char *method, const char *path, const char *body) {
    got[0] = 0;
    if (WiFi.status() != WL_CONNECTED) return 0;
    char host[64];
    strlcpy(host, where, sizeof host);
    int port = 80;
    if (char *colon = strrchr(host, ':')) {
      *colon = 0;
      port = atoi(colon + 1);
    }
    WiFiClient c;
    if (!c.connect(host, port, 2500)) return 0;
    String q = String(method) + " " + path + " HTTP/1.1\r\nHost: " + where + "\r\nUser-Agent: HoboDeck\r\nConnection: close\r\n";
    size_t len = strcmp(method, "GET") ? strlen(body) : 0;
    if (len) q += String("Content-Type: ") + (body[0] == '{' || body[0] == '[' ? "application/json" : "text/plain; charset=utf-8") + "\r\n";
    if (strcmp(method, "GET")) q += "Content-Length: " + String(len) + "\r\n";
    q += "\r\n";
    if (len) q += body;
    c.print(q);
    size_t n = 0;
    int code = 0;
    bool inBody = false;
    for (uint32_t from = millis(); millis() - from < 4000 && n < sizeof got - 1;) {
      int r = c.available() ? c.read((uint8_t *)got + n, sizeof got - 1 - n) : 0;
      if (r <= 0) {
        if (!c.connected() && !c.available()) break;
        delay(5);
        continue;
      }
      got[n += r] = 0;
      if (!inBody) {
        char *end = strstr(got, "\r\n\r\n");
        if (!end) {
          // Long headers: only their first line matters.
          if (n > sizeof got - 128) { if (!code) sscanf(got, "HTTP/%*s %d", &code); memmove(got, got + n - 3, 4); n = 3; }
          continue;
        }
        if (!code) sscanf(got, "HTTP/%*s %d", &code);
        inBody = true;
        n -= end + 4 - got;
        memmove(got, end + 4, n + 1);
        if (strcmp(method, "GET")) break;   // what it says does not matter
      }
    }
    c.stop();
    return code;
  }
};
