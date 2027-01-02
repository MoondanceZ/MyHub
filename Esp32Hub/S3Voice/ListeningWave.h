#pragma once
#include <stdint.h>

namespace voice {
// Newest first. One sample every 50 ms, copied into the display queue.
struct ListeningWave {
  uint8_t level[11]{};
  void push(float rms,float noise){
    // Subtract the room noise before compressing loud syllables. No gain is
    // applied to the audio sent to the recognizer.
    float signal=rms-1.35f*noise-20;
    int target=signal>0 ? int(290*signal/(signal+160)) : 0;
    if(target>255) target=255;
    for(int i=10;i>0;--i) level[i]=level[i-1];
    // Fast onset, then decay over several display frames.
    level[0]=uint8_t(target>=level[1]?target:(target+level[1]*2)/3);
  }
};
}
