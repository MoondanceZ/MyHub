#include <Arduino.h>
#include <memory>
#include <lwip/sockets.h>
#include <lwip/tcp.h>
#include <esp_sleep.h>
#include <esp_wifi.h>
#include <driver/gpio.h>
#include "Microphone.h"
#include "SetupPortal.h"
#include "StyleTouch.h"
#include "DeviceSettings.h"
#include "AssistantPairing.h"
#include "BoardKeys.h"
#include "AssistantVad.h"
#include "DirectVoice.h"
#include "PcLink.h"
#include "PowerSave.h"
#include "Version.h"

std::unique_ptr<voice::AssistantVad> vad;
bool ensureVad(){
  if(!vad) vad.reset(new(std::nothrow) voice::AssistantVad);
  return bool(vad);
}
bool listening=false;
uint32_t voiceSince=0;

constexpr int talkPin = 18;  // Key3, active low. Not BOOT or PWR.
Settings config;
int pc=-1;
Microphone mic;
voice::Key key;
voice::Dictation dictation;
desk::PanelReceiver receiver;
deviceui::SettingsSync settingsLink;
power::Policy powerPolicy;
bool batteryPending=true;
uint8_t reportedTheme=255;
bool weatherCapPending=true;
bool online=false;
uint32_t started, meterTime, peak, wifiRetry;

struct Transport {
  size_t writeSome(const uint8_t* data, size_t bytes) {
    uint32_t since=millis();
    do {
      int n=send(pc,data,bytes,MSG_DONTWAIT);
      if (n>0) return size_t(n);
      if (n==0 || (errno!=EAGAIN && errno!=EWOULDBLOCK && errno!=EINTR)) return 0;
      delay(1);
    } while (millis()-since < (dictation.recording?300u:100u));
    return 0;
  }
} transport;
voice::Stream<Transport> stream(transport);

void closePeer(){
  pcLink::pause();
  pcLink::retire(pc);
  pc=-1;
}

bool subscribe(){
  return stream.subscribeMonitor();
}

void stopListening(){
  if(listening){mic.stop();listening=false;}
  if(vad){vad->reset();vad.reset();}
  peak=0;
  screen::automatic=false;
  screen::entry=0;
  screen::leaveVoice=screen::requestVoice=false;
}

void disconnectPc() {
  paired::clearMic();
  if(dictation.interrupt(millis())){
    screen::interrupted=true;
    styleTouch::gesture.cancel();
    Serial.printf("Dictation interrupted after %lu ms, Wi-Fi %d, errno %d\n",
      (unsigned long)(millis()-started),int(WiFi.status()),errno);
  }
  if(!direct::active()){
    stopListening();
    chime::stop();
    screen::assistant.reset();
    screen::assistant.changed=false;
    mic.stop();
  }
  screen::forcePaint=true;
  stream.abort();
  closePeer();
  online=false;
  paired::cancel();
  receiver.reset();
  settingsLink={};
  batteryPending=true;
  reportedTheme=255;
  weatherCapPending=true;
  screen::controls.ui.profileDirty=true;
  screen::sessions.reset();
  screen::monitor={};
  screen::ai={};
  key=voice::Key{};
  pcLink::retry.disconnected(millis(),pcLink::connectedAt);
  screen::show(WiFi.status()==WL_CONNECTED ? screen::Pc : screen::Wifi);
}

void micError() {
  mic.stop();
  // Never commit a truncated assistant question on microphone failure.
  disconnectPc();
  screen::show(screen::Error);
  Serial.println("ES7210 / I2S failure, retrying");
  pcLink::retry.wait=3000;
}

void setup() {
  pinMode(talkPin,INPUT_PULLUP);
  pinMode(PA,OUTPUT);
  digitalWrite(PA,LOW);
  Serial.begin(115200);
#if ARDUINO_USB_CDC_ON_BOOT && ARDUINO_USB_MODE
  // A connected USB host may stop reading. Drop diagnostics instead of
  // waiting for the HWCDC TX ring (including during audio and reconnects).
  Serial.setTxTimeoutMs(0);
#endif
  Serial.printf("S3Voice %s reset reason %d\n",S3VOICE_VERSION,int(esp_reset_reason()));
  WiFi.persistent(false);
  if (!screen::begin()) {
    Serial.println("AMOLED init failed; microphone disabled");
    while(true) delay(1000);
  }
  // Touch, microphone and orientation share the main task's I2C bus.
  Wire.begin(IIC_SDA,IIC_SCL);
  bool configured=portal::load(config);
  uint32_t boot=millis();
  while (digitalRead(talkPin)==LOW && millis()-boot<2000) delay(10);
  if (portal::consumeRequest() || digitalRead(talkPin)==LOW) portal::run(config);
  if (!screen::launch(String(config.host)+":"+String(config.port))) {
    Serial.println("Display task unavailable");
    while(true) delay(1000);
  }
  if(screen::panel.available())
    screen::assistant.onDemand(ps_malloc);
  styleTouch::begin();
  boardKeys::begin();
  WiFi.mode(WIFI_STA);
  WiFi.setAutoReconnect(true);
  screen::controls.timer.activity(millis());
  screen::controls.ui.gain=config.gain;
  direct::initialize(screen::controls.ui);
  screen::controls.address(config.host,config.port);
  if(configured) deviceSettings::connect(config);
  else{
    if(!styleTouch::enabled || !screen::panel.available()){
      if(portal::request()) ESP.restart();
    }
    screen::page=desk::Page::Settings;
    screen::controls.open(deviceui::Menu::Networks);
    screen::pendingAction=deviceui::Action::Scan;
  }
  WiFi.setSleep(false);
  rongan::start();
  pcLink::begin();
  screen::show(screen::Wifi);
  wifiRetry=millis()+15000;
}

void leaveVoice(){
  screen::voicePrompt=false;
  stopListening();
  screen::forcePaint=true;
  styleTouch::gesture.cancel();
  if(direct::active()){
    direct::current->cancel();
    chime::stop();
    screen::assistant.reset();
    screen::assistant.changed=false;
    key=voice::Key{};
    direct::collect();
    return;
  }
}

void requestVoice(){
  screen::requestVoice=false;
  if(!screen::assistant.available() || screen::assistant.active() || screen::entry || stream.active() ||
     paired::waiting || screen::controls.ui.menu!=deviceui::Menu::Cover ||
     digitalRead(talkPin)==LOW || (online && !key.ready())) return;
  screen::controls.timer.activity(millis());
  screen::weatherPage=0;
  screen::sessions.close();
  screen::monitor.part=desk::Hardware::Overview;
  screen::ai.dismiss();
  screen::chimeRequested=false;
  chime::stop();
  styleTouch::gesture.cancel();
  if(screen::page==desk::Page::Voice && !screen::voicePrompt) screen::pendingSlide=desk::Slide::Up;
  screen::voicePrompt=false;
  screen::page=desk::Page::Voice;
  screen::forcePaint=true;
  screen::connectionInfo=false;
  voiceSince=millis();
  // Standalone-only AI voice assistant: always run directly via synced CloudHub site or custom 3-stage APIs.
  if(!online) closePeer();
  screen::entry=direct::begin();
  if(!screen::entry){
    if(!online && !mic.init(es7210_gain_value_t(config.gain))){
      direct::current->cancel();
      screen::entry=10;
    }else{
      screen::automatic=true;
      screen::assistant.reset();
      screen::assistant.changed=false;
      if(!screen::assistant.display("正在听")){
        screen::automatic=false;
        direct::current->cancel();
        screen::entry=9;
      }
    }
  }
  screen::show(screen::Ready);
  return;
}

// Type 9 carries encrypted configuration chunks or authenticated mic controls.
bool profileFrame(const uint8_t* data,size_t len){
  return len && data[0]==13 ? paired::profilePacket(data,len,stream) : paired::micCommand(data,len);
}

bool handlePanelKeys(){
  const uint32_t now=millis();
  const bool power=boardKeys::power.poll(boardKeys::pmu,now,powerPolicy.powerKeyIntervalMs());
  // Retain the request until a network trial has finished using its form.
  const bool home=!deviceSettings::trial &&
                  boardKeys::homeRequested.exchange(false);
  bool launch=boardKeys::launchRequested.exchange(false);
  if(!power && !home){
    if(launch) requestVoice();
    return launch;
  }
  if(screen::assistant.active() || screen::entry || screen::voicePrompt) leaveVoice();
  styleTouch::gesture.cancel();
  screen::pendingSlide=desk::Slide::None;
  screen::forcePaint=true;
  auto& controls=screen::controls;
  if(home){
    controls.timer.activity(now);
    controls.open(deviceui::Menu::Cover);
    screen::pendingAction=deviceui::Action::None;
    screen::weatherPage=0;
    screen::connectionInfo=false;
    screen::sessions.close();
    screen::monitor.part=desk::Hardware::Overview;
    screen::ai.dismiss();
    screen::chimeRequested=false;
    chime::stop();
    screen::page=desk::home(screen::panel.available());
  }else controls.timer.toggle(now);
  return true;
}

// Both playback routes drive the same partial-row waveform at about 20 fps.
int playVoice(const uint8_t* pcm,size_t bytes,bool final){
  int result=chime::speech(pcm,bytes,screen::controls.ui.opts.volume,final);
  if(result || millis()-meterTime>=50){
    meterTime=millis();
    screen::forcePaint=true;
    screen::show(screen::Ready,0,result?0:chime::meter.level);
  }
  return result;
}

void directTick(){
  using direct::Phase;
  auto& s=*direct::current;
  auto& panel=screen::assistant;
  auto now=millis();
  // Apply any device control commands returned by CloudHub (set_volume / set_brightness)
  int nextVol=s.pendingVolume.exchange(-1);
  int nextBri=s.pendingBrightness.exchange(-1);
  if(nextVol>=0 || nextBri>=0){
    auto opts=screen::controls.ui.opts;
    if(nextVol>=0) opts.volume=uint8_t(nextVol);
    if(nextBri>=0) opts.brightness=uint8_t(nextBri);
    if(portal::saveOptions(opts)){
      screen::controls.ui.opts=opts;
      screen::forcePaint=true;
      screen::show(screen::Ready);
    }
  }
  static Phase shown=Phase::Listen;
  bool busy=s.busy.load();
  auto phase=s.phase.load();
  if(busy && phase>=Phase::Play) return; // Worker is publishing the final status.
  size_t bytes=s.available.load();
  if(busy && bytes>=6400) phase=Phase::Play;
  auto& turn=s.history.turns[s.turn];
  auto paint=[&](const char* status,const char* q=nullptr,const char* a=nullptr){
    panel.display(status,q,a);
    screen::forcePaint=true;
  };
  if((!WiFi.isConnected() && phase!=Phase::Play) || now-voiceSince>=100000){
    leaveVoice();
    if(!WiFi.isConnected()) screen::entry=7;
    voiceSince=now;
    screen::show(screen::Ready);
    return;
  }
  size_t count=s.answerReady.load();
  if(phase!=shown || (count!=s.painted && (!busy || now-s.lastPaint>=120))){
    char caption[512];
    size_t n=count<sizeof(caption)?count:sizeof(caption)-1;
    while(n && n<count && (uint8_t(turn.answer[n])&0xc0)==0x80) --n;
    memcpy(caption,turn.answer,n);
    caption[n]=0;
    s.painted=count;
    s.lastPaint=now;
    if(phase>=Phase::AsrError && chime::speaking) chime::stop();
    shown=phase;
    switch(phase){
      case Phase::Listen: paint("正在听");break;
      case Phase::Recognize: paint("正在识别");break;
      case Phase::Think: paint("正在生成",turn.question,caption);break;
      case Phase::Synthesize: paint("正在合成",turn.question,caption);break;
      case Phase::Play: paint(s.muted?"静音":"正在播放",turn.question,caption);break;
      case Phase::ChatError: paint("对话失败",turn.question);break;
      case Phase::TtsError: paint(s.available?"语音中断":"语音合成失败",turn.question,caption);break;
      case Phase::AsrError: paint("未能识别，请重试");break;
      default: paint("资源不足");break;
    }
    voiceSince=now;
  }
  if(phase==Phase::Listen){
    if(!listening){
      if(!ensureVad() || !mic.start()){leaveVoice();screen::entry=10;voiceSince=now;return;}
      listening=true;
      peak=0;meterTime=now;
    }
    if(!mic.read()){
      leaveVoice();screen::entry=10;voiceSince=now;return;
    }
    auto result=vad->push(s,mic.stereo,peak);
    if(result!=voice::AssistantVad::Listening){
      mic.stop();listening=false;vad->reset();
      if(result==voice::AssistantVad::Finished) s.submit(screen::controls.ui.opts.volume==0);
      else s.phase=Phase::ResourceError;
    }
    if(now-meterTime>=50){
      screen::forcePaint=true;
      screen::show(screen::Ready,0,peak,vad->waveform());
      peak=0;meterTime=now;
      return;
    }
  }else if(phase==Phase::Play){
    if(!s.muted && !s.playing){s.mark("play");s.playing=true;}
    auto ack=s.muted?1:playVoice(s.audio,bytes,!busy);
    if(ack && busy){leaveVoice();return;}
    if(ack) s.phase=ack==1?s.afterPlay:Phase::TtsError;
    else if(chime::offset>s.played.load()){
      s.played=chime::offset;
      voiceSince=now;
    }
  }else if(!busy && phase>=Phase::AsrError && now-voiceSince>=3000){
    if(phase==Phase::AsrError || phase==Phase::TtsError){
      // A failed recognition must not clear the previous exchange. A failed
      // synthesis still leaves a readable answer and a usable conversation.
      s.phase=Phase::Listen;
      return;
    }
    leaveVoice();
    return;
  }else delay(5);
  screen::show(screen::Ready);
}

// Diagnostic counters only. Never log credentials, captions, or audio.
void checkResponsiveness(){
  static bool wasActive=false;
  static uint32_t previous=0,lastReport=0,worst=0;
  uint32_t now=millis();
  if(previous && now-previous>worst) worst=now-previous;
  previous=now;
  bool active=screen::assistant.active() || direct::current || vad;
  if((!active && wasActive) || (now-lastReport>=30000 && worst>=100)){
    Serial.printf("Loop max gap %lu ms, voice %s, heap %u, PSRAM %u, largest %u\n",
      (unsigned long)worst,active?"busy":"idle",ESP.getFreeHeap(),ESP.getFreePsram(),ESP.getMaxAllocPsram());
    lastReport=now;worst=0;
  }
  wasActive=active;
}

// Two-stage display-off power management:
// 1. OnlineSleep (normal manual/timeout blank): Wi-Fi modem sleep, 80 MHz CPU,
//    panel SLPIN, idle sensors/codecs off, weather paused. Keeps DeskHub & AI alerts live.
// 2. DeepSleep (scheduled sleep window): Wi-Fi off + ESP32-S3 light sleep with
//    GPIO0/GPIO11/GPIO18 wakeup and a 500 ms check for PWR key and window end.
void applyPowerSave(){
  const bool busy=stream.active() || listening || chime::playingTone() || chime::speaking ||
                  screen::chimeRequested || direct::active() || screen::assistant.active() ||
                  screen::entry || paired::waiting || deviceSettings::trial ||
                  digitalRead(talkPin)==LOW || digitalRead(boardKeys::bootPin)==LOW ||
                  styleTouch::gesture.touching();
  const auto& timer=screen::controls.timer;
  const auto prev=powerPolicy.mode;
  if(!powerPolicy.update(timer.asleep,timer.scheduled,busy,screen::displayAsleep.load(),online)) return;
  const auto next=powerPolicy.mode;
  if(next==power::Mode::Active){
    setCpuFrequencyMhz(240);
    boardKeys::setBootTimer(true);
    if(prev==power::Mode::DeepSleep){
      WiFi.mode(WIFI_STA);
      WiFi.setAutoReconnect(true);
      WiFi.setSleep(WIFI_PS_NONE);
      deviceSettings::connect(config);
      wifiRetry=millis()+15000;
      pcLink::retry.reset();
    }else{
      WiFi.setSleep(WIFI_PS_NONE);
    }
    rongan::setPaused(false);
    if(online) mic.wake(es7210_gain_value_t(config.gain));
    screen::forcePaint=true;
    Serial.println("Power: active 240MHz");
  }else if(next==power::Mode::OnlineSleep){
    motion::sleep();
    mic.sleep();
    rongan::setPaused(true);
    WiFi.setSleep(WIFI_PS_MIN_MODEM);
    setCpuFrequencyMhz(80);
    Serial.println("Power: online sleep 80MHz");
  }else{
    motion::sleep();
    mic.sleep();
    rongan::setPaused(true);
    if(online) disconnectPc();
    else pcLink::pause();
    boardKeys::setBootTimer(false);
    WiFi.disconnect(true,false);
    WiFi.mode(WIFI_OFF);
    setCpuFrequencyMhz(80);
    Serial.println("Power: deep sleep (scheduled)");
  }
}

void deepSleepCycle(){
  const uint32_t now=millis();
  auto& controls=screen::controls;
  bool wake=boardKeys::power.poll(boardKeys::pmu,now,1) ||
            digitalRead(boardKeys::bootPin)==LOW ||
            digitalRead(talkPin)==LOW ||
            (styleTouch::enabled && digitalRead(TP_INT)==LOW);
  if(wake){
    controls.timer.activity(now);
    styleTouch::discardWakeTouch();
    applyPowerSave();
    screen::show(screen::Wifi);
    return;
  }
  const bool scheduled=controls.ui.schedule.active(time(nullptr));
  if(!controls.timer.update(now,controls.ui.opts,false,scheduled)){
    applyPowerSave();
    screen::show(screen::Wifi);
    return;
  }
  styleTouch::suspendInterrupt();
  gpio_wakeup_enable(gpio_num_t(boardKeys::bootPin),GPIO_INTR_LOW_LEVEL);
  gpio_wakeup_enable(gpio_num_t(talkPin),GPIO_INTR_LOW_LEVEL);
  if(styleTouch::enabled) gpio_wakeup_enable(gpio_num_t(TP_INT),GPIO_INTR_LOW_LEVEL);
  esp_sleep_enable_gpio_wakeup();
  esp_sleep_enable_timer_wakeup(500000ULL);
  if(digitalRead(boardKeys::bootPin)==HIGH && digitalRead(talkPin)==HIGH &&
     (!styleTouch::enabled || digitalRead(TP_INT)==HIGH)){
    esp_light_sleep_start();
  }
  gpio_wakeup_disable(gpio_num_t(boardKeys::bootPin));
  gpio_wakeup_disable(gpio_num_t(talkPin));
  if(styleTouch::enabled) gpio_wakeup_disable(gpio_num_t(TP_INT));
  styleTouch::resumeInterrupt();
  if(esp_sleep_get_wakeup_cause()==ESP_SLEEP_WAKEUP_GPIO){
    controls.timer.activity(millis());
    styleTouch::discardWakeTouch();
    applyPowerSave();
    screen::show(screen::Wifi);
  }
}

void loop() {
  if(powerPolicy.deep()){deepSleepCycle();return;}
  direct::collect();
  checkResponsiveness();
  if(screen::interrupted && dictation.cleared(digitalRead(talkPin)==LOW,millis())){
    screen::interrupted=false;
    screen::forcePaint=true;
    key=voice::Key{};
  }
  if(!stream.active() && !listening && !chime::speaking &&
     boardKeys::meter.poll(boardKeys::pmu,millis(),screen::battery,powerPolicy.batteryIntervalMs())){
    batteryPending=true;
    if(screen::page==desk::Page::Clock || screen::page==desk::Page::Settings) screen::forcePaint=true;
  }
  if(stream.active() && online && paired::waiting && !paired::poll(stream)){
    disconnectPc();
    return;
  }
  // Do not replay a BOOT event queued while the user was holding KEY3.
  styleTouch::dictationTap=false;
  if(screen::interrupted || dictation.recording){
    if(dictation.byTouch) styleTouch::idle(true,false,true);
    boardKeys::homeRequested.store(false);
    boardKeys::launchRequested.store(false);
  }else if(!stream.active() || screen::assistant.active()){
    if(!handlePanelKeys()){
      styleTouch::idle(screen::assistant.active() || (digitalRead(talkPin)==HIGH && (online ? key.ready() :
        screen::panel.available())),!online);
      if(screen::requestVoice) requestVoice();
      if(screen::leaveVoice || (screen::entry && millis()-voiceSince>8000)){
        leaveVoice();
        screen::pendingSlide=desk::Slide::Down;
      }
    }
  }else boardKeys::launchRequested.store(false);
  if (!stream.active()){
    if(online && paired::waiting && !paired::poll(stream)){
      disconnectPc();
      return;
    }
    if(screen::pendingAction==deviceui::Action::Join){
      pcLink::pause();
      if(online) disconnectPc();
    }
    const bool wasEnabled=screen::controls.ui.pcEnabled;
    if(powerPolicy.sleeping()) applyPowerSave();
    deviceSettings::tick(config,online);
    if(wasEnabled!=screen::controls.ui.pcEnabled){
      if(online) disconnectPc();
      else pcLink::pause();
      pcLink::retry.reset();
    }
    if(deviceSettings::trial){screen::show(screen::Wifi);delay(8);return;}
  }
  if(direct::active() && (!online || !WiFi.isConnected())){directTick();return;}
  if(!online && screen::entry){
    closePeer();
    screen::show(screen::Ready);
    delay(8);
    return;
  }
  if (WiFi.status()!=WL_CONNECTED) {
    pcLink::pause();
    pcLink::retry.reset();
    if (online) disconnectPc();
    screen::show(screen::Wifi);
    if (config.ssid[0] && !screen::controls.ui.scanning && int32_t(millis()-wifiRetry)>=0) {
      WiFi.reconnect();
      wifiRetry=millis()+15000;
    }
    applyPowerSave();
    delay(powerPolicy.sleeping()?35:6);
    return;
  }
  if (!online) {
    screen::show(screen::Pc);
    auto& ui=screen::controls.ui;
    bool menuBusy=screen::page==desk::Page::Settings &&
      ui.menu!=deviceui::Menu::Cover && ui.menu!=deviceui::Menu::Desktop;
    if(!pcLink::mayDial(ui.pcEnabled,config.host[0],menuBusy,
                       styleTouch::interacting(millis()),screen::assistant.active() || screen::entry)){
      pcLink::pause();
      applyPowerSave();
      delay(powerPolicy.sleeping()?35:4);
      return;
    }
    pc=pcLink::poll(config.host,config.port);
    if(pc<0){applyPowerSave();delay(powerPolicy.sleeping()?35:4);return;}
    pcLink::connectedAt=millis();
    if(!subscribe()){disconnectPc();return;}
    if (!mic.init(es7210_gain_value_t(config.gain))) { micError(); return; }
    online=true;
    screen::forcePaint=true;
    screen::connectionInfo=false;
    key=voice::Key{};
    if (digitalRead(talkPin)==LOW) screen::show(screen::Release);
    Serial.printf("MobileToPcInput connected at %s:%u\n",config.host,config.port);
  }

  // recv == 0 is a FIN, including when the normal Arduino connected() flag is stale.
  static uint8_t bytes[2048];
  int n=recv(pc,bytes,sizeof(bytes),MSG_DONTWAIT);
  if (n==0 || (n<0 && errno!=EWOULDBLOCK && errno!=EAGAIN && errno!=EINTR)) {
    disconnectPc();
    return;
  }
  if(n>0){
    if(!receiver.feed(bytes,n,&screen::sessions,profileFrame)){ disconnectPc(); return; }
    if(screen::sessions.changed){
      screen::sessions.changed=false;
      if(screen::page==desk::Page::Ai || screen::ai.showing) screen::forcePaint=true;
    }
    if(receiver.changed){
      receiver.changed=false;
      screen::monitor.update(receiver.metrics,millis());
      if(screen::page==desk::Page::System && !screen::ai.showing) screen::forcePaint=true;
    }
    if(receiver.ai.changed){
      screen::ai.update(receiver.ai.take());
      screen::forcePaint=true;
    }
  }
  if(receiver.weatherSize){
    rongan::WeatherLocation loc;
    if(loc.decodePacket(receiver.weatherPacket,receiver.weatherSize)){
      rongan::setLocation(loc);
      screen::forcePaint=true;
    }
    receiver.weatherSize=0;
  }
  if(receiver.pairSize){
    bool ok=paired::receive(receiver,stream,direct::active() || listening || screen::entry);
    receiver.pairSize=0;
    if(!ok){disconnectPc();return;}
  }
  if(!deviceSettings::sync(config,settingsLink,receiver,stream,reportedTheme)){disconnectPc();return;}
  uint8_t theme=uint8_t(screen::controls.ui.theme);
  if(theme!=reportedTheme && !stream.active()){
    if(!stream.themeStatus(theme)){disconnectPc();return;}
    reportedTheme=theme;
  }
  if(weatherCapPending && !stream.active()){
    if(!stream.weatherCapability()){disconnectPc();return;}
    weatherCapPending=false;
  }
  if(batteryPending && !stream.active()){
    if(!stream.batteryStatus(screen::battery.raw)){disconnectPc();return;}
    batteryPending=false;
  }
  if(screen::controls.ui.profileDirty && !stream.active()){
    if(!paired::reportProfile(stream)){disconnectPc();return;}
    screen::controls.ui.profileDirty=false;
  }
  auto& appMic=paired::appMic;
  uint32_t remoteStart=0;
  const bool settingsBusy=deviceSettings::trial ||
    (!screen::controls.timer.asleep && screen::controls.ui.editing());
  if(appMic.pending) remoteStart=appMic.takeStart(!dictation.recording && !stream.active() && !direct::active() &&
    !screen::assistant.active() && !listening && !screen::entry && !screen::voicePrompt &&
    !screen::interrupted && !paired::waiting && !settingsBusy &&
    screen::panel.available() &&
    !styleTouch::gesture.touching() && !styleTouch::dictationTap && key.ready() &&
    digitalRead(talkPin)==HIGH,millis());
  if(direct::active()){directTick();return;}
  if(screen::interrupted){screen::show(screen::Ready);delay(5);return;}
  auto edge=key.poll(digitalRead(talkPin)==LOW,millis(),voice::Dictation::releaseMs);
  bool tap=styleTouch::dictationTap && (dictation.byTouch ||
    (!paired::waiting && !screen::ai.showing && digitalRead(talkPin)==HIGH && key.ready()));
  // Reuse touch recording so the user can also stop locally on the device.
  if(remoteStart || (appMic.active && appMic.expired(millis()))) tap=true;
  auto action=screen::entry || screen::voicePrompt ? voice::Key::None : dictation.input(edge,tap);
  if(action==voice::Key::Press){
    screen::controls.timer.activity(millis());
    applyPowerSave();
    chime::stop();
    started=millis();
    if (!mic.start()) { micError(); return; }
    if (!(remoteStart ? stream.startAppMic(remoteStart) : stream.start())) { disconnectPc(); return; }
    if(remoteStart) Serial.println("App mic started");
    started=meterTime=millis();
    screen::controls.timer.activity(started);
    peak=0;
    screen::show(screen::Recording,0,0,{},dictation.byTouch);
  } else if (action==voice::Key::Release && stream.active()) {
    mic.stop();
    if (!stream.stop()) { disconnectPc(); return; }
    appMic.stopped();
    dictation.stopped();
    styleTouch::idle(false);
    Serial.printf("Released after %lu ms\n",(unsigned long)(millis()-started));
  }
  if (!stream.active()) {
    if (key.ready()) {
      auto id=screen::sessions.requestedTitle(millis());
      if(id && !stream.requestTitle(id)){ disconnectPc(); return; }
      screen::show(screen::Ready);
    }
    applyPowerSave();
    delay(powerPolicy.loopDelayMs(false));
    return;
  }
  if (!mic.read()) { micError(); return; }
  if (!stream.audio(mic.stereo,Microphone::blockFrames,peak,appMic.active)) { Serial.println("PCM send failed"); disconnectPc(); return; }
  if (millis()-meterTime>=80) {
    meterTime=millis();
    screen::show(screen::Recording,(meterTime-started)/1000,peak,{},dictation.byTouch);
    peak=0;
  }
}
