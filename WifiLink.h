// The deck's link to the PC over Wi-Fi. It carries the same lines as USB, encrypted. companion/Wifi.cs is the other end.
//
// The network's name and password and a random 32-byte key come over USB only (WIFI SET), so holding the cable is what
// pairs a deck with a PC. All three are kept in the deck's flash, unencrypted, and are never sent back.
//
//   Finding it     the PC broadcasts "HOBODECK?" to UDP port 47800 and the deck answers HOBODECK <id>
//   Connecting     the PC opens TCP port 47800
//   deck -> PC     "HDW1" and 16 random bytes
//   PC -> deck     16 random bytes, and a proof that it has the key
//   deck -> PC     its own proof
//   then both ways frames of <length of the text, 2 bytes, low first> <IV, 16> <AES-256-CBC text> <the first 16 bytes of an HMAC>
//
// A proof, and each of the four keys used after it, is HMAC-SHA256(key, "HoboDeck 1 <what for>" + deck's bytes + PC's bytes).
// The HMAC of a frame covers its number (8 bytes, low first, from 0 each way), length, IV and text, so frames cannot be changed,
// repeated or left out.
#pragma once
#include <Preferences.h>
#include <WiFi.h>
#include <WiFiUdp.h>
#include <esp_random.h>
#include <mbedtls/aes.h>
#include <mbedtls/base64.h>
#include <mbedtls/md.h>

class WifiLink : public Stream {
 public:
  static const uint16_t PORT = 47800;
  static const size_t MOST = 2048;         // bytes of text in one frame, before padding

  bool on = false;                         // it has a network to join
  bool joined() { return on && WiFi.status() == WL_CONNECTED; }
  const char *network() { return ssid; }
  bool connected() { return peer.connected(); }

  void begin(Preferences &p) {
    prefs = &p;
    snprintf(id, sizeof id, "%012llx", ESP.getEfuseMac());
    WiFi.persistent(false);
    WiFi.onEvent([this](arduino_event_id_t, arduino_event_info_t info) { reason = info.wifi_sta_disconnected.reason; }, ARDUINO_EVENT_WIFI_STA_DISCONNECTED);
    if (p.getBytesLength("wkey") != sizeof key || p.getString("wssid", "").length() == 0) return;
    p.getBytes("wkey", key, sizeof key);
    p.getString("wssid", ssid, sizeof ssid);
    p.getString("wpass", pass, sizeof pass);
    on = true;
    join();
  }

  // WIFI SET, with its three parts in base64. False if they make no sense, and then nothing has changed.
  bool set(const char *net, const char *password, const char *secret) {
    char s[33] = "", w[65] = "";
    uint8_t k[33];
    size_t ns = 0, nw = 0, nk = 0;
    if (mbedtls_base64_decode((uint8_t *)s, 32, &ns, (const uint8_t *)net, strlen(net)) || !ns) return false;
    if (strlen(password) && mbedtls_base64_decode((uint8_t *)w, 64, &nw, (const uint8_t *)password, strlen(password))) return false;
    if (mbedtls_base64_decode(k, sizeof k, &nk, (const uint8_t *)secret, strlen(secret)) || nk != sizeof key) return false;
    drop();
    strcpy(ssid, s);
    strcpy(pass, w);
    memcpy(key, k, sizeof key);
    prefs->putString("wssid", ssid);
    prefs->putString("wpass", pass);
    prefs->putBytes("wkey", key, sizeof key);
    on = true;
    reason = 0;
    join();
    return true;
  }

  void forget() {
    drop();
    on = false;
    prefs->remove("wssid");
    prefs->remove("wpass");
    prefs->remove("wkey");
    memset(key, 0, sizeof key);
    ssid[0] = pass[0] = 0;
    stopListening();
    WiFi.disconnect(true);
    WiFi.mode(WIFI_OFF);
  }

  void scan() {
    WiFi.mode(WIFI_STA);
    if (!joined()) WiFi.disconnect();      // it cannot look round while it is trying to join
    WiFi.scanNetworks(true);
    scanning = true;
  }

  // One line for the PC: WIFI <off, joining, on, missing, password or failed> <address> <signal, dBm>
  String state() {
    if (!on) return "WIFI\toff\t\t0";
    if (joined()) return "WIFI\ton\t" + WiFi.localIP().toString() + "\t" + String(WiFi.RSSI());
    const char *is = "joining";
    switch (reason) {
      case 0: case WIFI_REASON_ASSOC_LEAVE: break;
      case WIFI_REASON_NO_AP_FOUND: is = "missing"; break;
      case WIFI_REASON_AUTH_EXPIRE: case WIFI_REASON_4WAY_HANDSHAKE_TIMEOUT: case WIFI_REASON_AUTH_FAIL:
      case WIFI_REASON_HANDSHAKE_TIMEOUT: case WIFI_REASON_MIC_FAILURE: is = "password"; break;
      default: is = "failed";
    }
    return String("WIFI\t") + is + "\t\t0";
  }

  // Call often. Returns true when a PC has just connected and proved itself. busy: a PC is linked over USB, which comes first.
  bool loop(bool busy, Print &usb) {
    if (scanning) {
      int n = WiFi.scanComplete();
      if (n != WIFI_SCAN_RUNNING) {
        for (int i = 0; i < min(n, 24); i++) {
          char b[48];
          size_t len = 0;
          String s = WiFi.SSID(i);
          if (!s.length() || mbedtls_base64_encode((uint8_t *)b, sizeof b, &len, (const uint8_t *)s.c_str(), s.length())) continue;
          usb.printf("NET\t%s\t%d\t%d\n", b, (int)WiFi.RSSI(i), WiFi.encryptionType(i) == WIFI_AUTH_OPEN ? 0 : 1);
        }
        usb.println("NETS");
        WiFi.scanDelete();
        scanning = false;
        if (!on) WiFi.mode(WIFI_OFF);
        else if (!joined()) join();
      }
    }
    if (!on) return false;
    if (!joined()) {
      stopListening();
      if (!scanning && millis() - joinedAt > 15000) join();
      return false;
    }
    joinedAt = millis();
    if (!listening) {
      reason = 0;
      server.begin();
      server.setNoDelay(true);
      udp.begin(PORT);
      listening = true;
    }
    if (udp.parsePacket() > 0) {
      char ask[16] = "";
      int n = udp.read(ask, sizeof ask - 1);
      ask[max(n, 0)] = 0;
      udp.clear();
      if (!busy && !strcmp(ask, "HOBODECK?")) {
        udp.beginPacket(udp.remoteIP(), udp.remotePort());
        udp.printf("HOBODECK\t%s", id);
        udp.endPacket();
      }
    }
    if (busy) {
      if (peer) peer.stop();
      if (coming) coming.stop();
    }
    if (!coming) {
      WiFiClient c = server.accept();
      if (c && busy) c.stop();
      else if (c) greet(c);
    }
    return coming && prove();
  }

  void drop() {
    peer.stop();
    textAt = textLen = 0;
  }

  // The bytes of the lines, once unlocked.
  int available() override {
    if (textAt == textLen) receive();
    return textLen - textAt;
  }
  int read() override { return available() ? frame[18 + textAt++] : -1; }
  int peek() override { return available() ? frame[18 + textAt] : -1; }
  size_t write(uint8_t b) override { return write(&b, 1); }
  size_t write(const uint8_t *data, size_t size) override {
    static uint8_t out[2 + 16 + SEND + 16 + 32];
    for (size_t at = 0; at < size;) {
      if (!peer.connected()) return at;
      size_t n = min(size - at, SEND), len = (n / 16 + 1) * 16;
      out[0] = len;
      out[1] = len >> 8;
      esp_fill_random(out + 2, 16);
      memcpy(out + 18, data + at, n);
      memset(out + 18 + n, len - n, len - n);
      uint8_t iv[16];
      memcpy(iv, out + 2, 16);
      mbedtls_aes_crypt_cbc(&outAes, MBEDTLS_AES_ENCRYPT, len, iv, out + 18, out + 18);
      seal(outMac, outCount++, out, 18 + len, out + 18 + len);   // only its first half is sent
      if (peer.write(out, 18 + len + 16) != 18 + len + 16) { drop(); return at; }
      at += n;
    }
    return size;
  }

 private:
  static const size_t SEND = 1024;
  Preferences *prefs;
  char id[13], ssid[33] = "", pass[65] = "";
  uint8_t key[32];
  volatile uint8_t reason = 0;             // why joining last failed
  bool scanning = false, listening = false;
  uint32_t joinedAt = 0;                   // or when it last tried
  WiFiServer server{PORT, 2};
  WiFiUDP udp;
  WiFiClient peer, coming;                 // the PC, and somebody who has yet to prove that they are one
  uint32_t comingAt;
  uint8_t deckBytes[16], answer[48];
  size_t answered;
  uint8_t outMac[32], inMac[32];
  mbedtls_aes_context outAes, inAes;
  bool keyed = false;
  uint64_t outCount, inCount;
  uint8_t frame[2 + 16 + MOST + 16 + 16];  // the one coming in, whose text is then read from here
  size_t got = 0, textAt = 0, textLen = 0;

  void join() {
    joinedAt = millis();
    WiFi.mode(WIFI_STA);
    char name[24];
    snprintf(name, sizeof name, "hobodeck-%s", id + 8);
    WiFi.setHostname(name);
    WiFi.setSleep(false);                  // or a tap can take a third of a second
    WiFi.disconnect(false, false, 1000);   // and wait for it, so that the old network does not pass for the new one
    WiFi.begin(ssid, pass[0] ? pass : nullptr);
  }

  void stopListening() {
    if (!listening) return;
    listening = false;
    peer.stop();
    coming.stop();
    server.end();
    udp.stop();
  }

  static void hmac(const uint8_t *with, const uint8_t *data, size_t size, uint8_t *out) {
    mbedtls_md_hmac(mbedtls_md_info_from_type(MBEDTLS_MD_SHA256), with, 32, data, size, out);
  }

  void derive(const char *what, uint8_t *out) {
    uint8_t b[64];
    size_t n = snprintf((char *)b, 32, "HoboDeck 1 %s", what);
    memcpy(b + n, deckBytes, 16);
    memcpy(b + n + 16, answer, 16);
    hmac(key, b, n + 32, out);
  }

  static void seal(const uint8_t *with, uint64_t number, const uint8_t *data, size_t size, uint8_t *out) {
    mbedtls_md_context_t c;
    mbedtls_md_init(&c);
    mbedtls_md_setup(&c, mbedtls_md_info_from_type(MBEDTLS_MD_SHA256), 1);
    mbedtls_md_hmac_starts(&c, with, 32);
    mbedtls_md_hmac_update(&c, (const uint8_t *)&number, 8);
    mbedtls_md_hmac_update(&c, data, size);
    mbedtls_md_hmac_finish(&c, out);
    mbedtls_md_free(&c);
  }

  // Takes the same time wherever they differ.
  static bool same(const uint8_t *a, const uint8_t *b, size_t n) {
    uint8_t d = 0;
    while (n--) d |= *a++ ^ *b++;
    return !d;
  }

  void greet(WiFiClient &c) {
    coming = c;
    coming.setNoDelay(true);
    comingAt = millis();
    answered = 0;
    uint8_t hello[20] = {'H', 'D', 'W', '1'};
    esp_fill_random(deckBytes, 16);
    memcpy(hello + 4, deckBytes, 16);
    coming.write(hello, sizeof hello);
  }

  bool prove() {
    while (answered < sizeof answer && coming.available()) {
      int n = coming.read(answer + answered, sizeof answer - answered);
      if (n <= 0) break;
      answered += n;
    }
    if (answered < sizeof answer) {
      if (!coming.connected() || millis() - comingAt > 3000) coming.stop();
      return false;
    }
    uint8_t proof[32];
    derive("pc proof", proof);
    if (!same(proof, answer + 16, 32)) {
      coming.stop();
      return false;
    }
    // Only now does it take the place of a PC that was already here, which has most likely restarted.
    drop();
    derive("deck proof", proof);
    coming.write(proof, sizeof proof);
    peer = coming;
    coming = WiFiClient();
    uint8_t k[32];
    if (keyed) {
      mbedtls_aes_free(&outAes);
      mbedtls_aes_free(&inAes);
    }
    keyed = true;
    mbedtls_aes_init(&outAes);
    mbedtls_aes_init(&inAes);
    derive("deck text", k);
    mbedtls_aes_setkey_enc(&outAes, k, 256);
    derive("pc text", k);
    mbedtls_aes_setkey_dec(&inAes, k, 256);
    derive("deck seal", outMac);
    derive("pc seal", inMac);
    outCount = inCount = 0;
    got = 0;
    return true;
  }

  // Reads what has come of the next frame, and unlocks it once it is whole.
  void receive() {
    if (!peer) return;
    while (true) {
      size_t len = got < 2 ? 0 : frame[0] | frame[1] << 8, need = got < 2 ? 2 : 18 + len + 16;
      if (got >= 2 && (len < 16 || len > MOST + 16 || len % 16)) { drop(); return; }
      if (got < need) {
        int n = peer.available() ? peer.read(frame + got, need - got) : 0;
        if (n <= 0) return;
        got += n;
        continue;
      }
      uint8_t mac[32], iv[16];
      seal(inMac, inCount++, frame, 18 + len, mac);
      if (!same(mac, frame + 18 + len, 16)) { drop(); return; }
      memcpy(iv, frame + 2, 16);
      mbedtls_aes_crypt_cbc(&inAes, MBEDTLS_AES_DECRYPT, len, iv, frame + 18, frame + 18);
      uint8_t pad = frame[18 + len - 1];
      if (pad < 1 || pad > 16) { drop(); return; }
      got = 0;
      textAt = 0;
      textLen = len - pad;
      if (textLen) return;
    }
  }
};
