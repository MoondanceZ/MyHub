#pragma once
#include <stdint.h>

namespace voice {
// Only authenticated, strictly ordered commands reach this state machine.
// A renewal cannot start (or restart) a recording. Drop busy starts outright.
struct AppMic {
  enum : uint8_t { Start=16, Renew=17, Stop=18 };
  uint32_t sequence=0, pending=0, started=0, last=0;
  bool active=false, released=false;

  void command(uint8_t op,uint32_t seq,uint32_t now){
    if(seq<=sequence || op<Start || op>Stop) return;
    sequence=seq;
    if(op==Stop){
      pending=0;
      released=true;
    }else if(op==Start && !active){
      pending=seq;
      released=false;
      started=last=now;
    }else if(op==Renew && active && !expired(now)){
      last=now;
    }
  }
  bool expired(uint32_t now) const {
    return released || now-last>=800 || now-started>=120000;
  }
  uint32_t takeStart(bool ready,uint32_t now){
    uint32_t id=pending;
    pending=0;
    if(!id || !ready || expired(now)) return 0;
    active=true;
    return id;
  }
  void stopped(){active=false; pending=0;}
};
}
