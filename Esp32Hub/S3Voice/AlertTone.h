#pragma once
#include <stdint.h>
#include <math.h>

namespace chime {
// 10 ms stereo blocks at 16 kHz. Start with silence for the codec and PA.
constexpr unsigned frames=160, buffers=6, drainMs=(buffers+2)*10;
// RMS envelope from the actual PCM, before the volume slider attenuates it.
struct SpeechMeter {
  uint32_t level=0;
  void update(uint64_t energy,size_t samples){
    auto rms=samples?uint32_t(sqrtf(float(energy)/samples)):0;
    auto target=rms>4800?3000:rms*5/8;
    level=target>level?target:(level*4+target)/5;
  }
};
struct AlertTone {
  unsigned block=0, volume=0;
  static constexpr unsigned intro=6, note=19, gap=3, count=intro+2*note+gap;
  bool next(int16_t* stereo){
    if(block>=count) return false;
    int t=int(block++)-int(intro);
    bool second=t>=int(note+gap);
    if(second) t-=note+gap;
    for(unsigned i=0;i<frames;i++){
      int16_t sample=0;
      if(t>=0 && t<int(note)){
        unsigned n=unsigned(t)*frames+i;
        float gain=n<128?n/128.f:(frames*note-1-n)/float(frames*note-129);
        sample=int16_t(sinf(n*(second?988.f:659.f)*(6.2831853f/16000.f))*gain*volume*145);
      }
      stereo[2*i]=stereo[2*i+1]=sample;
    }
    return true;
  }
};
}
