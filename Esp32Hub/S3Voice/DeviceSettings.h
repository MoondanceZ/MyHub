#pragma once
#include "Chime.h"
#include "SetupPortal.h"
#include "StyleTouch.h"
#include "DirectStore.h"

// Runs on the main task. Never send credentials to the display task.
namespace deviceSettings {
using namespace deviceui;
static uint8_t indices[255];
static bool trial=false;
static uint32_t trialStart=0;
static Controls& ctl=screen::controls;
static State& ui=ctl.ui;

inline void networkPage(){
  for(int i=0;i<4;i++){
    auto& n=ui.nets[i];
    n={};
    if(i+ui.first>=ui.count) continue;
    uint8_t idx=indices[i+ui.first];
    WiFi.SSID(idx).toCharArray(n.name,sizeof(n.name));
    n.open=WiFi.encryptionType(idx)==WIFI_AUTH_OPEN;
  }
}
inline void scan(){
  ui.scanning=true;
  ui.first=ui.count=0;
  ui.error=false;
  if(WiFi.scanComplete()==WIFI_SCAN_RUNNING) return;
  WiFi.scanDelete();
  if(WiFi.scanNetworks(true)==WIFI_SCAN_FAILED){
    ui.scanning=false;
    ui.error=true;
  }
}
inline void results(){
  int n=WiFi.scanComplete();
  if(n==WIFI_SCAN_RUNNING) return;
  ui.error=n<0;
  ui.scanning=false;
  ui.first=ui.count=0;
  // Keep the strongest instance of each visible SSID/security pair.
  for(int i=0;i<n && i<255;i++){
    String name=WiFi.SSID(i);
    if(!name.length()) continue;
    int j=0;
    while(j<ui.count && (WiFi.encryptionType(indices[j])!=WiFi.encryptionType(i)
                        || WiFi.SSID(indices[j])!=name)) ++j;
    if(j==ui.count) indices[ui.count++]=uint8_t(i);
  }
  networkPage();
  screen::forcePaint=true;
}
inline void connect(const Settings& s){
  if(s.ssid[0]) WiFi.begin(s.ssid,s.password[0]?s.password:nullptr);
}
inline void finish(Settings& config,bool connected,bool cancelled){
  if(connected){
    Settings next=config;
    memcpy(next.ssid,ui.nets[ui.chosen].name,sizeof(next.ssid));
    memcpy(next.password,ctl.password,sizeof(next.password));
    connected=portal::saveNetwork(next);
    if(connected) config=next;
  }
  trial=false;
  ctl.clearPassword();
  WiFi.setAutoReconnect(true);
  if(connected){
    ctl.open(Menu::Cover);
    ui.saved=true;
  }else{
    WiFi.disconnect(false,false);
    connect(config);
    ctl.open(cancelled?Menu::Networks:Menu::Password);
    ui.failedJoin=ui.error=!cancelled;
  }
  screen::forcePaint=true;
}
inline SettingsSync::Result saveRemote(Settings& config,PublicSettings::Group group,const PublicSettings& next){
  if(group==PublicSettings::Display){
    if(!portal::saveOptions(next.options())) return SettingsSync::Storage;
    ui.opts=next.options();
  }else if(group==PublicSettings::Plan){
    if(!portal::saveSchedule(next.schedule())) return SettingsSync::Storage;
    ui.schedule=next.schedule();
  }else if(group==PublicSettings::Style){
    auto style=waves::Style(next.data[6]);
    if(!portal::saveStyle(style)) return SettingsSync::Storage;
    ui.wave=style;
  }else if(group==PublicSettings::Gain){
    Settings copy=config;
    copy.gain=next.data[5];
    auto setGain=[](uint8_t gain){
      return es7210_adc_set_gain(es7210_input_mics_t(ES7210_INPUT_MIC1 | ES7210_INPUT_MIC2),
                                 es7210_gain_value_t(gain))==ESP_OK;
    };
    if(!setGain(copy.gain)) return SettingsSync::Hardware;
    if(!portal::saveNetwork(copy)){
      setGain(config.gain);
      return SettingsSync::Storage;
    }
    config=copy;
    ui.gain=copy.gain;
  }else return SettingsSync::Invalid;
  screen::forcePaint=true;
  return SettingsSync::Ok;
}

inline bool persistTheme(Theme choice){
  Preferences prefs;
  return prefs.begin("s3voice",false) && writeTheme(prefs,choice);
}

template<class Stream>
bool sync(Settings& config,SettingsSync& link,desk::PanelReceiver& receiver,Stream& stream,uint8_t& reportedTheme){
  auto refresh=[&](){return link.refresh(PublicSettings::from(ui),ui.clockReady);};
  bool changed=refresh();
  if(!receiver.requested && !changed) return true;
  auto& report=link.report;
  report[1]=report[2]=report[3]=0;
  if(receiver.requested){
    receiver.requested=false;
    bool busy=screen::assistant.active() || stream.active() || trial || styleTouch::gesture.touching();
    SettingsSync::Result result;
    if(receiver.request[0]==2){
      bool blocked=ui.menu!=Menu::Cover && ui.menu!=Menu::Main && ui.menu!=Menu::Themes;
      result=link.applyTheme(receiver.request,busy || blocked,ui.theme,[](Theme choice){
        if(!persistTheme(choice)) return false;
        ui.theme=choice;
        ui.error=false;
        screen::forcePaint=true;
        return true;
      });
      // Publish the committed selection before acknowledging the request.
      if(result==SettingsSync::Ok){
        if(!stream.themeStatus(uint8_t(ui.theme))) return false;
        reportedTheme=uint8_t(ui.theme);
      }
    }else{
      result=link.apply(receiver.request,busy || ui.menu!=Menu::Cover,[&](auto group,const auto& next){
        return saveRemote(config,group,next);
      });
    }
    refresh();
    report[1]=receiver.request[1];
    report[2]=receiver.request[2];
    report[3]=result;
  }
  return stream.settings(report,sizeof(report));
}

inline void tick(Settings& config,bool online){
  Action a=screen::pendingAction;
  screen::pendingAction=Action::None;
  if(!chime::tick() && ui.menu==Menu::Sound) ui.error=true;
  if(ui.previewing!=chime::playingTone()){
    ui.previewing=chime::playingTone();
    if(ui.menu==Menu::Sound) screen::forcePaint=true;
  }
  if(ui.wifi!=WiFi.isConnected() || ui.pc!=online){
    ui.wifi=WiFi.isConnected();
    ui.pc=online;
    if(screen::page==desk::Page::Settings) screen::forcePaint=true;
  }
  if((ui.menu==Menu::Main || ui.menu==Menu::Cover || ui.menu==Menu::Desktop) &&
     (strcmp(ui.host,config.host) || parsePort(ui.port)!=config.port))
    ctl.address(config.host,config.port);
  if(ui.scanning) results();
  if(trial){
    bool ok=WiFi.isConnected() && WiFi.SSID()==ui.nets[ui.chosen].name && uint32_t(WiFi.localIP())!=0;
    if(a==Action::Cancel || (ok && millis()-trialStart>=500) || millis()-trialStart>=18000)
      finish(config,ok && a!=Action::Cancel,a==Action::Cancel);
    return;
  }
  if(screen::chimeRequested){
    screen::chimeRequested=false;
    if(screen::ai.showing && ui.opts.volume && digitalRead(18)==HIGH) chime::play(ui.opts.volume);
  }
  switch(a){
    case Action::PcLink:{
      Preferences prefs;
      ui.error=!prefs.begin("s3voice",false) || prefs.putBool("pcAuto",!ui.pcEnabled)!=1;
      if(!ui.error) ui.pcEnabled=!ui.pcEnabled;
      break;
    }
    case Action::SwitchProfile:
      ui.error=!direct::switchProfile(ui);
      break;
    case Action::Forget:
      ui.error=!direct::erase();
      direct::initialize(ui);
      break;
    case Action::SaveTheme:{
      ctl.commitTheme(persistTheme(ctl.requestedTheme));
      screen::forcePaint=true;
      break;
    }
    case Action::SaveWave:
      ui.error=!portal::saveStyle(ui.wave);
      if(ui.error) ui.wave=ctl.previousWave;
      break;
    case Action::SaveSchedule:
      if(portal::saveSchedule(ui.draft)){
        ui.schedule=ui.draft;
        ctl.open(Menu::Timeout);
      }else ui.error=true;
      break;
    case Action::Store:
      ui.error=!portal::saveOptions(ui.opts);
      if(ui.menu==Menu::Sound && !chime::play(ui.opts.volume)) ui.error=true;
      break;
    case Action::Preview:
      // An explicit audition never writes flash or changes the saved mute setting.
      ui.error=!chime::play(ui.opts.volume?ui.opts.volume:30);
      break;
    case Action::Gain:{
      Settings next=config;
      next.gain=ui.gain;
      ui.error=!portal::saveNetwork(next);
      if(ui.error) ui.gain=config.gain;
      else{
        config=next;
        if(online && es7210_adc_set_gain(es7210_input_mics_t(ES7210_INPUT_MIC1 | ES7210_INPUT_MIC2),
                                       es7210_gain_value_t(ui.gain))!=ESP_OK) ui.error=true;
      }
      break;
    }
    case Action::Address:{
      Settings next=config;
      snprintf(next.host,sizeof(next.host),"%s",ui.host);
      next.port=parsePort(ui.port);
      if(next.port && validAddress(next.host) && portal::saveNetwork(next)) ESP.restart();
      ui.error=true;
      break;
    }
    case Action::Portal:
      if(portal::request()) ESP.restart();
      ui.error=true;
      break;
    case Action::Scan: scan();break;
    case Action::List: networkPage();break;
    case Action::Join:{
      WiFi.setAutoReconnect(false);
      WiFi.disconnect(false,true,300);
      WiFi.begin(ui.nets[ui.chosen].name,ui.length?ctl.password:nullptr);
      trialStart=millis();
      trial=true;
      break;
    }
    default: break;
  }
}
}
