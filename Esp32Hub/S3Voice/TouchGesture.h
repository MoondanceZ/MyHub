#pragma once
#include <stdint.h>

namespace desk {
enum class Surface { Locked, Offline, Notice, Panel, Voice, Assistant, Clock, Ai, System, Settings, Forecast, AssistantStart, Dictating, Hourly };
enum class Gesture { None, Left, Right, Up, Down, Dismiss, Adjust, FinishAdjust, Tap=8 };

// The active area is shared by the panel drawing, firmware and desktop preview.
struct VoiceButton {
  static constexpr int width=240, left=(480-width)/2;
  static constexpr bool inside(int x,int y,int top,int height){
    if(x<left || x>=left+width || y<top || y>=top+height) return false;
    int radius=height/2;
    int dx=x<240?left+radius-x:x-(left+width-1-radius);
    int dy=y<top+radius?top+radius-y:y-(top+height-1-radius);
    return dx<=0 || dx*dx+dy*dy<=radius*radius;
  }
};

struct StartButton : VoiceButton {
  static constexpr int height=72, radius=height/2;
  static constexpr int top(bool day){return day?365:302;}
  static constexpr bool contains(int x,int y,bool day=false){
    return inside(x,y,top(day),height);
  }
};

// All five waveforms refresh rows above 374. Keep the control outside
// those rows so that partial redraws never erase the stop button.
struct DictationButton : VoiceButton {
  static constexpr int top=374, height=66, radius=height/2;
  static constexpr bool contains(int x,int y){
    return inside(x,y,top,height);
  }
};

// CST92xx supplies coordinates during contact, but not on release. Commit a
// swipe as soon as it qualifies and wait for lift before accepting another.
class TouchGesture {
  Surface start=Surface::Locked;
  uint32_t since=0,lastContact=0,stoppedAt=0;
  bool guardRestart=false;
  int x0=0, y0=0;
  bool down=false, tap=false, onLevel=false, adjusting=false;
public:
  void cancel(){ start=Surface::Locked; onLevel=adjusting=false; }
  bool draggingLevel() const {return adjusting;}
  static bool horizontalDrag(int dx,int dy){
    int ax=dx<0?-dx:dx,ay=dy<0?-dy:dy;
    return ax>=6 && 2*ax>=3*ay;
  }
  bool touching() const { return down; }
  // A missed lift must not swallow the next swipe or synthesize a tap.
  void expire(uint32_t now){
    if(guardRestart && now-stoppedAt>=300) guardRestart=false;
    if(down && now-lastContact>=(start==Surface::Locked?160u:onLevel?2500u:500u)){
      down=tap=false;
      cancel();
    }
  }
  int x() const { return x0; }
  int y() const { return y0; }

  Gesture sample(Surface surface,uint32_t now,unsigned fingers,int x,int y,bool day=false,bool levelHit=false){
    if(fingers==0){
      bool finish=adjusting && surface==start;
      onLevel=adjusting=false;
      bool clicked=down && start==surface && tap && now-since<=450;
      down=false;
      if(finish) return Gesture::FinishAdjust;
      if(clicked && surface==Surface::Notice) return Gesture::Dismiss;
      if(clicked && surface==Surface::Voice && DictationButton::contains(x0,y0)) return Gesture::Tap;
      if(clicked && surface==Surface::AssistantStart && StartButton::contains(x0,y0,day)) return Gesture::Tap;
      if(clicked && (surface==Surface::Settings || surface==Surface::Clock || surface==Surface::Hourly ||
                     surface==Surface::Forecast || surface==Surface::Ai || surface==Surface::System)) return Gesture::Tap;
      return Gesture::None;
    }
    lastContact=now;
    if(!down){
      down=true;
      start=surface;
      since=now;
      x0=x; y0=y;
      onLevel=surface==Surface::Settings && levelHit;
      // Start is still a tap (swipes navigate). During dictation the button
      // has no competing gestures: stop on contact, even if the lift is lost.
      if(surface==Surface::Dictating && fingers==1 && DictationButton::contains(x,y)){
        stoppedAt=now;
        guardRestart=true;
        cancel(); // consume the rest of this contact on the ready screen
        return Gesture::Tap;
      }
      tap=!(surface==Surface::Voice && guardRestart && now-stoppedAt<300);
    }
    if(fingers!=1 || surface!=start || (!onLevel && now-since>1000)) cancel();
    if(start==Surface::Locked) return Gesture::None;
    int dx=x-x0, dy=y-y0;
    int ax=dx<0?-dx:dx, ay=dy<0?-dy:dy;
    if(onLevel){
      // Lock the axis once. A vertical swipe beginning on the bar still goes back.
      if(adjusting || horizontalDrag(dx,dy)){
        adjusting=true;
        tap=false;
        return Gesture::Adjust;
      }
      if(ay>16 && ay>ax)onLevel=false;
    }
    if(ax>16 || ay>16) tap=false;
    // Commit only on the dominant axis. A swipe must never also count as a tap.
    constexpr int threshold=44;
    if(ax>=threshold && ax*2>=ay*3){
      cancel();
      if(surface==Surface::Dictating || surface==Surface::Assistant || surface==Surface::AssistantStart)
        return Gesture::None;
      return dx<0 ? Gesture::Left : Gesture::Right;
    }
    if(ay>=threshold && ay*2>=ax*3){
      cancel();
      if(surface==Surface::Voice) return dy<0?Gesture::Up:Gesture::None;
      if(surface==Surface::Assistant || surface==Surface::AssistantStart ||
         surface==Surface::Forecast || surface==Surface::Hourly)
        return dy>0?Gesture::Down:Gesture::None;
      if(surface!=Surface::Settings && surface!=Surface::Ai &&
         surface!=Surface::System && surface!=Surface::Clock) return Gesture::None;
      return dy<0 ? Gesture::Up : Gesture::Down;
    }
    return Gesture::None;
  }
};
}
