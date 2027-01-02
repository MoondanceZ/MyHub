#pragma once
#include <stdint.h>

namespace pcLink {
// Use elapsed intervals rather than absolute deadlines across millis() rollover.
struct Retry {
  uint32_t since=0,wait=0;
  unsigned failures=0;
  bool due(uint32_t now) const {return now-since>=wait;}
  void reset(){since=wait=failures=0;}
  void failed(uint32_t now){
    since=now;
    wait=failures>=4?30000u:2000u<<failures;
    if(failures<4) ++failures;
  }
  void disconnected(uint32_t now,uint32_t connectedAt){
    if(now-connectedAt>=10000) reset();
    failed(now);
  }
};

inline bool mayDial(bool enabled,bool hasHost,bool menuBusy,
                    bool interacting,bool voice){
  return enabled && hasHost && !voice && !menuBusy && !interacting;
}
}
