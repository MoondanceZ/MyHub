#include "Screen.h"
#include "VoiceProtocol.h"

namespace screen {
static View frame{};
View currentView() { return frame; }
}

static voice::Key key;
static bool recording;
static uint32_t started, lastPaint;
static screen::Mode previous;

extern "C" uint32_t* buffer() { return pixels; }
static uint16_t panelBuffer[waves::width*waves::height];
// The original firmware preview and the selected style share the RGBA
// output, but keep separate rendering state and independent peak histories.
extern "C" void paintWave(uint32_t style,bool recording,uint32_t elapsed,
                          uint32_t peak,uint32_t now,bool reset){
  static waves::Panel preview;
  preview.attach(panelBuffer);
  preview.draw(waves::valid(style),recording,elapsed,peak,now,reset,true);
  screen::lcd.draw16bitRGBBitmap(0,0,panelBuffer,waves::width,waves::height);
}

// Wi-Fi, receiver and ES7210 readiness are controlled by the preview switches.
// Only IO18 goes through the firmware's real debouncer and release interlock.
extern "C" int step(uint32_t now, bool down, bool wifi, bool pc, bool mic,
                    uint32_t peak, bool setup, bool reset) {
  using namespace screen;
  if (reset || setup || !wifi || !pc || !mic) {
    key=voice::Key{};
    recording=false;
  }
  if (setup) {
    if (previous!=Unknown) setupPage("S3Voice-DEMO","DEMO12345678");
    previous=Unknown;
    return Unknown;
  }
  Mode mode = !wifi ? Wifi : !mic ? Error : !pc ? Pc : Ready;
  if (mode==Ready) {
    auto edge=key.poll(down,now);
    if (edge==voice::Key::Press) {
      recording=true;
      started=now;
    }
    if (edge==voice::Key::Release) recording=false;
    if (recording) mode=Recording;
    else if (!key.ready() && (down || previous==Release)) mode=Release;
  }
  if (mode!=previous || reset || (recording && now-lastPaint>=80)) {
    frame={mode,(now-started)/1000,peak,waves::defaultStyle,now};
    endpoint=String{DEMO_ENDPOINT};
    pending=true;
    render(nullptr);
    previous=mode;
    lastPaint=now;
  }
  return mode;
}
