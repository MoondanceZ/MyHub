#pragma once
#include <stdint.h>
#include <stdio.h>

namespace desk::slide {
// Millisecond timestamps, from the sample that crossed the gesture threshold.
// Only report after the final LCD write, never from the touch/queue path.
struct Timing {
  uint32_t received=0, prepared=0;
  unsigned frames=0;

  template<class Port>
  void report(Port& port,const char* kind,uint32_t touch,uint32_t queued,uint32_t done) const {
    char line[112];
    if(!port || port.availableForWrite()<int(sizeof(line))) return;
    int n=snprintf(line,sizeof(line),
      "Slide %s submit=%lu queue=%lu draw=%lu lcd=%lu frames=%u\n",kind,
      (unsigned long)(queued-touch),(unsigned long)(received-queued),
      (unsigned long)(prepared-received),(unsigned long)(done-prepared),frames+1);
    if(n>0 && n<int(sizeof(line))) port.write(reinterpret_cast<const uint8_t*>(line),n);
  }
};
}
