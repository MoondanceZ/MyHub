#pragma once
#include <Arduino_GFX_Library.h>
#include "pin_config.h"
#include "AiPanel.h"
#include "MonitorPanel.h"
#include "PageSlide.h"
#include "PanelRotation.h"
#include "ListeningWave.h"
#ifndef __wasm__
#include <atomic>
#include "AssistantPanel.h"
#include "SlideTiming.h"
#include "SettingsPanel.h"
#include "WeatherService.h"
#include "ClockPanel.h"
#include "DayClock.h"
#endif

namespace screen {
enum Mode { Unknown, Wifi, Pc, Release, Ready, Recording, Error, Dashboard, Notice, SystemView, ClockView, HourlyView, ForecastView, SettingsView, AssistantView, ScreenOff };
inline bool clockPage(Mode mode){ return mode==ClockView || mode==HourlyView || mode==ForecastView; }
struct View {
  Mode mode;
  unsigned seconds;
  uint32_t peak;
  waves::Style style;
  uint32_t now;
  desk::Summary ai;
  desk::Metrics metrics;
  bool fresh;
  desk::Slide slide=desk::Slide::None;
  desk::SessionCard card{};
  desk::Trend trend{};
  desk::Rotation rotation=desk::Rotation::Upright;
  uint8_t brightness=106;
  voice::ListeningWave wave{};
  bool touchInput=false;
#ifndef __wasm__
  uint32_t swipeAt=0;
  deviceui::State settings{};
  deviceui::PasswordLine input{};
  desk::Battery battery{};
  bool automatic=false, independentPage=false, prompt=false, interrupted=false;
  unsigned entry=0;
#endif
};
#ifndef __wasm__
static desk::AssistantPanel assistant;
static bool automatic=false, requestVoice=false, leaveVoice=false, voicePrompt=false, interrupted=false;
static unsigned entry=0;
static uint32_t swipeAt=0;
static deviceui::Controls controls;
static desk::Battery battery;
static deviceui::Action pendingAction=deviceui::Action::None;
static bool chimeRequested=false;
static std::atomic<bool> displayAsleep{false};
#endif
static desk::Rotation rotation=desk::Rotation::Upright;
static desk::SessionBook sessions;
static desk::Slide pendingSlide=desk::Slide::None;
static desk::Display ai;
static desk::Monitor monitor;
static desk::Page page=desk::Page::Clock;
static bool forcePaint=false, connectionInfo=false;
static uint8_t weatherPage=0; // 0=Clock, 1=Hourly, 2=Forecast
#ifdef __wasm__
static waves::Style style=waves::defaultStyle;
#else
static waves::Style& style=controls.ui.wave;
#endif
static waves::Panel panel;
static QueueHandle_t updates;
static Arduino_ESP32QSPI bus(LCD_CS, LCD_SCLK, LCD_SDIO0, LCD_SDIO1, LCD_SDIO2, LCD_SDIO3);
static Arduino_CO5300 lcd(&bus, LCD_RESET, 0, LCD_WIDTH, LCD_HEIGHT, 0, 0, 0, 0);
constexpr uint16_t mint=0x3F58, red=0xF2C9, dim=0x84B4, white=0xFFFF, amber=0xFE07;
static String endpoint;

template<typename Target>
void label(Target& target,int y,const char* value,int size,uint16_t color){
  target.setTextSize(size);
  target.setTextColor(color);
  target.setCursor(240-int(strlen(value))*3*size,y);
  target.print(value);
}
void text(int y,const char* value,int size,uint16_t color=white){
  label(lcd,y,value,size,color);
}

template<typename Target>
void statusPage(Target& target,Mode mode){
  bool rec=mode==Recording;
  uint16_t color=rec || mode==Error ? red : mode==Ready ? mint : amber;
  target.fillScreen(0);
  label(target,60,"S3  /  VOICE",3,dim);
  target.fillRoundRect(222,113,36,62,18,color);
  target.drawRoundRect(211,133,58,55,25,color);
  target.fillRect(208,130,12,21,0);
  target.fillRect(260,130,12,21,0);
  target.fillRect(237,187,6,13,color);
  target.fillRect(222,199,36,4,color);
  const char* title=mode==Wifi ? "WI-FI" : mode==Pc ? "WAIT PC" :
    mode==Release ? "RELEASE" : mode==Ready ? "READY" : rec ? "REC" : "MIC ERROR";
  label(target,228,title,6,color);
  if(rec) label(target,396,"Release to stop",2,dim);
  else {
    label(target,318,mode==Wifi ? "Connecting..." : mode==Pc ? "Retrying..." :
      mode==Error ? "Check ES7210" : mode==Release ? "Let go of IO18" : "Hold IO18 to talk",3,white);
    label(target,380,endpoint.c_str(),2,dim);
  }
}
bool begin() {
  if (!lcd.begin()) return false;
  bus.writeC8D8(0x36, 0xA0);
  lcd.fillScreen(0);
  lcd.setBrightness(115);
  lcd.setTextWrap(false);
  return true;
}
#ifndef __wasm__
// The optional second page doubles as the offline status canvas.
static Arduino_Canvas spare(LCD_WIDTH,LCD_HEIGHT,nullptr);
#endif
template<typename Target>
void setupLabels(Target& target,const char* ssid,const char* key){
  target.fillScreen(0);
  label(target,62,"WI-FI SETUP",4,mint);
  label(target,133,"1  JOIN HOTSPOT",3,dim);
  label(target,172,ssid,4,white);
  label(target,226,key,4,amber);
  label(target,303,"2  OPEN IN BROWSER",3,dim);
  label(target,346,"192.168.4.1",4,white);
  label(target,406,"IO18  /  BACK",2,dim);
}
void setupPage(const char* ssid,const char* key){
#ifndef __wasm__
  if(spare.getFramebuffer()){
    setupLabels(spare,ssid,key);
    desk::sendRows(lcd,rotation,0,spare.getFramebuffer(),LCD_HEIGHT);
    return;
  }
#endif
  setupLabels(lcd,ssid,key);
}
#ifndef __wasm__
static bool offlinePage(Mode mode){ return mode==Wifi || mode==Pc; }
static bool canSlide(Mode mode){
  return clockPage(mode) || mode==Dashboard || mode==SystemView || mode==SettingsView || mode==AssistantView || mode==Ready || offlinePage(mode);
}

static bool vertical(desk::Slide direction){
  return direction==desk::Slide::Up || direction==desk::Slide::Down;
}
static bool movePages(uint16_t* from,uint16_t* to,const View& view,desk::slide::Timing& timing){
  using namespace desk::slide;
  static_assert(width==LCD_WIDTH && height==LCD_HEIGHT,"Slide must match panel size");
  static uint16_t strip[width*rows];
  const uint32_t start=millis();
  // The starting page is already visible. Aim one frame ahead.
  constexpr uint32_t lead=16;
  for(;;){
    // Drop intermediate frames on slower buses and give priority to IO18,
    // alerts and connection changes. Leave the queued update for render().
    View next;
    if(xQueuePeek(updates,&next,0)==pdTRUE){
      if(next.rotation!=view.rotation) return false;
      if(next.mode!=view.mode && (!canSlide(next.mode) || next.slide==desk::Slide::None)) return false;
      if(view.card.titles && !next.card.titles) return false;
      // Settle this page immediately when the user has already swiped again.
      if(next.mode!=view.mode || next.card.index!=view.card.index || next.trend.part!=view.trend.part ||
         next.settings.menu!=view.settings.menu) return true;
    }
    int offset=distance(millis()-start+lead);
    if(offset==width) return true;
    if(vertical(view.slide)){
      // After a quarter turn the split becomes a CO5300 column boundary.
      if(view.rotation==desk::Rotation::Right || view.rotation==desk::Rotation::Left) offset&=~1;
      auto frame=bands(from,to,view.slide,offset);
      desk::sendRows(lcd,view.rotation,0,frame.top,frame.split);
      desk::sendRows(lcd,view.rotation,frame.split,frame.bottom,height-frame.split);
    }else{
      for(int y=0;y<height;y+=rows){
        compose(strip,from+y*width,to+y*width,view.slide,offset);
        desk::sendRows(lcd,view.rotation,y,strip,rows);
      }
    }
    ++timing.frames;
    vTaskDelay(1);
  }
}
#endif

// Only this task touches the display after startup. Slow SPI writes never
// block I2S reads. A single-slot queue replaces outdated meter readings.
void render(void*) {
  Mode last=Unknown;
  waves::Style lastStyle=waves::Count;
  unsigned lastSession=0;
  desk::Hardware lastPart=desk::Hardware::Overview;
  desk::Rotation displayed=desk::Rotation::Upright;
  uint8_t brightness=0;
  View v{};
  unsigned seconds=0;
  int level=0;
  while (true) {
    // A continuously overwritten queue never blocks. Let CPU0 idle between
    // polling SPI transfers even when new voice frames are always available.
    vTaskDelay(2);
    // The clock keeps ticking while the main loop reconnects to DeskHub.
    bool received=xQueueReceive(updates, &v, pdMS_TO_TICKS(last==ClockView?160:last==ForecastView?1000:30000));
#ifndef __wasm__
    desk::slide::Timing timing{millis()};
#endif
    if(v.mode==ScreenOff){
      if(last!=ScreenOff){
        lcd.setBrightness(0);
        lcd.fillScreen(0);
#ifndef __wasm__
        bus.sendCommand(CO5300_C_DISPOFF);
        delay(10);
        bus.sendCommand(CO5300_C_SLPIN);
        delay(120);
        displayAsleep.store(true);
#endif
        brightness=0;
        last=ScreenOff;
      }
      continue;
    }
#ifndef __wasm__
    bool wakingDisplay=displayAsleep.load();
    if(wakingDisplay){
      bus.sendCommand(CO5300_C_SLPOUT);
      delay(CO5300_SLPOUT_DELAY);
      bus.writeC8D8(0x36, 0xA0);
      lcd.setBrightness(0);
      brightness=0;
      displayAsleep.store(false);
    }
    auto finishWake=[&](){
      if(!wakingDisplay) return;
      bus.sendCommand(CO5300_C_DISPON);
      brightness=v.brightness;
      lcd.setBrightness(brightness);
      wakingDisplay=false;
    };
#endif
    if(received && brightness!=v.brightness
#ifndef __wasm__
       && !wakingDisplay
#endif
    ){
      brightness=v.brightness;
      lcd.setBrightness(brightness);
    }
#ifndef __wasm__
    auto theme=v.settings.theme;
    static auto lastTheme=deviceui::Theme::Night;
    if(lastTheme!=theme){last=Unknown;lastTheme=theme;}
    static int64_t shown=-1;
    static deviceui::Menu lastMenu=deviceui::Menu::Cover;
    static bool lastVoice=false, lastAuto=false;
    if(received && displayed!=v.rotation){
      displayed=v.rotation;
      last=Unknown; // full repaint, even within the same clock second
    }
    int64_t now=clockPage(v.mode)?time(nullptr):0;
    static uint8_t shownBattery=desk::Battery::unknown;
    if(clockPage(v.mode) && last==v.mode && now==shown && shownBattery==v.battery.raw) continue;
    if(panel.available() && (clockPage(v.mode) || received) && canSlide(v.mode) &&
       (!offlinePage(v.mode) || spare.getFramebuffer())){
      auto* pixels=panel.framebuffer();
      auto* backup=spare.getFramebuffer();
      const bool sessionChange=last==Dashboard && v.mode==Dashboard && lastSession!=v.card.index;
      const bool hardwareChange=last==SystemView && v.mode==SystemView && lastPart!=v.trend.part;
      const bool menuChange=last==SettingsView && v.mode==SettingsView && lastMenu!=v.settings.menu;
      const bool weatherChange=clockPage(last) && clockPage(v.mode) && last!=v.mode;
      const bool pageChange=last!=v.mode && canSlide(last) && !(offlinePage(last) && offlinePage(v.mode));
      const bool animate=backup && v.slide!=desk::Slide::None &&
                         (vertical(v.slide)?(pageChange && (v.mode==AssistantView || last==AssistantView)) || menuChange || weatherChange || sessionChange || hardwareChange:pageChange || menuChange || weatherChange || sessionChange || hardwareChange);
      if(animate && !offlinePage(last) && !offlinePage(v.mode))
        memcpy(backup,pixels,LCD_WIDTH*LCD_HEIGHT*sizeof(uint16_t));
      if(clockPage(v.mode)){
        auto weather=rongan::snapshot();
        if(deviceui::light(theme)){
          daylightUI::DayClock face(pixels,theme);
          if(v.mode==ForecastView) face.forecast(now,weather);
          else if(v.mode==HourlyView) face.hourly(now,weather);
          else face.draw(now,weather,v.battery);
        }else{
          rongan::ClockFace face(pixels);
          if(v.mode==ForecastView) face.drawForecast(now,weather);
          else if(v.mode==HourlyView) face.drawHourly(now,weather);
          else face.draw(now,weather,v.battery);
        }
        shownBattery=v.battery.raw;
        shown=now;
      }else if(v.mode==AssistantView){
        bool same=last==AssistantView && lastVoice && lastAuto==v.automatic && !animate;
        lastVoice=!v.entry && !v.prompt && !v.interrupted;
        lastAuto=v.automatic;
        if(v.interrupted) deviceui::Face(pixels,theme).interrupted();
        else if(v.prompt) deviceui::Face(pixels,theme).standby();
        else if(v.entry) deviceui::Face(pixels,theme).launch(v.entry);
        else{
          auto rows=assistant.draw(pixels,v.peak,v.automatic,same,v.wave,theme);
          if(rows.count!=LCD_HEIGHT){
            desk::sendRows(lcd,v.rotation,rows.first,pixels+480*rows.first,rows.count);
            continue;
          }
        }
      }else if(v.mode==SettingsView){
        deviceui::Face(pixels).draw(v.settings,v.battery,v.input);
        v.input={};
        lastMenu=v.settings.menu;
      }else if(v.mode==SystemView){
        desk::MonitorFace face(pixels,theme);
        if(v.trend.part==desk::Hardware::Overview) face.draw(v.metrics,v.fresh);
        else face.hardware(v.metrics,v.fresh,v.trend);
        lastPart=v.trend.part;
      }else if(v.mode==Dashboard){
        desk::Face face(pixels,theme);
        if(v.card.index) face.detail(v.ai,v.card,sessions);
        else face.draw(v.ai,false);
        lastSession=v.card.index;
      }else if(v.mode==Ready){
        panel.draw(v.style,false,0,0,v.now,true,true,false);
        daylightUI::tintWave(pixels,480*480,theme);
        if(v.independentPage) deviceui::Face(pixels,theme).independent();
        else deviceui::Face(pixels,theme).dictationButton();
        lastStyle=v.style;
      }else{
        statusPage(spare,v.mode);
        daylightUI::tintWave(backup,480*480,theme);
      }
      auto* target=offlinePage(v.mode)?backup:pixels;
      timing.prepared=millis();
      if(animate && !movePages(offlinePage(v.mode)?pixels:backup,target,v,timing)){
        last=Unknown; // the next update must repaint the whole panel
        continue;
      }
      desk::sendRows(lcd,v.rotation,0,target,LCD_HEIGHT);
      finishWake();
#if ARDUINO_USB_CDC_ON_BOOT && ARDUINO_USB_MODE
      if(animate && !vertical(v.slide))
        timing.report(Serial,hardwareChange?"hardware":sessionChange?"session":"main",v.swipeAt,v.now,millis());
#endif
      last=v.mode;
      continue;
    }
#endif
    if(!received) continue;
    if(v.mode==Dashboard || v.mode==Notice){
      if(panel.available()){
#ifdef __wasm__
        desk::Face(panel.framebuffer()).draw(v.ai,true,&sessions);
#else
        desk::Face(panel.framebuffer(),theme).draw(v.ai,true,&sessions);
#endif
        desk::sendRows(lcd,v.rotation,0,panel.framebuffer(),480);
      }else{
        lcd.fillScreen(0);
        text(146,v.mode==Notice?"AI DONE":"DESKHUB",5,mint);
#ifndef __wasm__
        char counts[36];
        snprintf(counts,sizeof(counts),"Active %u  Unread %u",v.ai.active(),unsigned(v.ai.unread));
        text(253,counts,3);
#endif
      }
      last=v.mode;
#ifndef __wasm__
      finishWake();
#endif
      continue;
    }
    if(panel.available() && v.mode==Recording){
      const bool changed=last!=Recording || lastStyle!=v.style;
      const bool full=changed || seconds!=v.seconds;
      panel.draw(v.style,true,v.seconds,v.peak,v.now,changed,full,!v.touchInput);
#ifndef __wasm__
      daylightUI::tintWave(panel.region(),panel.rows*480,theme,panel.first);
      if(full && v.touchInput) deviceui::Face(panel.framebuffer(),theme).dictationButton(true,v.seconds);
#endif
      desk::sendRows(lcd,v.rotation,panel.first,panel.region(),panel.rows);
#ifndef __wasm__
      finishWake();
#endif
      last=v.mode;
      lastStyle=v.style;
      seconds=v.seconds;
      continue;
    }
    if (last != v.mode) {
      last=v.mode;
#ifndef __wasm__
      if(spare.getFramebuffer() && last!=Recording){
        statusPage(spare,last);
        daylightUI::tintWave(spare.getFramebuffer(),480*480,theme);
        desk::sendRows(lcd,v.rotation,0,spare.getFramebuffer(),LCD_HEIGHT);
      }else
#endif
      statusPage(lcd,last);
#ifndef __wasm__
      finishWake();
#endif
      seconds=~0u;
      level=-1;
    }
    if (last!=Recording) continue;
    if (v.seconds!=seconds) {
      seconds=v.seconds;
      char timer[20];
      snprintf(timer,sizeof(timer),"%02u:%02u",seconds/60,seconds%60);
      lcd.fillRect(110,346,260,36,0);
      text(348,timer,4);
    }
    int bars=0;
    for (uint32_t p=v.peak; p>=32; p=p*3/4) ++bars;
    if (bars>20) bars=20;
    if (bars!=level) {
      for(int i=0;i<20;++i) {
        if (level<0 || (i<bars)!=(i<level))
          lcd.fillRect(111+i*13,305,9,20,i<bars ? (i>=18 ? red : mint) : 0x2145);
      }
      level=bars;
    }
  }
}
bool launch(const String& pc) {
  endpoint=pc;
#ifndef __wasm__
  panel.attach(static_cast<uint16_t*>(ps_malloc(waves::width*waves::height*sizeof(uint16_t))));
  if(!panel.available()) Serial.println("No PSRAM framebuffer, using basic display");
  else if(spare.begin(GFX_SKIP_OUTPUT_BEGIN)) spare.setTextWrap(false);
  else Serial.println("No spare framebuffer, switching pages instantly");
#endif
  page=desk::home(panel.available());
  updates=xQueueCreate(1,sizeof(View));
  return updates && xTaskCreatePinnedToCore(render,"display",8192,nullptr,1,nullptr,0)==pdPASS;
}
void show(Mode mode,unsigned seconds=0,uint32_t peak=0,const voice::ListeningWave& wave={},bool touchInput=false) {
  static Mode last=Unknown;
  static waves::Style lastStyle=waves::Count;
  if(monitor.expire(millis()) && page==desk::Page::System) forcePaint=true;
#ifndef __wasm__
  bool independentPage=(mode==Wifi || mode==Pc) && page==desk::Page::Voice;
  if(independentPage) mode=Ready;
  const bool wasShowing=ai.showing;
  if(interrupted || (voicePrompt && (mode==Ready || mode==Wifi || mode==Pc)) ||
     ((assistant.active() || entry) && (mode==Ready || mode==Recording))) mode=AssistantView;
  else
#endif
  if(ai.tick(millis(),mode==Ready
#ifndef __wasm__
     && controls.ui.menu==deviceui::Menu::Cover
#endif
     )) mode=Notice;
#ifndef __wasm__
  else if(panel.available() && page==desk::Page::Settings && (mode==Ready || mode==Pc || mode==Wifi))
    mode=SettingsView;
  else if(panel.available() && ((mode==Ready && page==desk::Page::Clock) ||
      (!connectionInfo && (mode==Pc || mode==Wifi)))) mode=weatherPage==2?ForecastView:weatherPage==1?HourlyView:ClockView;
#endif
  else if(mode==Ready){
    weatherPage=0;
    auto visible=desk::visiblePage(page,monitor.supported,panel.available(),ai.status.online);
    if(visible==desk::Page::System) mode=SystemView;
    else if(visible==desk::Page::Ai) mode=Dashboard;
  }
  // A same-page update can replace the first queued frame before it is read.
#ifndef __wasm__
  auto options=mode==SettingsView?controls.displayOptions():controls.ui.opts;
  const int64_t utc=time(nullptr);
  if(controls.ui.clockReady!=(utc>=rongan::epochStart)){
    controls.ui.clockReady=utc>=rongan::epochStart;
    if(mode==SettingsView) forcePaint=true;
  }
  const bool scheduled=controls.ui.schedule.active(utc);
  if(mode==Notice && !wasShowing) chimeRequested=true;
  bool busy=(mode==AssistantView && !voicePrompt) || mode==Recording || mode==Release || (mode==Notice && options.wake && !scheduled) ||
            controls.ui.menu==deviceui::Menu::Joining || controls.ui.menu>=deviceui::Menu::Pair;
  if(controls.timer.update(millis(),options,busy,scheduled)) mode=ScreenOff;
  sessions.focusNotice(mode==Notice?ai.status.noticeId:0);
  // Avoid moving the app icon twice on fast replies. Keep polling touch,
  // audio and TCP, and show the anonymous layout if the title is late.
  if(mode==Notice && sessions.pendingNotice() && millis()-ai.since<140) return;
#endif
  static desk::Slide direction=desk::Slide::None;
#ifndef __wasm__
  // A tap can change the submenu without changing Mode. Do not replay
  // the last swipe on a subsequent tap or an automatic menu transition.
  static deviceui::Menu previousMenu=deviceui::Menu::Cover;
  if(mode==SettingsView && controls.ui.menu!=previousMenu){
    direction=pendingSlide;
    previousMenu=controls.ui.menu;
  }
#endif
  static unsigned previousSession=0;
  auto card=sessions.card();
  // Wait briefly for optional text without blocking capture or a notice.
  if(mode==Dashboard && pendingSlide!=desk::Slide::None && sessions.awaiting(millis())) return;
  if(mode!=last || style!=lastStyle || card.index!=previousSession || pendingSlide!=desk::Slide::None)
    direction=pendingSlide;
  previousSession=card.index;
  pendingSlide=desk::Slide::None;
  if (mode==ScreenOff && last==ScreenOff) return;
  if (!forcePaint && mode==last && mode!=Recording && lastStyle==style) return;
  forcePaint=false;
  lastStyle=style;
  last=mode;
  View v{mode,seconds,peak,style,millis(),ai.status,monitor.sample,monitor.fresh,direction,card};
  v.rotation=rotation;
  v.wave=wave;
  v.touchInput=touchInput;
#ifndef __wasm__
  v.swipeAt=swipeAt;
  v.battery=battery;
  v.settings.theme=controls.ui.theme;
  v.automatic=automatic;
  v.independentPage=independentPage;
  v.entry=entry;
  v.prompt=voicePrompt;
  v.interrupted=interrupted;
  v.brightness=uint8_t((options.brightness*255+50)/100);
  if(mode==SettingsView){
    v.settings=controls.ui;
    v.settings.opts=options;
    v.input=controls.passwordLine();
  }
#endif
  if(mode==SystemView) monitor.snapshot(v.trend);
  xQueueOverwrite(updates,&v);
}
}
