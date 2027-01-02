#include "AiPanel.h"
#include "MonitorPanel.h"
#include "ClockPanel.h"
#include "DayClock.h"
#include "SettingsPanel.h"
#include "WeatherJson.h"
#include "PageSlide.h"
#include "TouchGesture.h"

// Share the device hit tests and time-entry state without exposing C++ layout.
extern "C" __declspec(dllexport) int ControlSize(){return sizeof(deviceui::Controls);}
extern "C" __declspec(dllexport) int ControlTap(uint8_t* buffer,int length,uint8_t* values,
    int start,int x,int y,int connected,int clock,int gesture,int theme){
  using namespace deviceui;
  if(length!=ControlSize()) return -1;
  Controls c;
  if(!start) memcpy(&c,buffer,sizeof(c));
  PublicSettings model;
  memcpy(model.data,values,12);
  if(!model.valid()) return -1;
  model.restore(c.ui);
  c.ui.theme=themeFrom(theme);
  c.ui.clockReady=clock!=0;
  c.ui.pc=c.ui.wifi=connected!=0;
  if(start){
    c.open(start==9?Menu::Cover:start==11?Menu::Schedule:Menu::Main);
    c.ui.draft=c.ui.schedule;
  }
  int result=0;
  if(desk::Gesture(gesture)==desk::Gesture::Down || desk::Gesture(gesture)==desk::Gesture::Right) c.back();
  else if(desk::Gesture(gesture)==desk::Gesture::Up) c.swipeUp();
  else if(x>=0){
    auto action=c.tap(x,y);
    if(c.ui.menu==Menu::Assistant){c.open(Menu::More);result=2;}
    else if(c.ui.menu==Menu::Desktop || c.ui.menu==Menu::Host || c.ui.menu==Menu::Networks){
      c.open(Menu::Main); // Network settings are device-only.
    }else if(action==Action::SaveTheme) result=3+int(c.requestedTheme);
    else if(action!=Action::None && action!=Action::Preview){
      if(action==Action::SaveSchedule){c.ui.schedule=c.ui.draft;c.open(Menu::Timeout);}
      auto next=PublicSettings::from(c.ui);
      memcpy(values,next.data,12);
      result=1;
    }
  }
  memcpy(buffer,&c,sizeof(c));
  int view=c.ui.menu==Menu::Cover?9:c.ui.menu>=Menu::Schedule?11:10;
  return view*10+result;
}

// Preview the same track geometry as the firmware without changing the menu or sending a write.
extern "C" __declspec(dllexport) int ControlDrag(const uint8_t* buffer,int length,uint8_t* values,
    int startX,int startY,int x,int y,int captured){
  if(length!=ControlSize())return 0;
  deviceui::Controls c;
  memcpy(&c,buffer,sizeof(c));
  if(!c.levelHit(startX,startY) || (!captured && !desk::TouchGesture::horizontalDrag(x-startX,y-startY)))return 0;
  values[c.ui.menu==deviceui::Menu::Light?0:1]=uint8_t(c.levelAt(x));
  return 1;
}

extern "C" __declspec(dllexport) int Touch(int page,int x,int y,int endX,int endY,unsigned elapsed,int theme){
  using namespace desk;
  Surface s=page<0?Surface::Notice:page==6?Surface::Clock:page==16?Surface::Hourly:page==7?Surface::Forecast:
    page==3?Surface::Ai:page==8?Surface::Voice:page==13?Surface::AssistantStart:
    page==14?Surface::Assistant:page==15?Surface::Dictating:page>=9?Surface::Settings:Surface::System;
  TouchGesture g;
  Gesture press=g.sample(s,0,1,x,y);
  if(press!=Gesture::None) return int(press);
  Gesture move=g.sample(s,elapsed,1,endX,endY);
  return int(move==Gesture::None?g.sample(s,elapsed,0,endX,endY,deviceui::light(deviceui::themeFrom(theme))):move);
}

static desk::Hardware hardware(int view){
  using H=desk::Hardware;
  switch(view){
    case 0:return H::Cpu;
    case 2:return H::Memory;
    case 1:return H::Gpu;
    case 5:return H::Network;
    case 4:return H::Overview;
    default:return H::Count;
  }
}
extern "C" __declspec(dllexport) int HardwareView(int view,int gesture,int y,int theme){
  auto part=desk::navigateHardware(hardware(view),desk::Gesture(gesture),y,deviceui::themeFrom(theme));
  if(part==desk::Hardware::Overview) return 4;
  return part==desk::Hardware::Network?5:desk::metricIndex(part);
}

// A session key holds the source filter and the stable session number.
// Rebuild from the current directory so reordering never changes the target.
extern "C" __declspec(dllexport) uint32_t PickSession(uint32_t key,const uint8_t* summary,
    int size,const uint8_t* directory,int length,int gesture,int x,int y,int theme){
  if(!summary || !directory || size!=31 || length<6) return 0;
  desk::SessionBook book;
  desk::PanelReceiver rx;
  if(!rx.feed(summary,size) || !rx.ai.changed || !rx.feed(directory,length,&book) || !book.changed) return 0;
  book.restore(key);
  if(gesture && (!key || book.open())) book.navigate(rx.ai.take(),desk::Gesture(gesture),x,y,deviceui::sourceEnd(deviceui::themeFrom(theme)));
  return book.key();
}

extern "C" __declspec(dllexport) void Transition(const uint16_t* before,const uint16_t* after,
    uint16_t* output,int direction,unsigned elapsed){
  using namespace desk;
  int offset=slide::distance(elapsed);
  if(direction<=2){
    for(int i=0;i<480*480;i+=slide::rows*480)
      slide::compose(output+i,before+i,after+i,Slide(direction),offset);
  }else{
    bool up=direction==int(Slide::Up);
    int split=up?480-offset:offset;
    memcpy(output,(up?before:after)+(480-split)*480,split*480*2);
    memcpy(output+split*480,up?after:before,(480-split)*480*2);
  }
}

extern "C" __declspec(dllexport) const char* ForecastUrl(){ return rongan::forecastUrl; }
extern "C" __declspec(dllexport) int WeatherSize(){ return sizeof(rongan::Weather); }

// The managed side caches this opaque snapshot, never a pointer into the DLL.
extern "C" __declspec(dllexport) int UpdateWeather(const char* json, uint32_t now,
    uint8_t* snapshot, int size){
  if(!snapshot || size!=WeatherSize()) return 0;
  rongan::Weather weather;
  memcpy(&weather,snapshot,size);
  weather.failed=!json || !rongan::parse(json,now,weather);
  memcpy(snapshot,&weather,size);
  return !weather.failed;
}

extern "C" __declspec(dllexport) int UpdateWeatherCity(const char* json, const char* cityDisplay, uint32_t now,
    uint8_t* snapshot, int size){
  if(!snapshot || size!=WeatherSize()) return 0;
  rongan::Weather weather;
  memcpy(&weather,snapshot,size);
  weather.failed=!json || !rongan::parse(json,now,weather,cityDisplay);
  memcpy(snapshot,&weather,size);
  return !weather.failed;
}

// Reuse the device's packet decoder, 60 s aggregation, fonts, icons and
// RGB565 drawing code. The caller owns the framebuffer and input arrays.
extern "C" __declspec(dllexport) int DrawPanel(int view, const uint8_t* frames,
    int length,const uint32_t* times,uint16_t* pixels,int selectedTheme){
  const auto theme=deviceui::themeFrom(selectedTheme);
  if(!frames || !pixels || length<1) return 0;
  if(view==6 || view==7 || view==16){
    if(!times || length!=WeatherSize()+(view==6?1:0)) return 0;
    rongan::Weather weather;
    memcpy(&weather,frames,sizeof(weather));
    if(deviceui::light(theme)){
      daylightUI::DayClock face(pixels,theme);
      if(view==6) face.draw(times[0],weather,{frames[WeatherSize()]});
      else if(view==16) face.hourly(times[0],weather);
      else face.forecast(times[0],weather);
      return 1;
    }
    rongan::ClockFace face(pixels);
    if(view==6) face.draw(times[0],weather,{frames[WeatherSize()]});
    else if(view==16) face.drawHourly(times[0],weather);
    else face.drawForecast(times[0],weather);
    return 1;
  }
  if(view==13){deviceui::Face(pixels,theme).standby();return 1;}
  if(view==8 || view==14 || view==15){
    // Repeat a few syllables and a pause. The preview never opens a microphone.
    constexpr unsigned samples[]={45,60,220,560,1400,810,350,120,90,450,1700,950,
      270,85,65,350,1100,3200,1550,700,270,80,480,930,240,60,50,60,55,40,50,60,55,45,50,55};
    constexpr unsigned count=sizeof(samples)/sizeof(samples[0]);
    unsigned tick=times?times[0]%count:0;
    if(view!=14){
      waves::Panel panel;
      panel.attach(pixels);
      bool recording=view==15;
      unsigned elapsed=times?times[0]:0;
      panel.draw(waves::valid(frames[0]),recording,0,samples[tick],elapsed*50,true,true,false);
      daylightUI::tintWave(pixels,480*480,theme);
      deviceui::Face(pixels,theme).dictationButton(recording,elapsed/20);
      return 1;
    }
    memset(pixels,0,480*480*2);
    desk::drawRim(pixels);
    voice::ListeningWave wave;
    for(unsigned i=1;i<=count;i++) wave.push(float(samples[(tick+i)%count]),65);
    deviceui::Face(pixels,theme).listening(wave);
    return 1;
  }
  if(view>=9 && view<=11){
    if(length==ControlSize()+(view==9?1:0)){
      deviceui::Controls c;
      memcpy(&c,frames,sizeof(c));
      desk::Battery battery;
      if(view==9) battery.raw=frames[ControlSize()];
      deviceui::Face(pixels).draw(c.ui,battery);
      return 1;
    }
    deviceui::State state;
    state.theme=theme;
    state.wifi=state.pc=frames[0]!=0;
    state.clockReady=true;
    if(view==10) state.menu=deviceui::Menu::Main;
    if(view==11) state.menu=deviceui::Menu::Schedule;
    deviceui::Face(pixels).draw(state);
    return 1;
  }
  desk::PanelReceiver rx;
  if(view==12){
    if(!times || !times[0] || length<37) return 0;
    desk::SessionBook book;
    int size=31+5+(frames[34]<<8)+frames[35];
    if(size>length || !rx.feed(frames,size,&book) || !rx.ai.changed) return 0;
    book.restore(times[0]);
    if(!book.open()) return 0;
    if(length>size && !rx.feed(frames+size,length-size,&book)) return 0;
    desk::Face(pixels,theme).detail(rx.ai.take(),book.card(),book);
    return 1;
  }
  if(view==-1 && length>33 && (frames[5]==4 || frames[5]==5)){
    desk::SessionBook book;
    if(!rx.feed(frames,33,&book) || !rx.ai.changed) return 0;
    auto notice=rx.ai.take();
    if(length<39 || frames[33]!=5) return 0;
    int end=33+5+(frames[36]<<8)+frames[37];
    if(end>=length || !rx.feed(frames+33,end-33,&book)) return 0;
    book.focusNotice(notice.noticeId);
    if(!rx.feed(frames+end,length-end,&book)) return 0;
    desk::Face(pixels,theme).draw(notice,true,&book);
    return 1;
  }
  if(view==3 || view==-1){
    if(!rx.feed(frames,length) || !rx.ai.changed) return 0;
    desk::Face(pixels,theme).draw(rx.ai.take(),view==-1);
    return 1;
  }
  if(!times || length%34 || length>34*256) return 0;
  desk::Monitor m;
  for(int j=0;j<length;j+=34){
    rx.changed=false;
    if(!rx.feed(frames+j,34) || !rx.changed) return 0;
    m.update(rx.metrics,times[j/34]);
  }
  m.part=hardware(view);
  if(m.part==desk::Hardware::Count) return 0;
  desk::Trend trend;
  m.snapshot(trend);
  desk::MonitorFace(pixels,theme).hardware(m.sample,true,trend);
  return 1;
}
