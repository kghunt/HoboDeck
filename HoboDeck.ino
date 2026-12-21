// HoboDeck: Discord volume deck for the ESP32-2432S028R "Cheap Yellow Display".
//
// The PC companion owns all state; this sketch only draws it and reports touches.
// Tab-separated lines over USB serial at 115200:
//   PC -> deck   BEGIN <title> <message> <whisper 0/1> | U <id> <name> <vol> <mute> <speaking>
//                G <name> <vol> <mute>   | END | SPK <id> <0/1> | PING | SHOT
//                CFG <rotation 0-3> <invert 0/1> <brightness %>   (remembered by the deck)
//   deck -> PC   CYDDECK <firmware version> (until a PC answers) | PONG | T <id> <+/-/m>
//                W (the Whisper button was tapped: turn everyone down, or back up)
//
// Needs TFT_eSPI configured for the CYD (User_Setup.h: pins 12-15, DC 2, BL 21, USE_HSPI_PORT).

#include <Preferences.h>
#include <SPI.h>
#include <TFT_eSPI.h>
#include <XPT2046_Touchscreen.h>

// Raise together with Firmware.Version in companion/Flasher.cs.
static const int FIRMWARE_VERSION = 5;

static const int T_IRQ = 36, T_MOSI = 32, T_MISO = 39, T_CLK = 25, T_CS = 33;
// Raw touch readings at the screen edges (rotation 1).
static const int TX_MIN = 200, TX_MAX = 3700, TY_MIN = 240, TY_MAX = 3800;

static const int HEADER_H = 24;
static const int USERS_PER_PAGE = 5, GAME_SLOT = 5, MAX_USERS = 50;
static const int PAGER_W = 110, WHISPER_W = 78, WHISPER_SLOT = -2;  // header controls; slot -1 is the pager
static const uint32_t HOLD_MS = 600, RELEASE_MS = 40, LINK_TIMEOUT_MS = 5000, SLEEP_MS = 60000;

#define RGB(r, g, b) (uint16_t)((((r) & 0xF8) << 8) | (((g) & 0xFC) << 3) | ((b) >> 3))
static const uint16_t C_BG = RGB(18, 19, 24), C_TILE = RGB(43, 45, 56), C_PRESS = RGB(75, 78, 96);
static const uint16_t C_USER = RGB(88, 101, 242), C_GAME = RGB(240, 150, 40), C_LIVE = RGB(35, 200, 95);
static const uint16_t C_MUTE = RGB(225, 60, 65), C_DIM = RGB(150, 153, 165), C_TRACK = RGB(25, 26, 33);

struct Tile {
  char id[24];
  char name[32];
  int vol;        // percent; -1 = nothing to control
  bool muted;
  bool speaking;
};

// Landscape is 3 columns of 2 tiles, portrait 2 columns of 3; applyScreen() sets these.
int screenW, screenH, cols, rows, cellW, cellH, tileW, tileH;
int rotation = 1;
bool invertColours = true;
int brightness = 100;           // percent
uint32_t brightnessChanged = 0;  // when it last moved; 0 = already saved

Preferences prefs;
TFT_eSPI tft;
TFT_eSprite spr(&tft);
SPIClass touchSpi(VSPI);
XPT2046_Touchscreen ts(T_CS, T_IRQ);

Tile users[MAX_USERS], incoming[MAX_USERS], game, incomingGame;
int userCount = 0, incomingCount = 0, page = 0;
char title[48] = "", message[80] = "", incomingTitle[48], incomingMessage[80];
bool linked = false, awake = true, whisper = false, incomingWhisper = false;
uint32_t lastRx = 0, lastHello = 0, lastActive = 0;

char line[256];
size_t lineLen = 0;

bool pressed = false, holdFired = false;
int pressSlot = -1, pressX = 0, pressY = 0;
uint32_t pressAt = 0, lastTouch = 0;

int pageCount() { return userCount == 0 ? 1 : (userCount + USERS_PER_PAGE - 1) / USERS_PER_PAGE; }

Tile *tileAt(int slot) {
  if (slot == GAME_SLOT) return game.id[0] ? &game : nullptr;
  int i = page * USERS_PER_PAGE + slot;
  return (slot >= 0 && i < userCount) ? &users[i] : nullptr;
}

bool paged() { return linked && pageCount() > 1; }
bool showWhisper() { return linked && (userCount > 0 || whisper); }
int whisperX() { return screenW - WHISPER_W - (paged() ? PAGER_W : 4); }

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

void setAwake(bool on) {
  awake = on;
  // Squared, because eyes notice changes far more at the dim end.
  ledcWrite(TFT_BL, on ? max(3, 255 * brightness * brightness / 10000) : 0);
}

// Shorten text with ".." until it fits; works on whichever surface will draw it.
String fit(TFT_eSPI &g, const char *text, int width, int font) {
  String s(text);
  if (g.textWidth(s, font) <= width) return s;
  while (s.length() > 1 && g.textWidth(s + "..", font) > width) s.remove(s.length() - 1);
  return s + "..";
}

void drawHeader() {
  tft.fillRect(0, 0, screenW, HEADER_H, C_BG);
  tft.setTextColor(TFT_WHITE, C_BG);
  tft.setTextDatum(ML_DATUM);
  int titleW = (showWhisper() ? whisperX() : screenW - (paged() ? PAGER_W : 0)) - 14;
  tft.drawString(fit(tft, linked ? title : "HoboDeck", titleW, 2), 6, HEADER_H / 2, 2);
  if (showWhisper()) {
    // Lit while everyone is turned down, so it is obvious how to get them back.
    int x = whisperX();
    bool down = pressed && pressSlot == WHISPER_SLOT;
    uint16_t fill = whisper ? C_GAME : (down ? C_PRESS : C_TILE);
    tft.fillRoundRect(x, 2, WHISPER_W, HEADER_H - 4, 6, fill);
    tft.drawRoundRect(x, 2, WHISPER_W, HEADER_H - 4, 6, whisper ? C_GAME : C_DIM);
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(whisper ? C_BG : TFT_WHITE, fill);
    tft.drawString(whisper ? "Whispering" : "Whisper", x + WHISPER_W / 2, HEADER_H / 2, 2);
    tft.setTextColor(TFT_WHITE, C_BG);
  }
  if (paged()) {
    char buf[24];
    snprintf(buf, sizeof buf, "<   %d/%d   >", page + 1, pageCount());
    tft.setTextDatum(MR_DATUM);
    tft.drawString(buf, screenW - 6, HEADER_H / 2, 2);
  }
}

void drawTile(int slot) {
  int x = tileX(slot), y = tileY(slot);
  Tile *t = tileAt(slot);
  if (!t) {
    tft.fillRect(x, y, tileW, tileH, C_BG);
    return;
  }
  bool down = pressed && pressSlot == slot;
  uint16_t bg = down ? C_PRESS : C_TILE;
  uint16_t accent = t->muted ? C_MUTE : (slot == GAME_SLOT ? C_GAME : C_USER);
  const int cx = tileW / 2;
  const int plusY = tileH * 14 / 106, nameY = tileH * 34 / 106, volY = tileH * 57 / 106;
  const int barY = tileH * 75 / 106, minusY = tileH * 93 / 106;

  spr.fillSprite(C_BG);
  spr.fillRoundRect(0, 0, tileW, tileH, 8, bg);
  uint16_t border = t->speaking ? C_LIVE : accent;
  spr.drawRoundRect(0, 0, tileW, tileH, 8, border);
  if (t->speaking) {
    spr.drawRoundRect(1, 1, tileW - 2, tileH - 2, 7, border);
    spr.drawRoundRect(2, 2, tileW - 4, tileH - 4, 6, border);
  }

  spr.setTextDatum(MC_DATUM);
  spr.setTextColor(TFT_WHITE, bg);
  spr.drawString(fit(spr, t->name, tileW - 12, 2), cx, nameY, 2);

  if (t->vol < 0) {
    spr.setTextColor(C_DIM, bg);
    spr.drawString("no audio", cx, volY, 2);
  } else {
    spr.fillRect(cx - 7, plusY - 1, 15, 3, C_DIM);   // plus
    spr.fillRect(cx - 1, plusY - 7, 3, 15, C_DIM);
    spr.fillRect(cx - 7, minusY - 1, 15, 3, C_DIM);   // minus
    char buf[12];
    snprintf(buf, sizeof buf, "%d%%", t->vol);
    spr.setTextColor(t->muted ? C_MUTE : TFT_WHITE, bg);
    spr.drawString(t->muted ? "MUTE" : buf, cx, volY, 4);
    int full = slot == GAME_SLOT ? 100 : 200, barW = tileW - 20;
    spr.fillRect(10, barY, barW, 6, C_TRACK);
    spr.fillRect(10, barY, barW * constrain(t->vol, 0, full) / full, 6, accent);
    if (slot != GAME_SLOT) spr.drawFastVLine(10 + barW / 2, barY - 2, 10, C_DIM);  // 100% mark
  }
  spr.pushSprite(x, y);
}

void drawAll() {
  drawHeader();
  if (!linked || userCount == 0) {
    tft.fillRect(0, HEADER_H, screenW, screenH - HEADER_H, C_BG);
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(C_DIM, C_BG);
    tft.drawString(fit(tft, linked ? message : "Waiting for the PC app", screenW - 8, 2), screenW / 2, HEADER_H + cellH / 2, 2);
    if (linked) drawTile(GAME_SLOT);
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
// Sends the panel's own memory back as hex, so the display can be checked from the PC.
void screenshot() {
  static uint16_t row[320];
  Serial.printf("SHOT %d %d\n", screenW, screenH);
  for (int y = 0; y < screenH; y++) {
    tft.readRect(0, y, screenW, 1, row);
    for (int x = 0; x < screenW; x++) Serial.printf("%04x", row[x]);
    Serial.println();
  }
  Serial.println("SHOTEND");
  lastRx = millis();
}

void copyText(char *dst, size_t size, const char *src) { strlcpy(dst, src ? src : "", size); }

void handleLine(char *s) {
  char *f[7] = {};
  int n = 0;
  for (char *p = s; p && n < 7;) f[n++] = strsep(&p, "\t");
  const char *cmd = f[0];
  lastRx = millis();

  if (!strcmp(cmd, "PING")) {
    Serial.println("PONG");
  } else if (!strcmp(cmd, "BEGIN")) {
    incomingCount = 0;
    incomingGame = Tile();
    copyText(incomingTitle, sizeof incomingTitle, f[1]);
    copyText(incomingMessage, sizeof incomingMessage, f[2]);
    incomingWhisper = n >= 4 && f[3][0] == '1';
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
  } else if (!strcmp(cmd, "END")) {
    memcpy(users, incoming, sizeof(Tile) * incomingCount);
    userCount = incomingCount;
    game = incomingGame;
    strcpy(title, incomingTitle);
    strcpy(message, incomingMessage);
    whisper = incomingWhisper;
    page = min(page, pageCount() - 1);
    linked = true;
    if (!awake) setAwake(true);
    drawAll();
  } else if (!strcmp(cmd, "SPK") && n >= 3) {
    for (int i = 0; i < userCount; i++) {
      if (strcmp(users[i].id, f[1])) continue;
      users[i].speaking = f[2][0] == '1';
      if (linked && i / USERS_PER_PAGE == page) drawTile(i % USERS_PER_PAGE);
    }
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
    if (r == rotation && inv == invertColours) return;
    rotation = r;
    invertColours = inv;
    prefs.putInt("rotation", r);
    prefs.putBool("invert", inv);
    applyScreen();
    drawAll();
  }
}

void readSerial() {
  while (Serial.available()) {
    char c = Serial.read();
    if (c == '\n') {
      line[lineLen] = 0;
      if (lineLen) handleLine(line);
      lineLen = 0;
    } else if (c != '\r' && lineLen < sizeof line - 1) {
      line[lineLen++] = c;
    }
  }
}

void sendTouch(int slot, char action) {
  Tile *t = tileAt(slot);
  if (t && t->vol >= 0) Serial.printf("T\t%s\t%c\n", t->id, action);
}

void readTouch() {
  uint32_t now = millis();
  if (ts.touched()) {
    TS_Point p = ts.getPoint();
    lastTouch = now;
    if (!pressed) {
      pressed = true;
      pressAt = now;
      // Touch is always read as rotation 1, then turned to match the screen.
      int lx = constrain(map(p.x, TX_MIN, TX_MAX, 0, 320), 0, 319);
      int ly = constrain(map(p.y, TY_MIN, TY_MAX, 0, 240), 0, 239);
      switch (rotation) {
        case 0: pressX = 239 - ly; pressY = lx; break;
        case 1: pressX = lx; pressY = ly; break;
        case 2: pressX = ly; pressY = 319 - lx; break;
        default: pressX = 319 - lx; pressY = 239 - ly; break;
      }
      holdFired = !awake;  // the touch that wakes the screen does nothing else
      lastActive = now;
      if (!awake) setAwake(true);
      bool onWhisper = showWhisper() && pressY < HEADER_H + 8 && pressX >= whisperX() - 6 && pressX < whisperX() + WHISPER_W + 6;
      bool onPager = !onWhisper && pressY < HEADER_H + 8 && pageCount() > 1;
      pressSlot = onWhisper ? WHISPER_SLOT : onPager ? -1
                : constrain((pressY - HEADER_H) / cellH, 0, rows - 1) * cols + min(pressX / cellW, cols - 1);
      if (linked && pressSlot >= 0 && tileAt(pressSlot)) drawTile(pressSlot);
      if (pressSlot == WHISPER_SLOT) drawHeader();
    } else if (linked && !holdFired && pressSlot >= 0 && now - pressAt > HOLD_MS) {
      holdFired = true;
      sendTouch(pressSlot, 'm');
    }
    return;
  }
  if (!pressed || now - lastTouch < RELEASE_MS) return;
  pressed = false;
  if (!linked) return;
  if (pressSlot == WHISPER_SLOT) {
    if (!holdFired) {
      whisper = !whisper;  // shown at once; the PC's next redraw confirms it
      Serial.println("W");
    }
    drawHeader();
    return;
  }
  if (!holdFired) {
    if (pressSlot < 0) {
      int n = pageCount();
      page = (page + (pressX < screenW - 58 ? n - 1 : 1)) % n;
      drawAll();
    } else {
      int mid = tileY(pressSlot) + tileH / 2;
      sendTouch(pressSlot, pressY < mid ? '+' : '-');
    }
  }
  if (pressSlot >= 0 && tileAt(pressSlot)) drawTile(pressSlot);
}

void setup() {
  Serial.setRxBufferSize(4096);
  Serial.begin(115200);
  tft.init();
  prefs.begin("cyddeck");
  rotation = prefs.getInt("rotation", 1) & 3;
  invertColours = prefs.getBool("invert", true);  // some CYD panels need this, some do not
  brightness = constrain(prefs.getInt("brightness", 100), 5, 100);
  applyScreen();
  ledcAttach(TFT_BL, 5000, 8);  // after tft.init(), which sets the pin up as a plain output
  setAwake(true);
  touchSpi.begin(T_CLK, T_MISO, T_MOSI, T_CS);
  ts.begin(touchSpi);
  ts.setRotation(1);
  drawAll();
}

void loop() {
  uint32_t now = millis();
  readSerial();
  readTouch();
  now = millis();
  // Save once the slider stops, to spare the flash memory.
  if (brightnessChanged && now - brightnessChanged > 2000) {
    brightnessChanged = 0;
    prefs.putInt("brightness", brightness);
  }
  if (linked && now - lastRx > LINK_TIMEOUT_MS) {
    linked = false;
    lastActive = now;
    drawAll();
  }
  if (!linked) {
    if (now - lastHello > 1000) {
      lastHello = now;
      Serial.printf("CYDDECK\t%d\n", FIRMWARE_VERSION);
    }
    if (awake && now - lastActive > SLEEP_MS) setAwake(false);
  }
  delay(2);
}
