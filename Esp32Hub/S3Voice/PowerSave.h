#pragma once
#include <stdint.h>

namespace power {
enum class Mode : uint8_t { Active, OnlineSleep, DeepSleep };

// OnlineSleep keeps Wi-Fi (modem sleep) and DeskHub online while powering down
// the panel and idle sensors. DeepSleep is entered during a scheduled blackout
// window once DeskHub is offline and shuts down Wi-Fi plus enters ESP32-S3
// light sleep until input or the scheduled wake time.
struct Policy {
  Mode mode=Mode::Active;
  bool update(bool asleep,bool scheduled,bool busy,bool displayOff,bool keepOnline=false){
    Mode next=Mode::Active;
    if(asleep && !busy){
      if(displayOff) next=(scheduled && !keepOnline)?Mode::DeepSleep:Mode::OnlineSleep;
      else next=mode; // Wait until the display task finishes DISPOFF + SLPIN.
    }
    if(next==mode) return false;
    mode=next;
    return true;
  }
  bool sleeping() const {return mode!=Mode::Active;}
  bool deep() const {return mode==Mode::DeepSleep;}
  uint32_t loopDelayMs(bool assistantActive) const {
    return mode==Mode::OnlineSleep?35u:assistantActive?1u:3u;
  }
  uint32_t batteryIntervalMs() const {return mode==Mode::Active?5000u:60000u;}
  uint32_t powerKeyIntervalMs() const {return mode==Mode::Active?50u:120u;}
};
}
