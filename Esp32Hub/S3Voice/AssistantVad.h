#pragma once
#include "VoiceProtocol.h"
#include "ListeningWave.h"
#include <math.h>

namespace voice {
// 10 ms blocks. Keep the lead-in on the board until sustained speech.
// Only complete turns use the assistant route. No audio during playback.
class AssistantVad {
  static constexpr unsigned count=rate/100, lead=32;
  int16_t ring[lead][count]{};
  unsigned frames=0, activity=0, quiet=0, sent=0;
  float noise=65, low=32768, high=0;
  float windowRms=0;
  ListeningWave wave;
public:
  const ListeningWave& waveform() const {return wave;}
  void reset(){
    frames=activity=quiet=sent=0;
    noise=65;low=32768;high=0;
    windowRms=0;wave={};
    memset(ring,0,sizeof(ring));
  }
  enum Result { Listening, Finished, Failed };
  template<class Output> Result push(Output& stream,const int16_t* stereo,uint32_t& peak){
    auto* block=ring[frames%lead];
    int sum=0;
    int64_t power=0;
    for(unsigned i=0;i<count;i++){
      int v=(int(stereo[2*i])+stereo[2*i+1])/2;
      block[i]=int16_t(v);
      sum+=v;power+=v*v;
      unsigned amplitude=v<0?-v:v;
      if(amplitude>peak) peak=amplitude;
    }
    float mean=float(sum)/count;
    float rms=sqrtf(fmaxf(0,float(power)/count-mean*mean));
    ++frames;
    windowRms=fmaxf(windowRms,rms);
    if(frames%5==0){
      wave.push(windowRms,noise);
      windowRms=0;
    }
    if(!sent){
      if(frames<=12){
        low=fminf(low,rms);high=fmaxf(high,rms);
        if(frames==12 && high<=low*1.4f) noise=high;
      }
      if(rms>=fmaxf(180,noise*2.8f)) ++activity;
      else{
        activity=activity>2?activity-2:0;
        noise+=(rms-noise)*.03f;
      }
      if(activity<12) return Listening;
      if(!stream.start()) return Failed;
      sent=frames<lead?frames:lead;
      for(unsigned i=frames-sent;i<frames;i++)
        if(!stream.mono(ring[i%lead],count,peak)) return Failed;
    }else{
      if(!stream.mono(block,count,peak)) return Failed;
      ++sent;
    }
    quiet=rms<fmaxf(120,noise*1.7f)?quiet+1:0;
    if(quiet<(noise<120?46u:64u) && sent<1500) return Listening;
    return stream.stop()?Finished:Failed;
  }
};
}
