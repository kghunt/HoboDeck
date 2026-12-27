// HoboDeck: Discord volume and custom tile deck for the ESP32-2432S028R "Cheap Yellow Display".
//
// The PC companion owns all state; this sketch only draws it and reports touches.
// Tab-separated lines over USB serial at 115200, or encrypted over Wi-Fi (see WifiLink.h):
//   PC -> deck   BEGIN <title> <message> <whisper 0/1> <page name, empty if it is the only one>
//                      <D = Discord page, C = custom page> <page before> <page after>
//                U <id> <name> <vol> <mute> <speaking> | G <name> <vol> <mute>   (Discord page)
//                K <slot 0-5> <id> <label> <value> <detail> <bar %, -1 for none> <colour 0-5> <lit 0/1>   (custom page)
//                A tenth field makes it a volume tile set to <bar %>, which sends +, - and m. It adds up:
//                1 always, 2 muted, 4 goes up to 200%, 8 speaking (SPK then works on it by id), 16 a light, so muted means off.
//                On the Discord page K puts a tile in a square with nobody in it.
//                An eleventh field is an icon's key, a twelfth is 1 if holding the button does something else,
//                and a thirteenth is 1 if a double tap does. Only then does a tap wait to see whether another follows.
//                ICON <key> <M = 16 strengths of white, P = palette, 0 is see-through> <16 colours, RGB565 hex>
//                I <key> <offset> <base64>   (its pixels, two to a byte, left one high, in order; see handleLine)
//                An icon's key that starts with p is a picture that fills the tile instead, with only the value over it,
//                or the detail if there is none. The deck keeps those in flash, and asks for them a piece at a time:
//                PIC <key> <width> <height> <CRC-32 of it all, hex>, then the piece as P <key> <offset> <base64> lines.
//                It is 256 colours, RGB565 low byte first, then a byte for each pixel.
//                ALERT <key> <colour 0-5, and s for one that does not flash> <title> <text> [<button>...]   (before END: fills the screen until a page comes
//                without it; up to three buttons)
//                END | SPK <id> <0/1> | PING | SHOT
//                CFG <rotation 0-3> <invert 0/1> <brightness %> <gamma 0-4> <how volumes change 0-3>   (remembered by the deck; for the last see volumeMode)
//                UPDATE <size> <md5>   (new firmware follows; see receiveUpdate)
//                OFF, OFFT and OFFE   (what to do without a PC; see Offline.h)
//                WIFI | WIFI SCAN | WIFI SET <network> <password> <key> | WIFI OFF   (over USB only; the three are base64)
//   deck -> PC   CYDDECK <firmware version> (until a PC answers) | PONG | T <id> <+/-/m> | T <id> =<volume> (from a slider)
//                W (the Whisper button was tapped: turn everyone down, or back up) | TAB (show the next page) | BACK (the one before)
//                (a swipe along the screen sends TAB or BACK too)
//                T alert:<key> p (the alert was tapped, to dismiss it) or 1 to 3 (one of its buttons was)
//                T <id> p (a custom tile was tapped) | T <id> h (one was held) | T <id> d (one was tapped twice) | ICON <key> (send this one)
//                PIC <key> <width> <height> <offset> (send up to PIC_PIECE bytes of this picture) | PIC kept (one was saved;
//                draw the page again, as the serial link can miss something while the flash is busy)
//                WIFI <state> <address> <signal> (once asked, and when it changes) | NET <name> <signal> <locked 0/1> | NETS (that was all)
//
// Needs TFT_eSPI configured for the CYD (User_Setup.h: pins 12-15, DC 2, BL 21, USE_HSPI_PORT).

#include <Preferences.h>
#include <SPI.h>
#include <TFT_eSPI.h>
#include <Update.h>
#include <XPT2046_Touchscreen.h>
#include <esp_partition.h>
#include <esp_rom_crc.h>
#include <mbedtls/base64.h>
#include "Offline.h"
#include "WifiLink.h"

// Raise together with Firmware.Version in companion/Flasher.cs.
static const int FIRMWARE_VERSION = 25;

static const int T_IRQ = 36, T_MOSI = 32, T_MISO = 39, T_CLK = 25, T_CS = 33;
// Raw touch readings at the screen edges (rotation 1).
static const int TX_MIN = 200, TX_MAX = 3700, TY_MIN = 240, TY_MAX = 3800;

static const int HEADER_H = 32;
static const int USERS_PER_PAGE = 5, GAME_SLOT = 5, MAX_USERS = 50;
static const int PEOPLE_SLOT = -1, WHISPER_SLOT = -2, NEXT_SLOT = -3, NO_SLOT = -4, BACK_SLOT = -5;  // the top bar
static const uint32_t HOLD_MS = 600, DOUBLE_MS = 300, RELEASE_MS = 40, LINK_TIMEOUT_MS = 5000, WIFI_TIMEOUT_MS = 8000, SLEEP_MS = 60000;

#define RGB(r, g, b) (uint16_t)((((r) & 0xF8) << 8) | (((g) & 0xFC) << 3) | ((b) >> 3))
static const uint16_t C_BG = RGB(18, 19, 24), C_TILE = RGB(43, 45, 56), C_PRESS = RGB(75, 78, 96);
static const uint16_t C_USER = RGB(88, 101, 242), C_GAME = RGB(240, 150, 40), C_LIVE = RGB(35, 200, 95);
static const uint16_t C_MUTE = RGB(225, 60, 65), C_DIM = RGB(150, 153, 165), C_SOFT = RGB(210, 213, 222), C_TRACK = RGB(25, 26, 33);
// Custom tile colours: blue, orange, green, red, purple, teal.
static const uint16_t PALETTE[6] = { C_USER, C_GAME, C_LIVE, C_MUTE, RGB(160, 95, 225), RGB(30, 175, 190) };

struct Tile {
  char id[24];
  char name[32];
  int vol;        // percent; -1 = nothing to control
  bool muted;
  bool speaking;
  bool loud;      // the volume goes up to 200%, as Discord's do
  bool light;     // not a volume but how bright a light is
  // Custom tiles only:
  char value[16];   // big figure, e.g. "42%"; empty on a button
  char detail[24];  // small line underneath
  int bar;          // percent, -1 = no bar
  uint8_t colour;   // index into PALETTE
  bool lit;         // an action that is on, such as a muted mic
  char icon[9];     // key of its icon, empty for none
  bool hold;        // holding it does something else
  bool twice;       // so does tapping it twice
};

// A volume opened as a slider that fills the screen. Empty id = none is.
struct Slider {
  char id[24];
  char name[32];
  int vol;
  bool muted, loud, light;
  uint16_t colour;
};

// Landscape is 3 columns of 2 tiles, portrait 2 columns of 3; applyScreen() sets these.
int screenW, screenH, cols, rows, cellW, cellH, tileW, tileH;
int rotation = 1;
bool invertColours = true;
int brightness = 100;           // percent
int gammaMode = 0;              // 0 = the display library's own table, 1-4 = see applyGamma
// 0 = tap a volume's top or bottom half, hold to mute; 1 = hold those to keep going, tap the middle to mute;
// 2 = a tap opens an upright slider, hold to mute; 3 = the same, with the slider lying down.
int volumeMode = 0;
uint32_t brightnessChanged = 0;  // when it last moved; 0 = already saved

Preferences prefs;
TFT_eSPI tft;
TFT_eSprite spr(&tft);
TFT_eSprite logo(&tft);  // the start-up logo's icon
SPIClass touchSpi(VSPI);
XPT2046_Touchscreen ts(T_CS, T_IRQ);

Tile users[MAX_USERS], incoming[MAX_USERS], game, incomingGame;
int userCount = 0, incomingCount = 0, page = 0;
char title[48] = "", message[80] = "", incomingTitle[48], incomingMessage[80];
bool linked = false, awake = true, whisper = false, incomingWhisper = false;
Tile custom[6], incomingCustom[6];
char mode = 'D', incomingMode = 'D';    // D = Discord page, C = custom page
char tabName[24] = "", incomingTab[24];  // empty when there is only one page
char backName[24] = "", incomingBack[24], nextName[24] = "", incomingNext[24];
char waitText[64] = "";                  // under the logo, while there is no PC
uint32_t wifiLooked = 0, lastRx = 0, lastHello = 0, lastActive = 0;

// Without a PC the deck can carry on by itself. local: it is doing so now, with its own tiles in custom.
Offline off;
bool local = false, localClock = false;   // localClock: with only a clock, which fills the screen
uint32_t lostAt = 0, localAt = 0, offPlace = 0;   // offPlace: where it is kept in picFlash
static const uint32_t LOCAL_AFTER_MS = 10000, NOTE_MS = 2500;

// Where the PC is. USB always wins, as plugging the deck in is a choice somebody has just made.
WifiLink wifi;
Stream *pc = &Serial;
bool wifiAsked = false;    // the PC on USB wants to know about changes
String wifiTold;

// A line for each link, as they may both be sending.
struct LineIn {
  char text[256];
  size_t len = 0;
} usbLine, wifiLine;

bool pressed = false, holdFired = false;
int pressSlot = -1, pressX = 0, pressY = 0;
int dragX[3], dragY[3], dragFromX = 0, dragFromY = 0;   // the last three places touched, newest first, and the first steady one
uint32_t dragCount = 0;
bool repeating = false;    // a held volume is changing by itself
uint32_t repeatedAt = 0;
static const uint32_t REPEAT_AFTER_MS = 450, REPEAT_MS = 180;
bool dragging = false;     // the finger has moved too far for this to be a tap or a hold
uint32_t pressAt = 0, lastTouch = 0;
// Something that needs seeing now, over whatever page is on show.
struct Alert { char key[12]; char title[64]; char text[96]; char buttons[3][20]; uint8_t colour; bool steady; };
Alert alert = {}, incomingAlert = {};
uint32_t alertAt = 0;
bool alertLit = false;
static const uint32_t ALERT_FLASH_MS = 8000, ALERT_BLINK_MS = 450, ALERT_GRACE_MS = 700;
static const int ALERT_BUTTON_H = 60;
char tapped[24] = "";      // a tile that was tapped once, and may be about to be tapped again
uint32_t tappedAt = 0;

// Icons come from the PC, which draws them. The last few are kept, so going back to a page is instant.
static const int ICON = 40, ICON_BYTES = ICON * ICON / 2, MAX_ICONS = 18;
struct Icon {
  char key[9];
  bool mask;            // 16 strengths of white, rather than colours
  uint16_t palette[16];
  uint8_t pixels[ICON_BYTES];
  int got;              // bytes so far
  uint32_t used;
};
Icon icons[MAX_ICONS];
char iconAsked[9] = "";
uint32_t iconAskedAt = 0;

Icon *findIcon(const char *key) {
  if (!key[0]) return nullptr;
  for (Icon &i : icons) if (!strcmp(i.key, key)) return &i;
  return nullptr;
}

// The place for a new icon: a free one, or the one not shown for longest.
Icon *newIcon(const char *key) {
  Icon *best = findIcon(key);
  if (!best) {
    best = &icons[0];
    for (Icon &i : icons) {
      if (!i.key[0]) { best = &i; break; }
      if ((int32_t)(i.used - best->used) < 0) best = &i;
    }
  }
  strlcpy(best->key, key, sizeof best->key);
  best->got = 0;
  best->used = millis();
  return best;
}

// Below the first function that uses Icon, as Arduino puts its list of functions above the first one it finds.
bool live() { return linked || local; }   // tiles are on show, whoever they are from
bool alerting() { return linked && alert.title[0]; }
Slider slide = {};
uint32_t slideAt = 0, slideSentAt = 0;   // when it was last touched, and last told the PC
int slideSent = -1;
char slideZone = 0;                      // what this touch is on: s = the slider, m = mute, x = done, - = nothing
int16_t slideX[7], slideY[7];            // the latest readings, newest first
int slideReadings = 0;
uint32_t slideReadAt = 0;
static const uint32_t SLIDE_CLOSE_MS = 5000, SLIDE_SEND_MS = 120, SLIDE_SETTLE_MS = 900;
// Something fills the screen, so the page under it is not to be drawn.
bool hidden() { return alerting() || localClock || (live() && slide.id[0]); }
int alertButtons() { int n = 0; while (n < 3 && alert.buttons[n][0]) n++; return n; }

// Pictures that fill a tile are too big to keep in memory, so they live in the part of the flash that Arduino sets aside for
// files, which nothing else uses. It is divided into equal places, each a header and a picture. The header is written last,
// so a picture cut short by losing power is not there at all.
static const uint32_t PIC_MAGIC = 0x31504448, PIC_PLACE = 12288;  // three of the flash's 4096-byte sectors
static const int MAX_PICS = 120;
static const size_t PIC_PIECE = 1500, PIC_COLOURS = 512;
struct PicHead {
  uint32_t magic, number;  // number goes up with each one saved
  char key[12];
  uint16_t w, h;
};
struct Pic {
  char key[9];   // empty when the place is free
  uint8_t w, h;
  uint32_t number, used;
};
const esp_partition_t *picFlash = nullptr;
Pic pics[MAX_PICS];
int picCount = 0;
uint32_t picNumber = 0, picUses = 0;
// The one being received.
char picKey[9] = "";
int picW, picH;
size_t picGot, picEnd, picSize;
uint8_t *picBuf = nullptr;
bool picAnswered;  // its CRC is known
uint32_t picCrc, picAskedAt;

void openPictures() {
  picFlash = esp_partition_find_first(ESP_PARTITION_TYPE_DATA, ESP_PARTITION_SUBTYPE_DATA_SPIFFS, nullptr);
  if (!picFlash) return;
  picCount = min((uint32_t)MAX_PICS, picFlash->size / PIC_PLACE - 1);   // the last place is for offline mode
  for (int i = 0; i < picCount; i++) {
    PicHead head;
    if (esp_partition_read(picFlash, i * PIC_PLACE, &head, sizeof head) || head.magic != PIC_MAGIC) continue;
    if (head.key[0] != 'p' || head.key[8] || head.w > 240 || head.h > 240) continue;
    strlcpy(pics[i].key, head.key, sizeof pics[i].key);
    pics[i].w = head.w;
    pics[i].h = head.h;
    pics[i].number = head.number;
    picNumber = max(picNumber, head.number);
  }
}

// The same picture is kept once for each shape of tile, as turning the deck changes that.
int findPicture(const char *key, int w, int h) {
  for (int i = 0; i < picCount; i++) if (pics[i].w == w && pics[i].h == h && !strcmp(pics[i].key, key)) return i;
  return -1;
}

// Saves the picture in picBuf in a free place, or over the one not shown for longest.
bool keepPicture() {
  int best = 0;
  for (int i = 0; i < picCount; i++) {
    if (!pics[i].key[0]) { best = i; break; }
    if (pics[i].used < pics[best].used || (pics[i].used == pics[best].used && pics[i].number < pics[best].number)) best = i;
  }
  Pic &p = pics[best];
  p.key[0] = 0;
  uint32_t at = best * PIC_PLACE;
  PicHead head = {};
  head.magic = PIC_MAGIC;
  head.number = ++picNumber;
  strlcpy(head.key, picKey, sizeof head.key);
  head.w = picW;
  head.h = picH;
  if (esp_partition_erase_range(picFlash, at, PIC_PLACE)) return false;
  if (esp_partition_write(picFlash, at + sizeof head, picBuf, picSize)) return false;
  if (esp_partition_write(picFlash, at, &head, sizeof head)) return false;
  strlcpy(p.key, picKey, sizeof p.key);
  p.w = picW;
  p.h = picH;
  p.number = head.number;
  p.used = ++picUses;
  return true;
}

void forgetComing() {
  free(picBuf);
  picBuf = nullptr;
  picKey[0] = 0;
}

// Asks for the next piece of a picture, or the first.
void askPicture(const char *key) {
  if (strcmp(picKey, key) || picW != tileW || picH != tileH) {
    forgetComing();
    size_t size = PIC_COLOURS + tileW * tileH;
    if (size + sizeof(PicHead) > PIC_PLACE || !(picBuf = (uint8_t *)malloc(size))) return;
    strlcpy(picKey, key, sizeof picKey);
    picW = tileW;
    picH = tileH;
    picSize = size;
    picGot = 0;
  }
  if (!picGot) picAnswered = false;
  picEnd = min(picGot + PIC_PIECE, picSize);
  picAskedAt = millis();
  pc->printf("PIC\t%s\t%d\t%d\t%u\n", picKey, picW, picH, (unsigned)picGot);
}

int pageCount() { return userCount == 0 ? 1 : (userCount + USERS_PER_PAGE - 1) / USERS_PER_PAGE; }

Tile *tileAt(int slot) {
  if (slot < 0 || slot > 5) return nullptr;
  Tile *button = custom[slot].id[0] ? &custom[slot] : nullptr;
  if (mode == 'C') return button;
  if (slot == GAME_SLOT) return game.id[0] ? &game : button;
  int i = page * USERS_PER_PAGE + slot;
  return i < userCount ? &users[i] : button;
}

bool isCustom(Tile *t) { return t >= custom && t < custom + 6; }
// A tile that is tapped as a whole, rather than a volume with a louder and a quieter half.
bool isButton(Tile *t) { return isCustom(t) && t->vol < 0; }
bool isPicture(Tile *t) { return t->icon[0] == 'p'; }  // other keys are hexadecimal

// The Discord page has room for a Whisper square, so the top bar does not need one.
bool whisperSquare() {
  for (int s = 0; s < 6; s++) if (!strcmp(custom[s].id, "whisper") && tileAt(s) == &custom[s]) return true;
  return false;
}

bool paged() { return linked && mode == 'D' && pageCount() > 1; }
bool showWhisper() { return linked && mode == 'D' && (userCount > 0 || whisper) && !whisperSquare(); }

// The top bar is a back button, the name of this page or call, and a forward button. The buttons name the pages
// they go to. Both are the same width, so the name stays in the middle.
int sideW() {
  if (!linked || !tabName[0]) return 0;
  int most = cols == 3 ? (showWhisper() ? 76 : 98) : (showWhisper() ? 58 : 76);
  return constrain(max(tft.textWidth(backName, 2), tft.textWidth(nextName, 2)) + 30, 58, most);
}
int wifiArcs = -1;   // how strong the Wi-Fi is, 0 to 3, or -1 while it is not in use
int signalW() { return live() && wifiArcs >= 0 ? 24 : 0; }
int nameX() { return sideW() + 4 + signalW(); }
int whisperW() { return cols == 3 ? 66 : 58; }
int whisperX() { return screenW - sideW() - 4 - whisperW(); }
int nameW() { return (showWhisper() ? whisperX() : screenW - sideW()) - 4 - nameX(); }

// What a touch on the top bar is for, or a tile's slot below it. The bar is small, so its edges are forgiving.
int slotAt(int x, int y) {
  if (y < HEADER_H + 12 && sideW()) {
    if (x < sideW() + 4) return backName[0] ? BACK_SLOT : NO_SLOT;
    if (x >= screenW - sideW() - 4) return NEXT_SLOT;
  }
  if (y < HEADER_H + 8 && showWhisper() && x >= whisperX() - 4 && x < whisperX() + whisperW() + 6) return WHISPER_SLOT;
  if (y < HEADER_H + 8 && paged()) return PEOPLE_SLOT;
  if (y < HEADER_H - 4) return NO_SLOT;
  return constrain((y - HEADER_H) / cellH, 0, rows - 1) * cols + min(x / cellW, cols - 1);
}

int tileX(int slot) { return (slot % cols) * cellW + 1; }
int tileY(int slot) { return HEADER_H + 2 + (slot / cols) * cellH; }

void applyScreen() {
  tft.setRotation(rotation);
  tft.invertDisplay(invertColours);
  screenW = tft.width();
  screenH = tft.height();
  cols = screenW > screenH ? 3 : 2;
  rows = 6 / cols;
  cellW = (screenW + 1) / cols;
  cellH = (screenH - HEADER_H) / rows;
  tileW = cellW - 2;
  tileH = cellH - 2;
  spr.deleteSprite();
  spr.createSprite(tileW, tileH);
  tft.fillScreen(C_BG);
}

// CYDs are sold with two display chips. The library's gamma table suits the ILI9341; on boards with an
// ST7789 (usually the ones that need inverted colours) it looks washed out. Changing the curve makes
// the chip drop that table for one of its own.
void applyGamma() {
  static const uint8_t positive[] = {0x0F, 0x2A, 0x28, 0x08, 0x0E, 0x08, 0x54, 0xA9, 0x43, 0x0A, 0x0F, 0x00, 0x00, 0x00, 0x00};
  static const uint8_t negative[] = {0x00, 0x15, 0x17, 0x07, 0x11, 0x06, 0x2B, 0x56, 0x3C, 0x05, 0x10, 0x0F, 0x3F, 0x3F, 0x0F};
  static const uint8_t curves[] = {1, 1, 4, 2, 8};
  uint8_t curve = curves[gammaMode];
  tft.writecommand(0x26);
  tft.writedata(curve == 2 ? 1 : 2);  // a different one first, or the chip ignores the change
  delay(120);
  tft.writecommand(0x26);
  tft.writedata(curve);
  if (gammaMode) return;
  // Back to what tft.init() set.
  tft.writecommand(0xE0);
  for (uint8_t v : positive) tft.writedata(v);
  tft.writecommand(0xE1);
  for (uint8_t v : negative) tft.writedata(v);
}

// Squared, because eyes notice changes far more at the dim end.
int backlight() { return max(3, 255 * brightness * brightness / 10000); }

void setAwake(bool on) {
  awake = on;
  ledcWrite(TFT_BL, on ? backlight() : 0);
}

// Shorten text with ".." until it fits; works on whichever surface will draw it.
String fit(TFT_eSPI &g, const char *text, int width, int font) {
  String s(text);
  if (g.textWidth(s, font) <= width) return s;
  while (s.length() > 1 && g.textWidth(s + "..", font) > width) s.remove(s.length() - 1);
  return s + "..";
}

uint16_t headerButton(int slot, int x, int w, bool lit) {
  uint16_t fill = lit ? C_GAME : (pressed && pressSlot == slot ? C_PRESS : C_TILE);
  tft.fillRoundRect(x, 2, w, HEADER_H - 4, 6, fill);
  tft.drawRoundRect(x, 2, w, HEADER_H - 4, 6, lit ? C_GAME : C_DIM);
  tft.setTextColor(lit ? C_BG : TFT_WHITE, fill);
  return fill;
}

// The usual fan, with as many of its arcs lit as the signal is strong. Orange means it is only just holding on.
void drawSignal() {
  if (hidden()) return;
  int x = nameX() - signalW() + 13, y = HEADER_H / 2 + 7;
  tft.fillRect(x - 12, 2, 24, HEADER_H - 4, C_BG);
  uint16_t on = wifiArcs ? TFT_WHITE : C_GAME;
  tft.fillSmoothCircle(x, y, 2, on, C_BG);
  for (int i = 1; i <= 3; i++) tft.drawArc(x, y, 3 + i * 4, 1 + i * 4, 135, 225, i <= wifiArcs ? on : C_PRESS, C_BG, true);
}

// Looks at the signal. It has to change by a few dBm past a step, so the arcs do not flicker between two.
void checkSignal() {
  static const int steps[] = {-80, -70, -60};
  int was = wifiArcs, now = -1;
  if (local ? wifi.on : linked && pc == &wifi) {
    int dbm = WiFi.RSSI();
    now = 0;
    if (local && !wifi.joined()) now = 0;
    else if (!dbm) now = max(was, 0);   // it is just joining again
    else for (int i = 0; i < 3; i++) if (dbm >= steps[i] + (was > i ? -3 : 0)) now = i + 1;
  }
  if (now == was) return;
  wifiArcs = now;
  if (!live() || !awake) return;
  if ((was < 0) != (now < 0)) drawHeader();   // the name moves over for it
  else drawSignal();
}

void drawHeader() {
  if (hidden()) return;
  tft.fillRect(0, 0, screenW, HEADER_H, C_BG);
  tft.setTextDatum(MC_DATUM);
  int side = sideW(), mid = HEADER_H / 2;
  if (side && backName[0]) {
    headerButton(BACK_SLOT, 2, side - 2, false);
    tft.fillTriangle(15, mid - 6, 15, mid + 6, 8, mid, C_SOFT);
    tft.drawString(fit(tft, backName, side - 26, 2), 19 + (side - 24) / 2, mid, 2);
  }
  if (side) {
    int x = screenW - side;
    headerButton(NEXT_SLOT, x, side - 2, false);
    tft.fillTriangle(screenW - 16, mid - 6, screenW - 16, mid + 6, screenW - 9, mid, C_SOFT);
    tft.drawString(fit(tft, nextName, side - 26, 2), x + 5 + (side - 24) / 2, mid, 2);
  }
  if (showWhisper()) {
    // Lit while everyone is turned down, so it is obvious how to get them back.
    headerButton(WHISPER_SLOT, whisperX(), whisperW(), whisper);
    tft.drawString("Whisper", whisperX() + whisperW() / 2, mid, 2);
  }
  tft.setTextColor(TFT_WHITE, C_BG);
  int room = nameW() - 8;
  String name = "";
  if (paged()) {
    // More people than fit: tapping the name shows the next of them.
    headerButton(PEOPLE_SLOT, nameX(), nameW(), false);
    name = String(page + 1) + "/" + String(pageCount());
    room -= tft.textWidth(name, 2) + 14;
  }
  if (signalW()) drawSignal();
  if (room >= 40) name = fit(tft, mode == 'C' && tabName[0] ? tabName : title, room, 2) + (name.length() ? "  " + name : name);
  tft.drawString(name, nameX() + nameW() / 2, mid, 2);
  tft.setTextColor(TFT_WHITE, C_BG);
}

// A tile border this many pixels thick, drawn inwards on the sprite.
void outline(int width, uint16_t colour) {
  for (int i = 0; i < width; i++) spr.drawRoundRect(i, i, tileW - 2 * i, tileH - 2 * i, 8 - i, colour);
}

// Draws an icon on the sprite, blending its edges into the tile.
bool drawIcon(Tile *t, int x, int y, uint16_t bg) {
  Icon *icon = findIcon(t->icon);
  if (!icon || icon->got < ICON_BYTES) return false;
  icon->used = millis();
  uint16_t shades[16];
  for (int i = 0; i < 16; i++) shades[i] = icon->mask ? spr.alphaBlend(i * 17, TFT_WHITE, bg) : icon->palette[i];
  for (int i = 0; i < ICON * ICON; i++) {
    uint8_t v = i & 1 ? icon->pixels[i / 2] & 15 : icon->pixels[i / 2] >> 4;
    if (v) spr.drawPixel(x + i % ICON, y + i / ICON, shades[v]);
  }
  return true;
}

// Fills the sprite with a tile's picture. False when it is not here yet.
bool drawPicture(Tile *t) {
  int i = isPicture(t) ? findPicture(t->icon, tileW, tileH) : -1;
  if (i < 0) return false;
  uint16_t colours[PIC_COLOURS / 2];
  uint8_t row[240];
  uint32_t at = i * PIC_PLACE + sizeof(PicHead);
  if (esp_partition_read(picFlash, at, colours, sizeof colours)) return false;
  for (int y = 0; y < tileH; y++) {
    if (esp_partition_read(picFlash, at + sizeof colours + y * tileW, row, tileW)) return false;
    // The corners are round, like every other tile's.
    int edge = min(y, tileH - 1 - y), cut = 0;
    if (edge < 8) cut = lroundf(8 - sqrtf(64 - (7.5f - edge) * (7.5f - edge)));
    for (int x = 0; x < tileW; x++) spr.drawPixel(x, y, x < cut || x >= tileW - cut ? C_BG : colours[row[x]]);
  }
  pics[i].used = ++picUses;
  return true;
}

void drawCustom(int slot, Tile *t) {
  bool down = pressed && pressSlot == slot;
  uint16_t accent = PALETTE[t->colour % 6];
  if (drawPicture(t)) {
    const char *text = t->value[0] ? t->value : t->detail;
    if (text[0]) {
      int font = t->value[0] && spr.textWidth(text, 4) <= tileW - 16 ? 4 : 2, h = font == 4 ? 30 : 22;
      spr.fillRect(4, tileH - 4 - h, tileW - 8, h, C_BG);
      spr.setTextDatum(MC_DATUM);
      spr.setTextColor(TFT_WHITE, C_BG);
      spr.drawString(fit(spr, text, tileW - 12, font), tileW / 2, tileH - 3 - h / 2, font);
    }
    if (down || t->lit) outline(4, down ? TFT_WHITE : accent);
    spr.pushSprite(tileX(slot), tileY(slot));
    return;
  }
  uint16_t bg = t->lit ? accent : (down ? C_PRESS : C_TILE);
  const int cx = tileW / 2;
  spr.fillSprite(C_BG);
  spr.fillRoundRect(0, 0, tileW, tileH, 8, bg);
  outline(2, down && t->lit ? TFT_WHITE : accent);
  if (t->hold) spr.fillTriangle(tileW - 14, 5, tileW - 6, 5, tileW - 6, 13, t->lit ? TFT_WHITE : accent);  // a corner: hold for more
  if (t->twice) for (int x = 9; x <= 16; x += 7) spr.fillCircle(x, 9, 2, t->lit ? TFT_WHITE : accent);  // two dots: tap twice for more
  spr.setTextDatum(MC_DATUM);
  if (t->value[0] || t->bar >= 0) {
    // A reading: label, big figure, detail, bar.
    spr.setTextColor(TFT_WHITE, bg);
    spr.drawString(fit(spr, t->name, tileW - 12, 2), cx, tileH * 17 / 106, 2);
    spr.setTextColor(TFT_WHITE, bg);
    // With an icon the figure moves over to make room.
    bool pictured = drawIcon(t, 6, tileH * 46 / 106 - ICON / 2, bg);
    int room = pictured ? tileW - ICON - 14 : tileW - 8, valueX = pictured ? ICON + 8 + room / 2 : cx;
    int font = pictured && spr.textWidth(t->value, 4) > room ? 2 : 4;
    spr.drawString(fit(spr, t->value, room, font), valueX, tileH * 46 / 106, font);
    if (t->detail[0]) {
      spr.setTextColor(t->lit ? TFT_WHITE : C_SOFT, bg);
      spr.drawString(fit(spr, t->detail, tileW - 12, 2), cx, tileH * 70 / 106, 2);
    }
    if (t->bar >= 0) {
      int barW = tileW - 20, barY = tileH * 86 / 106;
      spr.fillRect(10, barY, barW, 6, C_TRACK);
      spr.fillRect(10, barY, barW * constrain(t->bar, 0, 100) / 100, 6, t->lit ? TFT_WHITE : accent);
    }
  } else {
    // A button: its label as large as fits, and an optional detail line.
    spr.setTextColor(TFT_WHITE, bg);
    if (drawIcon(t, cx - ICON / 2, tileH * (t->detail[0] ? 9 : 16) / 106, bg)) {
      spr.setTextColor(TFT_WHITE, bg);
      spr.drawString(fit(spr, t->name, tileW - 12, 2), cx, tileH * (t->detail[0] ? 64 : 76) / 106, 2);
      if (t->detail[0]) {
        spr.setTextColor(t->lit ? TFT_WHITE : C_SOFT, bg);
        spr.drawString(fit(spr, t->detail, tileW - 12, 2), cx, tileH * 84 / 106, 2);
      }
      spr.pushSprite(tileX(slot), tileY(slot));
      return;
    }
    int labelY = t->detail[0] ? tileH * 42 / 106 : tileH / 2;
    if (spr.textWidth(t->name, 4) <= tileW - 12) spr.drawString(t->name, cx, labelY, 4);
    else spr.drawString(fit(spr, t->name, tileW - 12, 2), cx, labelY, 2);
    if (t->detail[0]) {
      spr.setTextColor(t->lit ? TFT_WHITE : C_SOFT, bg);
      spr.drawString(fit(spr, t->detail, tileW - 12, 2), cx, tileH * 72 / 106, 2);
    }
  }
  spr.pushSprite(tileX(slot), tileY(slot));
}

void drawTile(int slot) {
  if (hidden()) return;
  int x = tileX(slot), y = tileY(slot);
  Tile *t = tileAt(slot);
  if (!t) {
    tft.fillRect(x, y, tileW, tileH, C_BG);
    return;
  }
  if (isButton(t)) {
    drawCustom(slot, t);
    return;
  }
  bool down = pressed && pressSlot == slot;
  uint16_t bg = down ? C_PRESS : C_TILE;
  uint16_t accent = t->muted ? C_MUTE : (isCustom(t) ? PALETTE[t->colour % 6] : slot == GAME_SLOT ? C_GAME : C_USER);
  bool person = isCustom(t) ? t->loud : slot != GAME_SLOT;  // Discord volumes go up to 200%
  const int cx = tileW / 2;
  const int plusY = tileH * 14 / 106, nameY = tileH * 34 / 106, volY = tileH * 57 / 106;
  const int barY = tileH * 75 / 106, minusY = tileH * 93 / 106;

  spr.fillSprite(C_BG);
  spr.fillRoundRect(0, 0, tileW, tileH, 8, bg);
  uint16_t border = t->speaking ? C_LIVE : accent;
  outline(t->speaking ? 4 : 2, border);

  spr.setTextDatum(MC_DATUM);
  spr.setTextColor(TFT_WHITE, bg);
  spr.drawString(fit(spr, t->name, tileW - 12, 2), cx, nameY, 2);

  if (t->vol < 0) {
    spr.setTextColor(C_DIM, bg);
    spr.drawString("no audio", cx, volY, 2);
  } else {
    if (volumeMode < 2) {
      spr.fillRect(cx - 7, plusY - 1, 15, 3, C_DIM);   // plus
      spr.fillRect(cx - 1, plusY - 7, 3, 15, C_DIM);
      spr.fillRect(cx - 7, minusY - 1, 15, 3, C_DIM);   // minus
    }
    char buf[12];
    snprintf(buf, sizeof buf, "%d%%", t->vol);
    spr.setTextColor(t->muted ? C_MUTE : TFT_WHITE, bg);
    spr.drawString(!t->muted ? buf : t->light ? "OFF" : "MUTE", cx, volY, 4);
    int full = person ? 200 : 100, barW = tileW - 20;
    spr.fillRect(10, barY, barW, 6, C_TRACK);
    spr.fillRect(10, barY, barW * constrain(t->vol, 0, full) / full, 6, accent);
    if (person) spr.drawFastVLine(10 + barW / 2, barY - 2, 10, C_DIM);  // 100% mark
  }
  spr.pushSprite(x, y);
}

// ---- The logo, shown at power-on and until a PC answers ----

static const int LOGO = 96;                               // icon size
static const float LOGO_LEVELS[3] = { 0.45f, 0.8f, 0.6f };  // where its three sliders rest
static const uint32_t LOGO_HOLD_MS = 1200;                // how long the finished logo stays before connecting
uint32_t splashAt = 0, logoFrame = 0;
bool waitShown = false;

int splashTop() { return (screenH - 240) / 2; }

// The app's icon: a rounded blue square with three volume sliders, each 0 (bottom) to 1 (top).
void drawLogo(const float levels[3]) {
  static const int R = 21, TOP = 23, BOTTOM = 73;
  if (!logo.created() && !logo.createSprite(LOGO, LOGO)) return;
  for (int y = 0; y < LOGO; y++) {
    uint16_t c = RGB(108 - 44 * y / LOGO, 121 - 49 * y / LOGO, 255 - 59 * y / LOGO);
    int edge = min(y, LOGO - 1 - y);
    float inset = 0;
    if (edge < R) {
      float d = R - edge - 0.5f;
      inset = R - sqrtf(R * R - d * d);
    }
    int x = (int)inset;
    logo.drawFastHLine(0, y, LOGO, C_BG);
    logo.drawFastHLine(x, y, LOGO - 2 * x, c);
    uint16_t soft = logo.alphaBlend(255 * (1 - (inset - x)), c, C_BG);
    logo.drawPixel(x, y, soft);
    logo.drawPixel(LOGO - 1 - x, y, soft);
  }
  for (int i = 0; i < 3; i++) {
    int x = 27 + 21 * i;
    int y = BOTTOM - (int)roundf((BOTTOM - TOP) * levels[i]);
    logo.fillSmoothRoundRect(x - 3, TOP, 7, BOTTOM - TOP + 4, 3, RGB(145, 153, 240));
    logo.fillSmoothRoundRect(x - 3, y, 7, BOTTOM + 4 - y, 3, TFT_WHITE);
    logo.fillSmoothCircle(x, y, 8, TFT_WHITE);
    logo.fillSmoothCircle(x, y, 3, RGB(76, 86, 214));
  }
  logo.pushSprite((screenW - LOGO) / 2, splashTop() + 40);
}

// The name and the line under it; shown runs from 0 to 1 as they appear.
void drawName(float shown) {
  uint8_t a = 255 * shown;
  tft.setFreeFont(&FreeSansBold18pt7b);
  tft.setTextDatum(ML_DATUM);
  int left = tft.textWidth("Hobo"), x = (screenW - left - tft.textWidth("Deck")) / 2, y = splashTop() + 164;
  tft.setTextColor(tft.alphaBlend(a, TFT_WHITE, C_BG));
  tft.drawString("Hobo", x, y);
  tft.setTextColor(tft.alphaBlend(a, RGB(125, 137, 255), C_BG));
  tft.drawString("Deck", x + left, y);
  tft.setFreeFont(nullptr);
  int half = 60 * shown;
  tft.fillRect(screenW / 2 - half, splashTop() + 188, half * 2, 3, C_USER);
}

// The finished logo, for when a PC stops answering or the screen is turned round.
void drawSplash() {
  tft.fillScreen(C_BG);
  drawLogo(LOGO_LEVELS);
  drawName(1);
  splashAt = millis();
  waitShown = false;
}

// At power-on: the backlight comes up as the sliders spring into place, then the name fades in.
void bootAnimation() {
  tft.fillScreen(C_BG);
  uint32_t start = millis();
  float levels[3];
  while (true) {
    int t = millis() - start;
    for (int i = 0; i < 3; i++) {
      // Goes a little past its place, then settles back.
      float p = constrain((t - 150 - 130 * i) / 550.0f, 0.0f, 1.0f) - 1;
      levels[i] = LOGO_LEVELS[i] * (1 + 2.70158f * p * p * p + 1.70158f * p * p);
    }
    drawLogo(levels);
    float light = min(1.0f, t / 400.0f);
    ledcWrite(TFT_BL, max(1, (int)(backlight() * light * light)));
    if (t >= 650) drawName(min(1.0f, (t - 650) / 450.0f));
    if (t >= 1100) break;
    delay(8);
  }
  splashAt = millis();
}

// While waiting, the sliders move gently, like a mixer with something playing.
void idleSplash(uint32_t now) {
  if (now - logoFrame < 40) return;
  logoFrame = now;
  float t = (now - splashAt) / 1000.0f, swing = 0.14f * constrain(t - 0.5f, 0.0f, 1.0f);
  float levels[3];
  for (int i = 0; i < 3; i++) levels[i] = LOGO_LEVELS[i] + swing * sinf(t * (1.7f + 0.45f * i) + 2 * i);
  drawLogo(levels);
  if (t <= 2.5f) return;
  char says[64] = "Waiting for the PC app";
  if (wifi.joined()) snprintf(says, sizeof says, "Waiting for the PC app on Wi-Fi");
  else if (wifi.on) snprintf(says, sizeof says, "Joining %s", wifi.network());
  if (waitShown && !strcmp(says, waitText)) return;
  waitShown = true;
  strcpy(waitText, says);
  tft.fillRect(0, splashTop() + 204, screenW, 20, C_BG);
  tft.setTextDatum(MC_DATUM);
  tft.setTextColor(C_DIM, C_BG);
  tft.drawString(fit(tft, says, screenW - 8, 2), screenW / 2, splashTop() + 214, 2);
}

// Words over up to so many lines, centred on cy.
void drawWrapped(const char *text, int cy, int width, int font, int most, uint16_t bg) {
  String lines[4], left = text;
  int n = 0;
  while (left.length() && n < most) {
    int end = left.length();
    if (n < most - 1)
      while (end > 0 && tft.textWidth(left.substring(0, end), font) > width) {
        int gap = left.lastIndexOf(' ', end - 1);
        end = gap > 0 ? gap : end - 1;   // one long word is cut
      }
    if (end < 1) end = 1;
    lines[n++] = n == most ? fit(tft, left.c_str(), width, font) : left.substring(0, end);
    left = left.substring(end);
    left.trim();
  }
  int high = tft.fontHeight(font) + 4;
  tft.setTextColor(TFT_WHITE, bg);
  for (int i = 0; i < n; i++) tft.drawString(lines[i], screenW / 2, cy + (2 * i - n + 1) * high / 2, font);
}

void drawAlert() {
  uint16_t colour = PALETTE[alert.colour], bg = alertLit ? colour : C_BG;
  tft.fillScreen(bg);
  if (!alertLit) for (int i = 0; i < 8; i++) tft.drawRect(i, i, screenW - 2 * i, screenH - 2 * i, colour);
  tft.setTextDatum(MC_DATUM);
  int n = alertButtons(), room = screenH - (n ? ALERT_BUTTON_H + 8 : 0);
  drawWrapped(alert.title, room / 2 - 40, screenW - 36, 4, 2, bg);
  drawWrapped(alert.text, room / 2 + 20, screenW - 36, 2, 3, bg);
  tft.setTextColor(alertLit ? TFT_WHITE : C_DIM, bg);
  tft.drawString(n ? "Tap up here to dismiss" : "Tap to dismiss", screenW / 2, room - 20, 2);
  for (int i = 0; i < n; i++) {
    int w = (screenW - 16) / n, x = 8 + i * w, y = screenH - ALERT_BUTTON_H - 8;
    tft.fillRoundRect(x + 3, y, w - 6, ALERT_BUTTON_H - 4, 6, TFT_WHITE);
    tft.setTextColor(TFT_BLACK, TFT_WHITE);
    // Two words that do not fit side by side go one above the other.
    String label = alert.buttons[i], rest = "";
    int gap = label.lastIndexOf(' ');
    if (tft.textWidth(label, 2) > w - 14 && gap > 0) rest = label.substring(gap + 1), label = label.substring(0, gap);
    int mid = y + ALERT_BUTTON_H / 2 - 2;
    tft.drawString(fit(tft, label.c_str(), w - 14, 2), x + w / 2, rest.length() ? mid - 9 : mid, 2);
    if (rest.length()) tft.drawString(fit(tft, rest.c_str(), w - 14, 2), x + w / 2, mid + 9, 2);
  }
}

// Where the slider is on the screen. Upright it has the figure on its left and Mute on its right, lying down above and below it.
bool upright() { return volumeMode != 3; }
void slideTrack(int &x, int &y, int &w, int &h) {
  if (upright()) w = 72, h = screenH - 56, x = (screenW - w) / 2, y = 46;
  else w = screenW - 28, h = 64, x = 14, y = screenH / 2 - 30;
}
void slideMute(int &x, int &y, int &w, int &h) {
  int tx, ty, tw, th;
  slideTrack(tx, ty, tw, th);
  if (upright()) w = tx - 14, h = 56, x = screenW - w - 7, y = ty + (th - h) / 2;
  else w = 120, h = 46, x = (screenW - w) / 2, y = screenH - h - 10;
}

// Its figure and how far it is filled, or with all, the whole screen.
void drawSlide(bool all) {
  static int was = 0;
  int x, y, w, h, bx, by, bw, bh;
  slideTrack(x, y, w, h);
  slideMute(bx, by, bw, bh);
  uint16_t accent = slide.muted ? C_MUTE : slide.colour;
  int length = upright() ? h : w, full = slide.loud ? 200 : 100, fill = length * constrain(slide.vol, 0, full) / full;
  tft.setTextDatum(MC_DATUM);
  if (all) {
    tft.fillScreen(C_BG);
    tft.setTextDatum(ML_DATUM);
    tft.setTextColor(TFT_WHITE, C_BG);
    int font = tft.textWidth(slide.name, 4) <= screenW - 92 ? 4 : 2;
    tft.drawString(fit(tft, slide.name, screenW - 92, font), 10, 21, font);
    tft.setTextDatum(MC_DATUM);
    tft.fillRoundRect(screenW - 74, 4, 68, 34, 6, C_TILE);
    tft.setTextColor(TFT_WHITE, C_TILE);
    tft.drawString("Done", screenW - 40, 21, 2);
    tft.fillRoundRect(bx, by, bw, bh, 6, slide.muted ? C_MUTE : C_TILE);
    tft.setTextColor(TFT_WHITE, slide.muted ? C_MUTE : C_TILE);
    tft.drawString(slide.light ? (slide.muted ? "Turn on" : "Turn off") : (slide.muted ? "Unmute" : "Mute"), bx + bw / 2, by + bh / 2, 2);
    tft.drawRect(x - 2, y - 2, w + 4, h + 4, C_DIM);
    tft.fillRect(x, y, w, h, C_TRACK);
    was = 0;
  }
  // Only the part that changed, so it does not flicker.
  int from = min(was, fill), to = max(was, fill);
  uint16_t part = fill > was ? accent : C_TRACK;
  if (to > from) {
    if (upright()) tft.fillRect(x, y + h - to, w, to - from, part);
    else tft.fillRect(x + from, y, to - from, h, part);
  }
  was = fill;
  if (slide.loud) {   // 100%
    if (upright()) tft.drawFastHLine(x, y + h / 2, w, C_SOFT);
    else tft.drawFastVLine(x + w / 2, y, h, C_SOFT);
  }
  char buf[12];
  snprintf(buf, sizeof buf, "%d%%", slide.vol);
  tft.setTextColor(slide.muted ? C_MUTE : TFT_WHITE, C_BG);
  tft.setTextPadding(76);
  tft.drawString(!slide.muted ? buf : slide.light ? "OFF" : "MUTE", upright() ? x / 2 : screenW / 2, upright() ? y + h / 2 : 66, 4);
  tft.setTextPadding(0);
}

void openSlide(int slot) {
  Tile *t = tileAt(slot);
  if (!t || t->vol < 0) return;
  strlcpy(slide.name, t->name, sizeof slide.name);
  slide.vol = t->vol;
  slide.muted = t->muted;
  slide.light = t->light;
  slide.loud = isCustom(t) ? t->loud : slot != GAME_SLOT;
  slide.colour = isCustom(t) ? PALETTE[t->colour % 6] : slot == GAME_SLOT ? C_GAME : C_USER;
  strlcpy(slide.id, t->id, sizeof slide.id);
  slideAt = millis();
  slideSent = slide.vol;
  slideZone = '-';
  drawSlide(true);
}

// The clock by itself, as large as fits. all: the screen has something else on it.
void drawClock(bool all) {
  static char was[16], wasDay[24];
  char now[16] = "--:--", day[24] = "";
  if (off.knowsTime()) {
    tm t = off.local();
    Offline::clock(t, false, now, sizeof now);
    Offline::day(t, day, sizeof day);
  }
  if (all) {
    tft.fillScreen(C_BG);
    was[0] = wasDay[0] = 0;
  }
  int font = tft.textWidth("00:00", 8) <= screenW ? 8 : 7, y = screenH / 2;
  tft.setTextDatum(MC_DATUM);
  if (strcmp(was, now)) {
    tft.setTextColor(TFT_WHITE, C_BG);
    tft.setTextPadding(tft.textWidth("00:00", font));
    tft.drawString(now, screenW / 2, y - 14, font);
    strcpy(was, now);
  }
  if (strcmp(wasDay, day)) {
    tft.setTextColor(C_SOFT, C_BG);
    tft.setTextPadding(200);
    tft.drawString(day, screenW / 2, y + 48, 4);
    strcpy(wasDay, day);
  }
  tft.setTextPadding(0);
}

void drawAll() {
  if (local && localClock) {
    drawClock(true);
    return;
  }
  if (!live()) {
    drawSplash();
    return;
  }
  if (alerting()) {
    drawAlert();
    return;
  }
  if (slide.id[0]) {
    drawSlide(true);
    return;
  }
  drawHeader();
  if (mode == 'D' && userCount == 0) {
    tft.fillRect(0, HEADER_H, screenW, screenH - HEADER_H, C_BG);
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(C_DIM, C_BG);
    tft.drawString(fit(tft, message, screenW - 8, 2), screenW / 2, HEADER_H + cellH / 2, 2);
    for (int s = 3; s < 6; s++) drawTile(s);  // the game and call buttons
    return;
  }
  for (int s = 0; s < 6; s++) drawTile(s);
  // Clear the gaps around the tiles, where the waiting message may have been.
  int gridH = screenH - HEADER_H;
  for (int r = 0; r < rows; r++) tft.fillRect(0, HEADER_H + r * cellH, screenW, 2, C_BG);
  tft.fillRect(0, HEADER_H + rows * cellH, screenW, screenH - HEADER_H - rows * cellH, C_BG);
  tft.fillRect(0, HEADER_H, 1, gridH, C_BG);
  for (int c = 1; c < cols; c++) tft.fillRect(c * cellW - 1, HEADER_H, 2, gridH, C_BG);
  tft.fillRect(cols * cellW - 1, HEADER_H, screenW - cols * cellW + 1, gridH, C_BG);
}

void closeSlide() {
  slide.id[0] = 0;
  drawAll();
}

// The PC has sent the page again. The slider follows its tile, and closes when that is no longer on the page.
void followSlide() {
  Tile *t = nullptr;
  for (int s = 0; s < 6 && !t; s++) if (tileAt(s) && !strcmp(tileAt(s)->id, slide.id)) t = tileAt(s);
  if (mode == 'D') for (int i = 0; i < userCount && !t; i++) if (!strcmp(users[i].id, slide.id)) t = &users[i];
  if (!t || t->vol < 0) {
    closeSlide();
    return;
  }
  // What it says while a finger is on the slider, or just after, is already out of date.
  if (pressed || millis() - slideAt < SLIDE_SETTLE_MS || (t->vol == slide.vol && t->muted == slide.muted)) return;
  bool recolour = t->muted != slide.muted;
  slide.vol = slideSent = t->vol;
  slide.muted = t->muted;
  drawSlide(recolour);
}

// ---- Offline mode: the deck's own tiles, while there is no PC. Offline.h has the rest. ----

bool offIconsKept = true;   // or they are still to come from the PC, and to be saved

// What its own tiles show now.
void localTile(int slot, Tile &t) {
  const OffTile &o = off.saved.tiles[slot];
  memset(&t, 0, sizeof t);
  t.vol = t.bar = -1;
  if (!o.kind) return;
  t.id[0] = '0' + slot;
  strlcpy(t.name, o.label, sizeof t.name);
  strlcpy(t.icon, o.icon, sizeof t.icon);
  t.colour = o.colour;
  if (o.kind == 'c' || o.kind == 'd') {
    strcpy(t.value, "--");
    if (!off.knowsTime()) return;
    tm now = off.local();
    if (o.kind == 'c') {
      bool half = !strcmp(o.action, "12h");
      Offline::clock(now, half, t.value, sizeof t.value);
      if (half) strlcat(t.value, now.tm_hour < 12 ? " AM" : " PM", sizeof t.value);
      Offline::day(now, t.detail, sizeof t.detail);
    } else {
      snprintf(t.value, sizeof t.value, "%d %s", now.tm_mday, Offline::month(now));
      snprintf(t.detail, sizeof t.detail, "%d", now.tm_year + 1900);
    }
    return;
  }
  Offline::State s = off.state(slot);
  if (!wifi.joined()) {
    strcpy(t.detail, "No Wi-Fi");
  } else if (o.kind == 'r') {
    if (s.note[0] && millis() - s.noteAt < NOTE_MS) {
      strlcpy(t.detail, s.note, sizeof t.detail);
      t.lit = true;
    }
  } else if (s.known != 1) {
    strcpy(t.detail, s.known ? "No answer" : "Loading");
  } else if (!strcmp(o.action, "level")) {
    t.light = true;
    t.vol = t.bar = s.bright;
    t.muted = !s.on;
  } else {
    if (s.on) snprintf(t.detail, sizeof t.detail, "On, %d%%", s.bright);
    else strcpy(t.detail, "Off");
    t.lit = s.on && (!isdigit(o.action[0]) || abs(atoi(o.action) - s.bright) <= 2);
  }
}

void startLocal() {
  localClock = true;
  for (int i = 0; i < 6; i++) {
    localTile(i, custom[i]);
    if (custom[i].id[0]) localClock = false;
  }
  local = true;
  slide.id[0] = tapped[0] = 0;
  mode = 'C';
  tabName[0] = backName[0] = nextName[0] = message[0] = 0;
  strcpy(title, "Offline");
  // Their icons, if they are not still here from before.
  uint32_t at = offPlace + Offline::ICONS_AT, magic = 0;
  if (picFlash) esp_partition_read(picFlash, at, &magic, sizeof magic);
  for (int i = 0; magic == Offline::MAGIC && i < 6; i++) {
    static Icon icon;
    if (esp_partition_read(picFlash, at + sizeof magic + i * sizeof icon, &icon, sizeof icon)) break;
    if (!icon.key[0] || icon.key[8] || icon.got != ICON_BYTES || findIcon(icon.key)) continue;
    *newIcon(icon.key) = icon;
    findIcon(icon.key)->used = millis();
  }
  off.start();
  if (off.saved.stay && !awake) setAwake(true);
  checkSignal();
  drawAll();
}

void stopLocal() {
  off.stop();
  local = localClock = false;
  slide.id[0] = tapped[0] = 0;
  if (pressed) holdFired = true;   // it was meant for a tile that has gone
}

// Draws what has changed.
void followLocal(uint32_t now) {
  if (now - localAt < 100) return;
  localAt = now;
  if (localClock) {
    drawClock(false);
    return;
  }
  static Tile t;
  for (int i = 0; i < 6; i++) {
    localTile(i, t);
    if (!memcmp(&t, &custom[i], sizeof t)) continue;
    custom[i] = t;
    drawTile(i);
  }
  if (slide.id[0]) followSlide();
}

// Saves the icons of its own tiles, once they are all here. The same ones are not written twice.
void keepOffIcons() {
  offIconsKept = true;
  if (!picFlash) return;
  uint32_t at = offPlace + Offline::ICONS_AT, magic = 0;
  esp_partition_read(picFlash, at, &magic, sizeof magic);
  bool same = magic == Offline::MAGIC;
  static const Icon none = {};
  for (int i = 0; i < 6 && same; i++) {
    char had[9] = "";
    esp_partition_read(picFlash, at + sizeof magic + i * sizeof(Icon), had, sizeof had);
    Icon *icon = findIcon(off.saved.tiles[i].icon);
    same = !strncmp(had, icon ? icon->key : "", sizeof had);
  }
  if (same) return;
  esp_partition_erase_range(picFlash, at, PIC_PLACE - Offline::ICONS_AT);
  for (int i = 0; i < 6; i++) {
    Icon *icon = findIcon(off.saved.tiles[i].icon);
    esp_partition_write(picFlash, at + sizeof magic + i * sizeof(Icon), icon ? icon : &none, sizeof(Icon));
  }
  magic = Offline::MAGIC;
  esp_partition_write(picFlash, at, &magic, sizeof magic);   // last, so half of them is none
}

// Sends the panel's own memory back as hex, so the display can be checked from the PC.
void screenshot() {
  static uint16_t row[320];
  pc->printf("SHOT %d %d\n", screenW, screenH);
  for (int y = 0; y < screenH; y++) {
    tft.readRect(0, y, screenW, 1, row);
    static char hex[320 * 4 + 1];
    for (int x = 0; x < screenW; x++) sprintf(hex + x * 4, "%04x", row[x]);
    pc->println(hex);
  }
  pc->println("SHOTEND");
  lastRx = millis();
}

void copyText(char *dst, size_t size, const char *src) { strlcpy(dst, src ? src : "", size); }

// ---- New firmware from the PC, with no buttons to press ----
// It goes into the half of the flash not in use, and the deck only switches to it once the MD5 of the
// whole thing matches. Until then, unplugging the deck just leaves it on the firmware it had.
//   PC -> deck   blocks of <number, 4 bytes> <2048 bytes, padded> <CRC32 of both, 4 bytes>, little endian
//   deck -> PC   K = send the next, N = send that again, D = done and restarting, E = given up

static const uint32_t UPDATE_BLOCK = 2048, UPDATE_BAUD = 460800;
static uint8_t updateBuf[4 + UPDATE_BLOCK + 4];

void drawUpdate(int percent) {
  int w = 180, x = (screenW - w) / 2, y = splashTop() + 196;
  if (percent == 0) {
    tft.fillScreen(C_BG);
    drawLogo(LOGO_LEVELS);
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(TFT_WHITE, C_BG);
    tft.drawString("Updating...", screenW / 2, splashTop() + 164, 4);
    tft.fillRect(x, y, w, 8, C_TILE);
    tft.setTextColor(C_DIM, C_BG);
    tft.drawString("Keep the deck plugged in", screenW / 2, splashTop() + 222, 2);
  }
  tft.fillRect(x, y, w * percent / 100, 8, C_USER);
}

// Returns how much of a block arrived: 0 if the PC has gone quiet.
size_t readBlock() {
  size_t got = 0;
  uint32_t last = millis();
  while (got < sizeof updateBuf) {
    int n = pc->available();
    if (n > 0) {
      while (n-- > 0 && got < sizeof updateBuf) updateBuf[got++] = pc->read();
      last = millis();
    } else {
      if (millis() - last > (got ? 200 : 10000)) break;
      delay(1);
    }
  }
  return got;
}

void receiveUpdate(uint32_t size, const char *md5) {
  if (!size || strlen(md5) != 32 || !Update.begin(size)) {
    pc->println("UPDATE\tNO");
    return;
  }
  Update.setMD5(md5);
  setAwake(true);
  drawUpdate(0);
  pc->println("UPDATE\tREADY");
  pc->flush();
  if (pc == &Serial) Serial.updateBaudRate(UPDATE_BAUD);

  uint32_t done = 0;
  bool ok = false;
  int shown = 0;
  while (true) {
    size_t got = readBlock();
    if (!got) break;
    uint32_t number, crc;
    memcpy(&number, updateBuf, 4);
    memcpy(&crc, updateBuf + 4 + UPDATE_BLOCK, 4);
    bool good = got == sizeof updateBuf && crc == esp_rom_crc32_le(0, updateBuf, 4 + UPDATE_BLOCK);
    uint32_t next = done / UPDATE_BLOCK;
    if (good && number + 1 == next) {  // the PC missed the last answer
      pc->write('K');
      continue;
    }
    if (!good || number != next) {
      delay(30);
      while (pc->available()) pc->read();
      pc->write('N');
      continue;
    }
    uint32_t len = min(UPDATE_BLOCK, size - done);
    if (Update.write(updateBuf + 4, len) != len) break;
    done += len;
    if (done == size) {
      ok = Update.end();  // checks the MD5
      break;
    }
    pc->write('K');
    int percent = 100ULL * done / size;
    if (percent != shown) drawUpdate(shown = percent);
  }
  pc->write(ok ? 'D' : 'E');
  pc->flush();
  if (ok) {
    drawUpdate(100);
    delay(300);
    ESP.restart();
  }
  Update.abort();
  if (pc == &Serial) Serial.updateBaudRate(115200);
  linked = false;
  lastActive = millis();
  drawAll();
}

// Asks for the first icon or picture on show that is not here, one at a time.
void askIcon() {
  if (!linked) return;
  for (int s = 0; s < 12; s++) {   // the page's, then those for offline mode
    Tile *t = s < 6 ? tileAt(s) : nullptr;
    const char *key = s >= 6 ? (off.saved.on ? off.saved.tiles[s - 6].icon : "") : t && isButton(t) ? t->icon : "";
    if (!key[0]) continue;
    if (key[0] == 'p') {
      if (!picCount || findPicture(key, tileW, tileH) >= 0) continue;
      if (!strcmp(picKey, key) && picW == tileW && picH == tileH && millis() - picAskedAt < 1500) return;
      askPicture(key);
      return;
    }
    if (s >= 6 && offIconsKept) continue;
    Icon *icon = findIcon(key);
    if (icon && icon->got == ICON_BYTES) continue;
    if (!strcmp(iconAsked, key) && millis() - iconAskedAt < 1500) return;
    strcpy(iconAsked, key);
    iconAskedAt = millis();
    pc->printf("ICON\t%s\n", key);
    return;
  }
  if (!offIconsKept) keepOffIcons();
}

// The rest of a picture has come: save it and show it.
void pictureCame() {
  if (esp_rom_crc32_le(0, picBuf, picSize) != picCrc) {
    picGot = 0;  // spoilt on the way
    askPicture(picKey);
    return;
  }
  if (!keepPicture()) picCount = 0;  // the flash is not working, so do without rather than ask for ever
  char key[9];
  strcpy(key, picKey);
  forgetComing();
  pc->println("PIC\tkept");
  for (int s = 0; s < 6; s++) {
    Tile *t = tileAt(s);
    if (linked && t && isButton(t) && !strcmp(t->icon, key)) drawTile(s);
  }
  askIcon();
}

void handleLine(char *s) {
  char *f[13] = {};
  int n = 0;
  for (char *p = s; p && n < 13;) f[n++] = strsep(&p, "\t");
  const char *cmd = f[0];
  lastRx = millis();

  if (!strcmp(cmd, "PING")) {
    pc->println("PONG");
  } else if (!strcmp(cmd, "BEGIN")) {
    incomingCount = 0;
    incomingGame = Tile();
    copyText(incomingTitle, sizeof incomingTitle, f[1]);
    copyText(incomingMessage, sizeof incomingMessage, f[2]);
    incomingWhisper = n >= 4 && f[3][0] == '1';
    copyText(incomingTab, sizeof incomingTab, n >= 5 ? f[4] : "");
    incomingMode = n >= 6 && f[5][0] == 'C' ? 'C' : 'D';
    copyText(incomingBack, sizeof incomingBack, n >= 7 ? f[6] : "");
    copyText(incomingNext, sizeof incomingNext, n >= 8 ? f[7] : "Next");
    for (int i = 0; i < 6; i++) incomingCustom[i] = Tile();
    incomingAlert = Alert();
  } else if (!strcmp(cmd, "ALERT") && n >= 5) {
    copyText(incomingAlert.key, sizeof incomingAlert.key, f[1]);
    incomingAlert.colour = atoi(f[2]) % 6;
    incomingAlert.steady = strchr(f[2], 's');
    copyText(incomingAlert.title, sizeof incomingAlert.title, f[3]);
    copyText(incomingAlert.text, sizeof incomingAlert.text, f[4]);
    for (int i = 0; i < 3 && 5 + i < n; i++) copyText(incomingAlert.buttons[i], sizeof incomingAlert.buttons[i], f[5 + i]);
  } else if (!strcmp(cmd, "U") && n >= 6 && incomingCount < MAX_USERS) {
    Tile &t = incoming[incomingCount++];
    copyText(t.id, sizeof t.id, f[1]);
    copyText(t.name, sizeof t.name, f[2]);
    t.vol = atoi(f[3]);
    t.muted = f[4][0] == '1';
    t.speaking = f[5][0] == '1';
  } else if (!strcmp(cmd, "G") && n >= 4) {
    copyText(incomingGame.id, sizeof incomingGame.id, "game");
    copyText(incomingGame.name, sizeof incomingGame.name, f[1]);
    incomingGame.vol = atoi(f[2]);
    incomingGame.muted = f[3][0] == '1';
    incomingGame.speaking = false;
  } else if (!strcmp(cmd, "K") && n >= 9) {
    int slot = atoi(f[1]);
    if (slot < 0 || slot > 5) return;
    Tile &t = incomingCustom[slot];
    copyText(t.id, sizeof t.id, f[2]);
    copyText(t.name, sizeof t.name, f[3]);
    copyText(t.value, sizeof t.value, f[4]);
    copyText(t.detail, sizeof t.detail, f[5]);
    t.bar = atoi(f[6]);
    t.colour = atoi(f[7]) % 6;
    t.lit = f[8][0] == '1';
    int volume = n >= 10 ? atoi(f[9]) : 0;
    t.vol = volume ? t.bar : -1;
    t.muted = volume & 2;
    t.loud = volume & 4;
    t.speaking = volume & 8;
    t.light = volume & 16;
    copyText(t.icon, sizeof t.icon, n >= 11 ? f[10] : "");
    t.hold = n >= 12 && f[11][0] == '1';
    t.twice = n >= 13 && f[12][0] == '1';
  } else if (!strcmp(cmd, "ICON") && n >= 3) {
    Icon *icon = newIcon(f[1]);
    icon->mask = f[2][0] == 'M';
    for (int i = 0; i < 16; i++) {
      char hex[5] = "";
      if (n >= 4 && strlen(f[3]) == 64) strlcpy(hex, f[3] + i * 4, sizeof hex);
      icon->palette[i] = strtoul(hex, nullptr, 16);
    }
  } else if (!strcmp(cmd, "I") && n >= 4) {
    Icon *icon = findIcon(f[1]);
    size_t len = 0;
    if (!icon || atoi(f[2]) != icon->got) return;  // a piece is missing: it is asked for again
    if (mbedtls_base64_decode(icon->pixels + icon->got, ICON_BYTES - icon->got, &len, (const uint8_t *)f[3], strlen(f[3]))) return;
    icon->got += len;
    if (icon->got < ICON_BYTES) return;
    iconAsked[0] = 0;
    for (int s = 0; s < 6; s++) {
      Tile *t = tileAt(s);
      if (linked && t && isButton(t) && !strcmp(t->icon, icon->key)) drawTile(s);
    }
    askIcon();
  } else if (!strcmp(cmd, "PIC") && n >= 5) {
    if (!picBuf || strcmp(f[1], picKey) || atoi(f[2]) != picW || atoi(f[3]) != picH) return;
    picCrc = strtoul(f[4], nullptr, 16);
    picAnswered = true;
  } else if (!strcmp(cmd, "P") && n >= 4) {
    size_t len = 0;
    if (!picBuf || !picAnswered || strcmp(f[1], picKey) || strtoul(f[2], nullptr, 10) != picGot) return;  // it is asked for again
    if (mbedtls_base64_decode(picBuf + picGot, picSize - picGot, &len, (const uint8_t *)f[3], strlen(f[3]))) return;
    picGot += len;
    picAskedAt = millis();
    if (picGot >= picSize) pictureCame();
    else if (picGot >= picEnd) askPicture(picKey);
  } else if (!strcmp(cmd, "END")) {
    // A custom page that only changed its readings redraws just the tiles that changed.
    bool sameAlert = !strcmp(alert.key, incomingAlert.key) && !strcmp(alert.title, incomingAlert.title) && !strcmp(alert.text, incomingAlert.text) && !memcmp(alert.buttons, incomingAlert.buttons, sizeof alert.buttons);
    bool newAlert = strcmp(alert.key, incomingAlert.key) && incomingAlert.title[0];
    bool covered = linked && awake && sameAlert && alert.title[0];   // the page under an alert can change unseen
    bool sameView = sameAlert && linked && awake && mode == 'C' && incomingMode == 'C' && !strcmp(tabName, incomingTab) &&
                    !strcmp(title, incomingTitle) && !strcmp(backName, incomingBack) && !strcmp(nextName, incomingNext);
    if (sameView) {
      for (int i = 0; i < 6; i++) {
        if (!memcmp(&custom[i], &incomingCustom[i], sizeof(Tile))) continue;
        custom[i] = incomingCustom[i];
        drawTile(i);
      }
    }
    memcpy(custom, incomingCustom, sizeof custom);
    mode = incomingMode;
    strcpy(tabName, incomingTab);
    strcpy(backName, incomingBack);
    strcpy(nextName, incomingNext);
    memcpy(users, incoming, sizeof(Tile) * incomingCount);
    userCount = incomingCount;
    game = incomingGame;
    strcpy(title, incomingTitle);
    strcpy(message, incomingMessage);
    whisper = incomingWhisper;
    page = min(page, pageCount() - 1);
    if (local) stopLocal();
    alert = incomingAlert;
    if (newAlert) {
      slide.id[0] = 0;
      alertAt = millis();
      alertLit = !alert.steady;
      tapped[0] = 0;
      if (pressed) holdFired = true;   // a touch meant for what was there before
    }
    if (linked && awake && slide.id[0]) {
      followSlide();
    } else if (!sameView && !covered) {
      linked = true;
      if (!awake) setAwake(true);
      drawAll();
    }
    askIcon();
  } else if (!strcmp(cmd, "SPK") && n >= 3) {
    for (int i = 0; i < userCount; i++) {
      if (strcmp(users[i].id, f[1])) continue;
      users[i].speaking = f[2][0] == '1';
      if (linked && mode == 'D' && i / USERS_PER_PAGE == page) drawTile(i % USERS_PER_PAGE);
    }
    for (int s = 0; s < 6; s++) {
      if (mode != 'C' || custom[s].vol < 0 || strcmp(custom[s].id, f[1])) continue;
      custom[s].speaking = f[2][0] == '1';
      if (linked) drawTile(s);
    }
  } else if (!strcmp(cmd, "OFF")) {
    off.head(n, f);
  } else if (!strcmp(cmd, "OFFT")) {
    off.tile(n, f);
  } else if (!strcmp(cmd, "OFFE")) {
    off.done();
    offIconsKept = false;
    askIcon();
  } else if (!strcmp(cmd, "UPDATE") && n >= 3) {
    if (local) stopLocal();
    receiveUpdate(strtoul(f[1], nullptr, 10), f[2]);
  } else if (!strcmp(cmd, "WIFI") && pc == &Serial) {   // never over Wi-Fi: the cable is what makes it safe
    wifiAsked = true;
    wifiTold = "";
    if (n >= 5 && !strcmp(f[1], "SET")) wifi.set(f[2], f[3], f[4]);
    else if (n >= 2 && !strcmp(f[1], "OFF")) wifi.forget();
    else if (n >= 2 && !strcmp(f[1], "SCAN")) wifi.scan();
  } else if (!strcmp(cmd, "SHOT")) {
    screenshot();
  } else if (!strcmp(cmd, "CFG") && n >= 3) {
    int r = atoi(f[1]) & 3;
    bool inv = f[2][0] == '1';
    int b = n >= 4 ? constrain(atoi(f[3]), 5, 100) : brightness;
    if (b != brightness) {
      brightness = b;
      brightnessChanged = millis() | 1;
      setAwake(true);
    }
    int g = n >= 5 ? constrain(atoi(f[4]), 0, 4) : gammaMode;
    if (g != gammaMode) {
      gammaMode = g;
      prefs.putInt("gamma", g);
      applyGamma();
    }
    int v = n >= 6 ? constrain(atoi(f[5]), 0, 3) : volumeMode;
    bool other = v != volumeMode;
    if (other) {
      volumeMode = v;
      prefs.putInt("volumes", v);
      slide.id[0] = 0;
    }
    if (r == rotation && inv == invertColours) {
      if (other && linked) drawAll();
      return;
    }
    rotation = r;
    invertColours = inv;
    prefs.putInt("rotation", r);
    prefs.putBool("invert", inv);
    applyScreen();
    drawAll();
  }
}

// Whether a line on USB is from HoboDeck, rather than noise or some other program.
bool fromPc(const char *s) {
  return !strncmp(s, "BEGIN\t", 6) || !strncmp(s, "CFG\t", 4) || !strncmp(s, "WIFI", 4) || !strncmp(s, "UPDATE\t", 7) || !strcmp(s, "PING") || !strcmp(s, "SHOT");
}

void readLines(Stream &from, LineIn &line) {
  while (from.available()) {
    char c = from.read();
    if (c == '\n') {
      line.text[line.len] = 0;
      bool any = line.len;
      line.len = 0;
      if (&from == &Serial && pc != &Serial) {
        if (!fromPc(line.text)) continue;
        pc = &Serial;
        wifi.drop();
      }
      if (any && pc == &from) handleLine(line.text);
    } else if (c != '\r' && line.len < sizeof line.text - 1) {
      line.text[line.len++] = c;
    }
  }
}

void sayHello(Print &to) {
  // The chip's own id lets the PC keep separate screen settings for each deck.
  to.printf("CYDDECK\t%d\t%012llx\t%d\t%d\t%d\t%d\n", FIRMWARE_VERSION, ESP.getEfuseMac(), rotation, invertColours ? 1 : 0, brightness, gammaMode);
}

// What was done to a tile: for the PC, or for the deck itself while there is none.
void tell(const char *id, char action) {
  if (local) off.act(atoi(id), action);
  else pc->printf("T\t%s\t%c\n", id, action);
}

void sendTouch(int slot, char action) {
  Tile *t = tileAt(slot);
  if (t && t->vol >= 0) tell(t->id, action);
}

void sendSlide() {
  if (slide.vol == slideSent) return;
  if (local) off.act(atoi(slide.id), '=', slide.vol);
  else pc->printf("T\t%s\t=%d\n", slide.id, slide.vol);
  slideSent = slide.vol;
  slideSentAt = millis();
}

int middle(const int16_t *v, int n) {
  int16_t s[7];
  for (int i = 0; i < n; i++) {
    int j = i;
    for (; j > 0 && s[j - 1] > v[i]; j--) s[j] = s[j - 1];
    s[j] = v[i];
  }
  return s[n / 2];
}

// A finger on the slider's screen. The first and last readings of a touch can be far out, so it goes by the middle one
// of several that are a little old.
void slideTouch(int x, int y) {
  uint32_t now = millis();
  slideAt = now;
  if (holdFired || (slideReadings && now - slideReadAt < 5)) return;
  slideReadAt = now;
  for (int i = 6; i > 0; i--) slideX[i] = slideX[i - 1], slideY[i] = slideY[i - 1];
  slideX[0] = x;
  slideY[0] = y;
  if (slideReadings < 1000) slideReadings++;
  if (slideReadings < 6) return;   // the first is never used, nor the two latest
  int n = min(slideReadings - 3, 5), px = middle(slideX + 2, n), py = middle(slideY + 2, n);
  int tx, ty, tw, th, bx, by, bw, bh;
  slideTrack(tx, ty, tw, th);
  slideMute(bx, by, bw, bh);
  if (!slideZone) {
    if (py < 42 && px > screenW - 90) slideZone = 'x';
    else if (px >= bx - 6 && px < bx + bw + 6 && py >= by - 6 && py < by + bh + 6) slideZone = 'm';
    else if (px >= tx - 14 && px < tx + tw + 14 && py >= ty - 6 && py < ty + th + 14) slideZone = 's';
    else slideZone = '-';
  }
  if (slideZone != 's') return;
  // The ends have a little to spare, as a finger does not reach the very edge of the glass.
  int length = (upright() ? th : tw) - 12, at = constrain(upright() ? ty + th - 6 - py : px - tx - 6, 0, length);
  int full = slide.loud ? 200 : 100, step = slide.loud ? 5 : 2, vol = (at * full / step + length / 2) / length * step;
  if (vol == slide.vol && !slide.muted) return;
  bool recolour = slide.muted;
  if (recolour) slideSent = -1;   // moving it turns it back on, even to where it was
  slide.vol = vol;
  slide.muted = false;
  drawSlide(recolour);
  if (now - slideSentAt > SLIDE_SEND_MS) sendSlide();
}

void slideReleased() {
  if (holdFired) return;
  if (slideZone == 's') sendSlide();
  else if (slideZone == 'x') closeSlide();
  else if (slideZone == 'm') {
    pc->printf("T\t%s\tm\n", slide.id);
    slide.muted = !slide.muted;
    drawSlide(true);
  }
}

// Which part of a volume tile a touch is on. The middle is only for mute, when holding does something else.
char volumePart(int slot) {
  int mid = tileY(slot) + tileH / 2, y = dragCount >= 3 ? dragFromY : pressY;
  if (volumeMode == 1 && abs(y - mid) < tileH / 6) return 'm';
  return y < mid ? '+' : '-';
}

// Says that the waiting tap was only one.
void sendTapped() {
  if (tapped[0] && live()) tell(tapped, 'p');
  tapped[0] = 0;
}

// Where on the screen a reading is. Touch is always read as rotation 1, then turned to match.
void touchAt(const TS_Point &p, int &x, int &y) {
  int lx = constrain(map(p.x, TX_MIN, TX_MAX, 0, 320), 0, 319);
  int ly = constrain(map(p.y, TY_MIN, TY_MAX, 0, 240), 0, 239);
  switch (rotation) {
    case 0: x = 239 - ly; y = lx; break;
    case 1: x = lx; y = ly; break;
    case 2: x = ly; y = 319 - lx; break;
    default: x = 319 - lx; y = 239 - ly; break;
  }
}

// Follows the finger. The first and last readings of a touch can be far out, so neither is trusted:
// it starts from the third, and ends at the one two before the last.
void drag(int x, int y) {
  for (int i = 2; i > 0; i--) dragX[i] = dragX[i - 1], dragY[i] = dragY[i - 1];
  dragX[0] = x;
  dragY[0] = y;
  dragCount++;
  if (dragCount == 3) dragFromX = x, dragFromY = y;
  if (dragCount < 6 || dragging) return;
  dragging = true;
  for (int i = 0; i < 3; i++) if (abs(dragX[i] - dragFromX) < 40) dragging = false;
}

// 1 for a swipe to the next page, -1 for the one before, 0 for anything else.
int swiped() {
  if (!dragging || !sideW() || lastTouch - pressAt > 1200) return 0;
  int dx = dragX[2] - dragFromX, dy = dragY[2] - dragFromY;
  if (abs(dx) < screenW * 3 / 10 || abs(dx) < 2 * abs(dy)) return 0;
  return dx < 0 ? 1 : -1;
}

void readTouch() {
  uint32_t now = millis();
  if (tapped[0] && !pressed && now - tappedAt > DOUBLE_MS) sendTapped();
  if (ts.touched()) {
    TS_Point p = ts.getPoint();
    lastTouch = now;
    if (!pressed) {
      pressed = true;
      pressAt = now;
      touchAt(p, pressX, pressY);
      dragCount = 0;
      dragging = false;
      repeating = false;
      slideZone = 0;
      slideReadings = 0;
      drag(pressX, pressY);
      holdFired = !awake;  // the touch that wakes the screen does nothing else
      lastActive = now;
      if (!awake) setAwake(true);
      if (alerting()) {
        pressSlot = NO_SLOT;
        tapped[0] = 0;
        int n = alertButtons();
        char did = n && pressY >= screenH - ALERT_BUTTON_H - 12 ? '1' + constrain((pressX - 8) * n / (screenW - 16), 0, n - 1) : 'p';
        if (!holdFired && now - alertAt > ALERT_GRACE_MS) pc->printf("T\talert:%s\t%c\n", alert.key, did);
        return;
      }
      if (localClock) {
        pressSlot = NO_SLOT;
        return;
      }
      if (live() && slide.id[0]) {
        pressSlot = NO_SLOT;
        slideTouch(pressX, pressY);
        return;
      }
      pressSlot = slotAt(pressX, pressY);
      if (tapped[0]) {
        Tile *t = linked && pressSlot >= 0 && isButton(tileAt(pressSlot)) ? tileAt(pressSlot) : nullptr;
        if (t && !strcmp(t->id, tapped)) {
          tapped[0] = 0;
          holdFired = true;  // this touch has done its work
          pc->printf("T\t%s\td\n", t->id);
        } else sendTapped();
      }
      if (live() && pressSlot >= 0 && tileAt(pressSlot)) drawTile(pressSlot);
      if (live() && pressSlot < 0 && pressSlot != NO_SLOT) drawHeader();
      return;
    }
    int x, y;
    touchAt(p, x, y);
    drag(x, y);
    if (live() && slide.id[0]) {
      slideTouch(x, y);
      return;
    }
    if (dragging || alerting()) return;
    if (live() && volumeMode == 1 && (repeating || !holdFired) && pressSlot >= 0 && tileAt(pressSlot) && !isButton(tileAt(pressSlot))) {
      char part = volumePart(pressSlot);
      if (part != 'm' && now - pressAt > REPEAT_AFTER_MS && now - repeatedAt > REPEAT_MS) {
        repeating = holdFired = true;
        repeatedAt = now;
        sendTouch(pressSlot, part);
      }
      return;
    }
    if (live() && !holdFired && pressSlot >= 0 && !isButton(tileAt(pressSlot)) && now - pressAt > HOLD_MS) {
      holdFired = true;
      sendTouch(pressSlot, 'm');
    } else if (linked && !holdFired && pressSlot >= 0 && isButton(tileAt(pressSlot)) && tileAt(pressSlot)->hold && now - pressAt > HOLD_MS) {
      holdFired = true;
      pc->printf("T\t%s\th\n", tileAt(pressSlot)->id);
      // Let go of it on screen, to show that the hold has been felt.
      int slot = pressSlot;
      pressSlot = NO_SLOT;
      drawTile(slot);
      pressSlot = slot;
    }
    return;
  }
  if (!pressed || now - lastTouch < RELEASE_MS) return;
  pressed = false;
  if (!live()) return;
  if (slide.id[0]) {
    slideReleased();
    return;
  }
  if (pressSlot == NO_SLOT) return;
  int way = holdFired ? 0 : swiped();
  if (way) {
    pc->println(way > 0 ? "TAB" : "BACK");
    holdFired = true;   // so whatever it started on only draws itself again
  }
  if (pressSlot == NEXT_SLOT || pressSlot == BACK_SLOT) {
    if (!holdFired) pc->println(pressSlot == NEXT_SLOT ? "TAB" : "BACK");
    drawHeader();
    return;
  }
  if (isButton(tileAt(pressSlot))) {
    Tile *t = tileAt(pressSlot);
    if (!holdFired && t && t->twice) {
      strlcpy(tapped, t->id, sizeof tapped);
      tappedAt = lastTouch;
    } else if (!holdFired && t) tell(t->id, 'p');
    if (t) drawTile(pressSlot);
    return;
  }
  if (pressSlot == WHISPER_SLOT) {
    if (!holdFired) {
      whisper = !whisper;  // shown at once; the PC's next redraw confirms it
      pc->println("W");
    }
    drawHeader();
    return;
  }
  if (pressSlot == PEOPLE_SLOT) {
    if (!holdFired) page = (page + 1) % pageCount();
    drawAll();
    return;
  }
  if (!holdFired && volumeMode >= 2) openSlide(pressSlot);
  else if (!holdFired) sendTouch(pressSlot, volumePart(pressSlot));
  if (tileAt(pressSlot)) drawTile(pressSlot);
}

void setup() {
  Serial.setRxBufferSize(4096);
  Serial.begin(115200);
  tft.init();
  ledcAttach(TFT_BL, 5000, 8);  // after tft.init(), which sets the pin up as a plain output
  ledcWrite(TFT_BL, 0);         // dark until there is something to see
  prefs.begin("cyddeck");
  rotation = prefs.getInt("rotation", 1) & 3;
  invertColours = prefs.getBool("invert", true);  // some CYD panels need this, some do not
  brightness = constrain(prefs.getInt("brightness", 100), 5, 100);
  gammaMode = constrain(prefs.getInt("gamma", 0), 0, 4);
  volumeMode = constrain(prefs.getInt("volumes", 0), 0, 3);
  if (gammaMode) applyGamma();
  applyScreen();
  openPictures();
  offPlace = picCount * PIC_PLACE;
  off.begin(picFlash, offPlace);
  wifi.begin(prefs);
  touchSpi.begin(T_CLK, T_MISO, T_MOSI, T_CS);
  ts.begin(touchSpi);
  ts.setRotation(1);
  bootAnimation();
  setAwake(true);
  while (millis() - splashAt < LOGO_HOLD_MS) {
    // A PC that was already linked keeps sending; it repeats everything after the deck says hello.
    while (Serial.available()) Serial.read();
    idleSplash(millis());
    delay(2);
  }
}

void loop() {
  uint32_t now = millis();
  readLines(Serial, usbLine);
  if (wifi.loop(linked && pc == &Serial, Serial)) {
    pc = &wifi;
    wifiLine.len = 0;
    lastRx = now;
    sayHello(wifi);
  }
  if (pc == &wifi) readLines(wifi, wifiLine);
  if (wifiAsked && linked && pc == &Serial && now - wifiLooked > 250) {
    wifiLooked = now;
    String is = wifi.state();
    if (is.substring(0, is.lastIndexOf('\t')) != wifiTold) {   // the signal alone is always changing
      wifiTold = is.substring(0, is.lastIndexOf('\t'));
      Serial.println(is);
    }
  }
  static uint32_t signalAt = 0;
  if (now - signalAt > 1000 || (linked && (pc == &wifi) != (wifiArcs >= 0))) {
    signalAt = now;
    checkSignal();
  }
  off.loop(wifi.joined());
  readTouch();
  now = millis();
  if (live() && slide.id[0] && !pressed && now - slideAt > SLIDE_CLOSE_MS) closeSlide();
  if (alerting() && awake && !alert.steady && now - alertAt < ALERT_FLASH_MS + ALERT_BLINK_MS) {
    bool lit = now - alertAt < ALERT_FLASH_MS && (now - alertAt) / ALERT_BLINK_MS % 2 == 0;
    if (lit != alertLit) {
      alertLit = lit;
      drawAlert();
    }
  }
  if (iconAsked[0] && now - iconAskedAt > 1500) askIcon();
  if (picKey[0] && now - picAskedAt > 1500) {
    picAskedAt = now;
    askIcon();
  }
  // Save once the slider stops, to spare the flash memory.
  if (brightnessChanged && now - brightnessChanged > 2000) {
    brightnessChanged = 0;
    prefs.putInt("brightness", brightness);
  }
  if (linked && (int32_t)(now - lastRx) > (int32_t)(pc == &wifi ? WIFI_TIMEOUT_MS : LINK_TIMEOUT_MS)) {
    linked = wifiAsked = false;
    slide.id[0] = 0;
    wifi.drop();
    pc = &Serial;
    lastActive = lostAt = now;
    drawAll();
  }
  // Over Wi-Fi it still says hello on USB, in case it is plugged into a PC.
  if ((!linked || pc == &wifi) && now - lastHello > 1000) {
    lastHello = now;
    sayHello(Serial);
    if (!linked && pc == &wifi) sayHello(wifi);
  }
  if (!linked) {
    if (!local && off.saved.on && now - lostAt > LOCAL_AFTER_MS) startLocal();
    if (local) followLocal(now);
    if (awake && now - lastActive > SLEEP_MS && !(local && off.saved.stay)) setAwake(false);
    if (awake && !local) idleSplash(now);
  }
  delay(2);
}
