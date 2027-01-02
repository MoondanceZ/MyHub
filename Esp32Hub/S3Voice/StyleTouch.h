#pragma once
#include <TouchDrvCSTXXX.hpp>
#include "SetupPortal.h"
#include "TouchGesture.h"

namespace styleTouch {
static TouchDrvCST92xx touch;
static volatile uint32_t irqCount;
static uint32_t handled;
static bool enabled=false, dictationTap=false;
static desk::TouchGesture gesture;
static uint32_t lastRead=0;
inline bool interacting(uint32_t now){return gesture.touching() || now-lastRead<400;}

static void IRAM_ATTR notify(){ irqCount=irqCount+1; }

inline void begin(){
  touch.setPins(TP_RST,TP_INT);
  enabled=touch.begin(Wire,CST92XX_SLAVE_ADDRESS,IIC_SDA,IIC_SCL);
  if(!enabled){
    Serial.println("Touch unavailable. Select the waveform in Wi-Fi setup.");
    return;
  }
  touch.setMaxCoordinates(LCD_WIDTH,LCD_HEIGHT);
  // Match the board's 0xA0 display orientation in screen::begin().
  touch.setSwapXY(true);
  touch.setMirrorXY(true,false);
  pinMode(TP_INT,INPUT_PULLUP);
  attachInterrupt(digitalPinToInterrupt(TP_INT),notify,FALLING);
}

inline void suspendInterrupt(){
  if(enabled) detachInterrupt(digitalPinToInterrupt(TP_INT));
}
inline void resumeInterrupt(){
  if(!enabled) return;
  pinMode(TP_INT,INPUT_PULLUP);
  attachInterrupt(digitalPinToInterrupt(TP_INT),notify,FALLING);
}
inline void discardWakeTouch(){
  if(!enabled) return;
  gesture.cancel();
  int16_t x[2]{},y[2]{};
  touch.getPoint(x,y,2);
  handled=irqCount;
  lastRead=millis();
}

// Main task only. During assistant capture only the exit gesture is enabled.
inline void idle(bool ready,bool offline=false,bool dictating=false){
  uint32_t now=millis(), event=irqCount;
  auto& controls=screen::controls;
  gesture.expire(now);
  if(!controls.ui.opts.rotate || controls.timer.asleep){
    motion::sleep();
  }else if(dictating || gesture.touching() || event!=handled){
    // Pause direction changes without cycling the sensor on every touch.
    motion::orientation.cancel();
  }else if(screen::panel.available()){
    if(motion::poll(now)){
      screen::rotation=motion::orientation.current;
      screen::pendingSlide=desk::Slide::None;
      screen::forcePaint=true;
    }
  }
  if(!enabled) return;
  using desk::Surface;
  using desk::Gesture;
  if(!ready) gesture.cancel();
  auto cancelPreview=[&](){
    if(controls.levelX>=0 && !gesture.draggingLevel()){
      controls.levelX=-1;
      screen::forcePaint=true;
    }
  };
  cancelPreview();
  // Recover an unacknowledged low IRQ even when we missed the falling edge.
  if(event!=handled || (now-lastRead>=16 && digitalRead(TP_INT)==LOW)){
    handled=event;
    lastRead=now;
    const bool ai=screen::ai.status.online, graphics=screen::panel.available();
    const bool monitor=screen::monitor.supported;
    const auto visible=desk::visiblePage(screen::page,monitor,graphics,ai);
    const bool settings=visible==desk::Page::Settings;
    const bool voicePage=screen::page==desk::Page::Voice;
    const bool clock=offline?!screen::connectionInfo && !settings && !voicePage:visible==desk::Page::Clock;
    const bool waking=controls.timer.asleep;
    const auto surface=!ready || waking ? Surface::Locked :
      dictating ? Surface::Dictating :
      screen::assistant.active() || screen::entry ? Surface::Assistant :
      screen::voicePrompt ? Surface::AssistantStart : screen::ai.showing ? Surface::Notice :
      settings ? Surface::Settings :
      clock ? (screen::weatherPage==2?Surface::Forecast:screen::weatherPage==1?Surface::Hourly:Surface::Clock) : voicePage ? Surface::Voice : offline ? Surface::Offline :
      graphics && visible==desk::Page::Ai ? Surface::Ai :
      visible==desk::Page::System ? Surface::System :
      visible==desk::Page::Voice ? Surface::Voice : Surface::Panel;
    int16_t x[2]{},y[2]{};
    unsigned fingers=touch.getPoint(x,y,2);
    if(fingers) desk::logicalPoint(screen::rotation,x[0],y[0]);
    if(fingers || gesture.touching()){
      controls.timer.activity(now);
      if(waking) screen::forcePaint=true;
    }
    auto action=gesture.sample(surface,now,fingers,x[0],y[0],deviceui::light(controls.ui.theme),
                               controls.levelHit(x[0],y[0]));
    if(action==Gesture::Adjust){
      if(controls.levelX<0 || controls.levelAt(controls.levelX)!=controls.levelAt(x[0]))
        screen::forcePaint=true;
      controls.levelX=x[0]<0?0:x[0];
      return;
    }
    if(action==Gesture::FinishAdjust){
      screen::pendingAction=controls.finishLevel();
      screen::forcePaint=true;
      return;
    }
    cancelPreview();
    if(action==Gesture::None) return;
    if(surface==Surface::Dictating || (surface==Surface::Voice && action==Gesture::Tap)){
      dictationTap=action==Gesture::Tap && !offline && graphics;
      return;
    }
    if(surface==Surface::Notice){
      screen::ai.dismiss();
      screen::chimeRequested=false;
      screen::forcePaint=true;
      return;
    }
    if(surface==Surface::Assistant || surface==Surface::AssistantStart){
      if(surface==Surface::AssistantStart && action==Gesture::Tap) screen::requestVoice=true;
      if(action==Gesture::Down) screen::leaveVoice=true;
      return;
    }
    if(surface==Surface::Voice && action==Gesture::Up && (!offline || voicePage)){
      screen::page=desk::Page::Voice;
      screen::voicePrompt=true;
      screen::forcePaint=true;
      screen::pendingSlide=desk::Slide::Up;
      return;
    }
    const bool horizontal=action==Gesture::Left || action==Gesture::Right;
    if(surface==Surface::Ai && (!horizontal || screen::sessions.open())){
      auto slide=screen::sessions.navigate(screen::ai.status,action,gesture.x(),gesture.y(),deviceui::sourceEnd(controls.ui.theme));
      if(slide==desk::Slide::None) return;
      screen::pendingSlide=slide;
      screen::forcePaint=true;
    }else if(surface==Surface::System && (!horizontal || screen::monitor.part!=desk::Hardware::Overview)){
      auto& part=screen::monitor.part;
      const auto next=desk::navigateHardware(part,action,gesture.y(),controls.ui.theme);
      if(next==part) return;
      part=next;
      screen::pendingSlide=horizontal?(action==Gesture::Left?desk::Slide::Left:desk::Slide::Right):
        (part==desk::Hardware::Overview?desk::Slide::Down:desk::Slide::Up);
      screen::forcePaint=true;
    }else if(action==Gesture::Tap && settings){
      screen::pendingAction=controls.tap(gesture.x(),gesture.y());
      screen::forcePaint=true;
    }else if(settings && (action==Gesture::Up || action==Gesture::Down || (action==Gesture::Right && controls.ui.menu!=deviceui::Menu::Cover))){
      auto before=controls.ui.menu;
      bool goBack=action==Gesture::Down || action==Gesture::Right;
      screen::pendingAction=goBack?controls.back():controls.swipeUp();
      if(before!=controls.ui.menu)
        screen::pendingSlide=action==Gesture::Right?desk::Slide::Right:action==Gesture::Down?desk::Slide::Down:desk::Slide::Up;
      screen::forcePaint=true;
    }else if(surface==Surface::Hourly || surface==Surface::Forecast){
      uint8_t next=screen::weatherPage;
      desk::Slide slide=desk::Slide::None;
      if(surface==Surface::Hourly){
        if(action==Gesture::Left || action==Gesture::Tap){ next=2; slide=desk::Slide::Left; }
        else if(action==Gesture::Right){ next=0; slide=desk::Slide::Right; }
        else if(action==Gesture::Down){ next=0; slide=desk::Slide::Down; }
      }else{
        if(action==Gesture::Right){ next=1; slide=desk::Slide::Right; }
        else if(action==Gesture::Down || action==Gesture::Tap){ next=0; slide=desk::Slide::Down; }
      }
      if(next!=screen::weatherPage){
        screen::weatherPage=next;
        screen::pendingSlide=slide;
        screen::forcePaint=true;
      }
    }else if(horizontal){
      if(settings && controls.ui.menu!=deviceui::Menu::Cover) return;
      controls.open(deviceui::Menu::Cover);
      screen::weatherPage=0;
      screen::sessions.close();
      screen::monitor.part=desk::Hardware::Overview;
      screen::pendingSlide=action==Gesture::Left?desk::Slide::Left:desk::Slide::Right;
      if(offline){
        int index=settings?2:voicePage?1:0;
        index=(index+(action==Gesture::Left?1:2))%3;
        screen::connectionInfo=false;
        screen::page=index==2?desk::Page::Settings:index==1?desk::Page::Voice:desk::Page::Clock;
      }else screen::page=desk::adjacent(visible,action==Gesture::Left,monitor,graphics,ai);
      screen::forcePaint=true;
    }else if(surface==Surface::Clock){
      if(action==Gesture::Tap || action==Gesture::Up){
        screen::weatherPage=1;
        screen::pendingSlide=desk::Slide::Up;
        screen::forcePaint=true;
      }
    }
    if(screen::pendingSlide==desk::Slide::Left || screen::pendingSlide==desk::Slide::Right)
      screen::swipeAt=now;
  }
}
}
