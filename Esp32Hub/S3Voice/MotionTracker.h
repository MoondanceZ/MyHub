#pragma once
#include "PanelRotation.h"

namespace desk {
// A missed sample is not a change of direction. Orientation limits gaps
// between valid samples. Only persistent failures restart the IMU.
template<class Sensor>
class MotionTracker {
  enum class State { Cold, Running, Sleeping, Retry };
  State state=State::Cold;
  Sensor& sensor;
  uint32_t lastRead=0;
  unsigned misses=0;

  void failed(uint32_t now){
    orientation.cancel();
    state=State::Retry;
    lastRead=now;
  }
public:
  Orientation orientation;
  explicit MotionTracker(Sensor& s):sensor(s){}

  void sleep(){
    orientation.cancel();
    if(state==State::Running)
      state=sensor.disableAccelerometer()?State::Sleeping:State::Cold;
  }

  bool poll(uint32_t now){
    if(state!=State::Running){
      if(state==State::Retry && now-lastRead<2000) return false;
      bool ready=state==State::Sleeping || sensor.configure();
      if(!ready || !sensor.enableAccelerometer()){
        failed(now);
        return false;
      }
      state=State::Running;
      lastRead=now;
      misses=0;
      return false;
    }
    if(now-lastRead<40) return false;
    lastRead=now;
    float x,y,z;
    if(!sensor.getDataReady() || !sensor.getAccelerometer(x,y,z) || (x==0 && y==0 && z==0)){
      if(++misses>=24){
        sensor.disableAccelerometer();
        failed(now);
      }
      return false;
    }
    misses=0;
    return orientation.sample(now,x,y,z);
  }
};
}
