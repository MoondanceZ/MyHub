#pragma once
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include "ClockData.h"
#include "WaveStyle.h"
#include "Theme.h"

namespace deviceui {
enum class Menu : uint8_t { Cover, Main, Light, Sound, Timeout, Host, Port, Networks, Password,
                            Joining, Phone, More, Wave, Themes, Schedule, StartTime, EndTime, Assistant, Desktop, Pair, Confirm };
enum class Action : uint8_t { None, Store, Preview, Scan, List, Join, Cancel, Portal, Address, Gain, SaveSchedule, Approve, Reject, SaveWave, Forget, PcLink, SwitchProfile, SaveTheme };
constexpr int levelStart(Theme theme){return light(theme)?36:72;}
constexpr int levelY=264;
constexpr int coverLevelY(Theme theme){return light(theme)?166:169;}
constexpr uint16_t delays[]={0,15,30,60,120,300,600};
struct Options {
  uint8_t brightness=42, volume=0, timeout=0, rotate=1, wake=1;
  bool valid() const {
    return brightness>=5 && brightness<=100 && volume<=100 && timeout<7 && rotate<=1 && wake<=1;
  }
};
// Separate NVS record so existing display1 settings keep their original layout.
struct SleepSchedule {
  uint16_t start=23*60, end=7*60, enabled=0;
  bool valid() const {
    return enabled<=1 && start<1440 && end<1440 && start!=end;
  }
  bool active(int64_t utc) const {
    if(!enabled || !valid() || utc<rongan::epochStart) return false;
    const int minute=int(((utc+rongan::zone)%86400)/60);
    return start<end ? minute>=start && minute<end : minute>=start || minute<end;
  }
};
struct Timer {
  uint32_t last=0;
  bool asleep=false, scheduled=false, manualOff=false;
  void activity(uint32_t now){ last=now; asleep=manualOff=false; }
  void toggle(uint32_t now){
    if(asleep) activity(now);
    else asleep=manualOff=true;
  }
  bool update(uint32_t now,const Options& opts,bool busy,bool inWindow=false){
    if(scheduled!=inWindow){
      scheduled=inWindow;
      asleep=inWindow || manualOff;
      last=now;
    }
    // A physical request to blank the display takes priority over "always
    // on", schedule boundaries and reminders until explicit activity.
    if(manualOff) return true;
    // Manual wake is temporary during a scheduled blackout, even on "always on".
    unsigned seconds=delays[opts.timeout];
    if(scheduled && (!seconds || seconds>30)) seconds=30;
    if(busy || !seconds) activity(now);
    else if(now-last>=1000u*seconds) asleep=true;
    return asleep;
  }
};

inline bool validAddress(const char* text){
  for(int i=0;i<4;i++){
    const char* start=text;
    int n=0;
    while(*text>='0' && *text<='9'){
      n=n*10+(*text++-'0');
      if(n>255 || text-start>3) return false;
    }
    if(text==start || (text-start>1 && *start=='0')) return false;
    if(!i && (!n || n==127 || n>=224)) return false;
    if(i<3 && *text++!='.') return false;
  }
  return !*text;
}
inline uint16_t parsePort(const char* text){
  if(*text=='0') return 0;
  unsigned n=0;
  while(*text){
    if(*text<'0' || *text>'9') return 0;
    n=10*n+unsigned(*text++-'0');
    if(n>65535) return 0;
  }
  return uint16_t(n);
}

// The drawing and hit testing both use these centred rows.
constexpr const char* keys[][3]={
  {"qwertyuiop","asdfghjkl","zxcvbnm"},
  {"QWERTYUIOP","ASDFGHJKL","ZXCVBNM"},
  {"1234567890","!@#$%^&*?","()-_=+[]."},
  {"1234567890","{}|\\:;\"'~","<>,./`?"}
};
struct KeyRow {
  static constexpr int top=132, height=54;
  const char* chars;
  int count,pitch,left,cy;
  KeyRow(unsigned layer,int row):chars(keys[layer][row]),count(int(strlen(chars))),
    pitch(count==10?40:count==9?44:48),left(240-count*pitch/2),cy(top+height*row+height/2){}
  char at(int x) const {return x>=left && x<left+pitch*count?chars[(x-left)/pitch]:0;}
};
constexpr const char* keypad="123456789.0<";
struct Network {
  char name[33]{};
  bool open=false;
};
struct State {
  Menu menu=Menu::Cover;
  Options opts;
  Theme theme=Theme::Night;
  bool themeControl=true;
  waves::Style wave=waves::defaultStyle;
  SleepSchedule schedule, draft;
  char digits[5]{};
  char pairing[9]{}; // Local display only. Never included in PublicSettings.
  bool pcEnabled=true;
  bool provisioned=false, erase=false;
  uint8_t profileKind=0; // 0=none, 1=CloudHub site, 2=Custom 3-stage
  char profileHost[40]{};
  bool profileDirty=true, dualProfile=false;
  uint8_t incomingKind=0;
  bool clockReady=false, previewing=false;
  uint8_t gain=8, layer=0, length=0;
  char host[16]{},port[6]{};
  bool wifi=false, pc=false, scanning=false, error=false, saved=false, failedJoin=false;
  int count=0, first=0, chosen=0;
  Network nets[4]{};
  const char* entry() const {return menu==Menu::Host?host:port;}
  bool editingTime() const { return menu==Menu::StartTime || menu==Menu::EndTime; }
  bool typing() const { return menu==Menu::Password || menu==Menu::Host || menu==Menu::Port || editingTime(); }
  bool editing() const { return typing() || menu==Menu::Schedule || menu==Menu::Joining || menu==Menu::Pair || menu==Menu::Confirm; }
};
// Local display only. Keep typed text out of State and PublicSettings.
struct PasswordLine {char text[64]{};};
struct Controls {
  State ui;
  waves::Style previousWave=waves::defaultStyle;
  Theme requestedTheme=Theme::Night;
  bool commitTheme(bool saved){
    ui.error=!saved;
    if(saved) ui.theme=requestedTheme;
    return saved;
  }
  Timer timer;
  char password[65]{};
  bool replace=false;
  bool coverShortcut=false;
  // A drag is local to the display until lift. PublicSettings reads only ui.opts.
  int levelX=-1;
  bool levelHit(int x,int y) const {
    int edge=levelStart(ui.theme)-10; // Include the full thick pill track endpoints.
    return (ui.menu==Menu::Light || ui.menu==Menu::Sound) &&
           x>=edge && x<=480-edge && abs(y-levelY)<=32;
  }
  int levelAt(int x,int step=1) const {
    int start=levelStart(ui.theme),width=480-2*start;
    int offset=x<=start?0:x>=480-start?width:x-start;
    int value=(offset*(100/step)+width/2)/width*step;
    return ui.menu==Menu::Light && value<5?5:value;
  }
  Options displayOptions() const {
    Options opts=ui.opts;
    if(levelX>=0){
      if(ui.menu==Menu::Light) opts.brightness=uint8_t(levelAt(levelX));
      if(ui.menu==Menu::Sound) opts.volume=uint8_t(levelAt(levelX));
    }
    return opts;
  }
  Action finishLevel(){
    auto next=displayOptions();
    levelX=-1;
    if(next.brightness==ui.opts.brightness && next.volume==ui.opts.volume) return Action::None;
    ui.opts=next;
    return Action::Store;
  }
  PasswordLine passwordLine() const {
    PasswordLine line;
    if(ui.menu==Menu::Password && !ui.nets[ui.chosen].open)
      memcpy(line.text,password,ui.length);
    return line;
  }
  void clearPassword(){
    memset(password,0,sizeof(password));
    ui.length=0;
    ui.layer=0;
  }
  void open(Menu m,bool fromCover=false){
    clearPassword();
    coverShortcut=fromCover;
    levelX=-1;
    ui.menu=m;
    ui.erase=false;
    ui.error=ui.saved=ui.failedJoin=false;
    replace=true;
  }
  void address(const char* host,uint16_t port){
    snprintf(ui.host,sizeof(ui.host),"%s",host);
    snprintf(ui.port,sizeof(ui.port),"%u",unsigned(port));
  }
  Action turn(bool next){
    if(ui.menu!=Menu::Networks || ui.scanning) return Action::None;
    int start=ui.first+(next?4:-4);
    if(start<0 || start>=ui.count) return Action::None;
    ui.first=start;
    return Action::List;
  }
  Action swipeUp(){
    if(ui.menu==Menu::Cover){open(Menu::Main);return Action::None;}
    return turn(true);
  }
  // Swipe down follows the same path as Back or Cancel, never Save.
  Action back(){
    switch(ui.menu){
      case Menu::Cover: break;
      case Menu::Pair: case Menu::Confirm: return Action::Reject;
      case Menu::Joining: return Action::Cancel;
      case Menu::Main: open(Menu::Cover); break;
      case Menu::Light: case Menu::Sound: case Menu::Themes: open(coverShortcut?Menu::Cover:Menu::Main); break;
      case Menu::Port: open(Menu::Host); break;
      case Menu::Host: open(Menu::Desktop); break;
      case Menu::Password: case Menu::Phone: open(Menu::Networks); break;
      case Menu::Assistant: case Menu::Wave: open(Menu::More); break;
      case Menu::Schedule: open(Menu::Timeout); break;
      case Menu::StartTime: case Menu::EndTime: open(Menu::Schedule); break;
      default: open(Menu::Main); break;
    }
    return Action::None;
  }
  Action scheduleTap(int x,int y){
    if(y>=351 && y<410){
      if(x<220) return back();
      else if(x>=260){
        ui.error=!ui.draft.valid();
        if(!ui.error) return Action::SaveSchedule;
      }
    }else if(x>=80 && x<400 && y>=88 && y<287){
      if(y<151){
        ui.draft.enabled^=1;
        ui.error=false;
      }else{
        bool start=y<219;
        open(start?Menu::StartTime:Menu::EndTime);
        unsigned value=start?ui.draft.start:ui.draft.end;
        snprintf(ui.digits,sizeof(ui.digits),"%02u%02u",value/60,value%60);
      }
    }
    return Action::None;
  }
  Action timeTap(int x,int y){
    char* p=ui.digits;
    if(y>=358 && y<=409){
      if(x<220) return back();
      else if(x>=260){
        if(strlen(p)!=4){ui.error=true;return Action::None;}
        int hour=10*(p[0]-'0')+p[1]-'0', minute=10*(p[2]-'0')+p[3]-'0';
        if(hour>=24 || minute>=60){ui.error=replace=true;return Action::None;}
        auto& value=ui.menu==Menu::StartTime?ui.draft.start:ui.draft.end;
        value=uint16_t(hour*60+minute);
        open(Menu::Schedule);
      }
    }else if(x>=96 && x<384 && y>=124 && y<348){
      char k=keypad[(y-124)/56*3+(x-96)/96];
      if((replace && k!='<') || k=='.') *p=0;
      replace=ui.error=false;
      int n=int(strlen(p));
      if(k=='<'){ if(n) p[n-1]=0; }
      else if(k!='.' && n<4){p[n]=k;p[n+1]=0;}
    }
    return Action::None;
  }
  Action number(int x,int y){
    bool host=ui.menu==Menu::Host;
    if(y>=358 && y<=409){
      if(x<220 && host) return back();
      if(x<260) return Action::None;
      ui.error=host?!validAddress(ui.host):!parsePort(ui.port);
      if(!ui.error){
        if(host) open(Menu::Port);
        else return Action::Address;
      }
    }else if(x>=96 && x<384 && y>=124 && y<348){
      char k=keypad[(y-124)/56*3+(x-96)/96];
      char* p=host?ui.host:ui.port;
      if(k=='.' && !host) return Action::None;
      if(replace && k!='<') *p=0;
      replace=ui.error=false;
      int n=int(strlen(p));
      if(k=='<'){ if(n) p[n-1]=0; }
      else if(n<(host?15:5)){p[n]=k;p[n+1]=0;}
    }
    return Action::None;
  }
  Action type(int x,int y){
    if(y>=353 && y<=410){
      if(x>=260){
        if(ui.nets[ui.chosen].open || ui.length>=8){ui.menu=Menu::Joining;return Action::Join;}
        ui.error=true;
      }
      return Action::None;
    }
    if(ui.nets[ui.chosen].open) return Action::None;
    char c=0;
    if(y>=KeyRow::top && y<KeyRow::top+3*KeyRow::height){
      c=KeyRow(ui.layer,(y-KeyRow::top)/KeyRow::height).at(x);
    }else if(y>=294 && y<350 && x>=62 && x<418){
      switch((x-62)/89){
        case 0:ui.layer=ui.layer==0?1:0;break;
        case 1:ui.layer=ui.layer==2?3:2;break;
        case 2:c=' ';break;
        case 3:if(ui.length) password[--ui.length]=0;break;
      }
    }
    if(c && ui.length<63) password[ui.length++]=c;
    ui.failedJoin=ui.error=false;
    return Action::None;
  }
  // Project the widened day controls back onto the legacy action grid.
  void dayTap(int& x,int& y) const {
    auto m=ui.menu;
    int col=DayLayout::column(x,2);
    if(m==Menu::Host || m==Menu::Port || ui.editingTime()){
      if(y>=124 && y<348){
        int key=DayLayout::column(x,3);
        x=key<0?0:144+96*key;
      }
    }
    if(m==Menu::Password && y>=294 && y<350){
      int key=DayLayout::column(x,4);
      x=key<0?0:106+89*key;
    }
    if(ui.typing() || m==Menu::Schedule || m==Menu::Confirm || m==Menu::Pair || m==Menu::Joining){
      if(y>=350){
        int delta=abs(x-240);
        if(y<389 || y>=437 || x<41 || x>=439 || ((m!=Menu::Joining && m!=Menu::Pair) && delta<6)){y=0;return;}
        y=380;
        x=col?316:164;
      }
      if(m==Menu::Schedule && y<300)x=col<0?0:240;
      return;
    }
    if(m==Menu::Light || m==Menu::Sound){
      if(y>=324 && y<=396 && col>=0)
        x=145+95*DayLayout::column(x,3);
    }else if(m==Menu::Timeout && col>=0)x=col?320:160;
    else if(m==Menu::Networks && col>=0)x=col?345:135;
    else if(m==Menu::More || m==Menu::Desktop || m==Menu::Wave || m==Menu::Themes ||
            m==Menu::Assistant || m==Menu::Phone){
      if((m==Menu::Assistant || m==Menu::Phone) && (x<41 || x>=439))x=0;
      else if(m==Menu::Phone && (y<303 || y>=351))x=0;
      else if(col>=0 && y<398)x=240;
    }
  }
  Action tap(int x,int y){
    if(x<0 || x>=480 || y<0 || y>=480) return Action::None;
    auto m=ui.menu;
    if(m!=Menu::Cover && headerBackHit(ui.theme,x,y)) return back();
    if(light(ui.theme) && m!=Menu::Main && m!=Menu::Cover) dayTap(x,y);
    if(m==Menu::Pair || m==Menu::Confirm){
      if(y>=350 && y<=411){
        if(x<220 || m==Menu::Pair) return back();
        if(x>=260) return Action::Approve;
      }
      return Action::None;
    }
    if(m==Menu::Cover){
      bool day=light(ui.theme);
      // Top-right theme pill opens Themes directly
      if(ui.themeControl && y>=20 && y<84 && abs(x-themeButtonX(ui.theme))<=56){
        open(Menu::Themes,true);
        return Action::None;
      }
      // Two side-by-side quick control tiles (Brightness left, Volume right)
      int tileTop=day?92:104, tileBot=day?240:232, pad=day?36:74;
      if(y>=tileTop && y<=tileBot && x>=pad && x<=480-pad && abs(x-240)>=6){
        open(x<240?Menu::Light:Menu::Sound,true);
        return Action::None;
      }
      return swipeUp();
    }
    if(m==Menu::Themes){
      if(ui.themeControl){
        int pad=themeGridPad(ui.theme), top=themeGridTop(ui.theme), gap=themeGridGap(ui.theme);
        int cw=themeGridCardW(ui.theme), ch=themeGridCardH(ui.theme);
        for(int i=0;i<4;i++){
          int col=i%2, row=i/2;
          int cx=pad+col*(cw+gap), cy=top+row*(ch+gap);
          if(x>=cx && x<cx+cw && y>=cy && y<cy+ch){
            ui.error=false;
            requestedTheme=Theme(i);
            if(requestedTheme!=ui.theme) return Action::SaveTheme;
            return Action::None;
          }
        }
      }
      return Action::None;
    }
    if(m==Menu::Main){
      if(ui.themeControl && y>=20 && y<82 && abs(x-themeButtonX(ui.theme))<=56){
        open(Menu::Themes);
        return Action::None;
      }
      int pad=menuPad(ui.theme), g1=menuGroup1Y(ui.theme), g2=menuGroup2Y(ui.theme), rh=menuRowH(ui.theme);
      if(x>=pad && x<480-pad){
        constexpr Menu rows[]={Menu::Light,Menu::Sound,Menu::Timeout,Menu::Desktop,Menu::Networks,Menu::More};
        int idx=-1;
        if(y>=g1 && y<g1+3*rh) idx=(y-g1)/rh;
        else if(y>=g2 && y<g2+3*rh) idx=3+(y-g2)/rh;
        if(idx>=0 && idx<6){
          open(rows[idx]);
          return ui.menu==Menu::Networks?Action::Scan:Action::None;
        }
      }
      return Action::None;
    }
    if(m==Menu::Schedule) return scheduleTap(x,y);
    if(ui.editingTime()) return timeTap(x,y);
    if(m==Menu::Host || m==Menu::Port) return number(x,y);
    if(m==Menu::Password) return type(x,y);
    if(m==Menu::Joining) return y>349 && y<430?back():Action::None;
    if(m==Menu::Light || m==Menu::Sound){
      auto& value=m==Menu::Light?ui.opts.brightness:ui.opts.volume;
      int next=value;
      if(levelHit(x,y)) next=levelAt(x,5);
      else if(y>=324 && y<=396 && x>=72 && x<=408){
        if(x<198) next-=5;
        else if(x>282) next+=5;
        else{
          if(m==Menu::Sound) return Action::Preview;
          next=50; // Brightness center button = "适中" (50%)
        }
      }else return Action::None;
      int minimum=m==Menu::Light?5:0;
      value=uint8_t(next<minimum?minimum:next>100?100:next);
      return Action::Store;
    }else if(m==Menu::Timeout && y>=94 && y<358 && x>=76 && x<404){
      int index=(y-94)/66*2+(x>=240);
      if(index==7){
        ui.draft=ui.schedule;
        open(Menu::Schedule);
        return Action::None;
      }
      ui.opts.timeout=uint8_t(index);
      return Action::Store;
    }else if(m==Menu::Desktop && x>=80 && x<400){
      if(y>=108 && y<=158) return Action::PcLink;
      if(y>=296 && y<=356 && x>=110 && x<=370) open(Menu::Host);
    }else if(m==Menu::Assistant && x>=90 && x<=390){
      if(y>=249 && y<=297 && ui.dualProfile && x>=117 && x<=363){
        ui.erase=false;
        return Action::SwitchProfile;
      }else if(y>=327 && y<=375 && x>=117 && x<=363 && ui.provisioned){
        if(ui.erase){ui.erase=false;return Action::Forget;}
        ui.erase=true;
      }else ui.erase=false;
    }else if(m==Menu::More && x>=76 && x<404 && y>=90 && y<390){
      int row=(y-90)/60;
      if(row==4){open(Menu::Assistant);return Action::None;}
      if(row==3){open(Menu::Wave);return Action::None;}
      if(row==0) ui.opts.rotate^=1;
      else if(row==1) ui.opts.wake^=1;
      else{ui.gain=ui.gain>=12?6:ui.gain+2;return Action::Gain;}
      return Action::Store;
    }else if(m==Menu::Wave && x>=80 && x<400 && y>=83 && y<383){
      auto choice=waves::Style((y-83)/60);
      if(choice==ui.wave) return Action::None;
      previousWave=ui.wave;
      ui.wave=choice;
      return Action::SaveWave;
    }else if(m==Menu::Networks){
      if(y>=85 && y<293 && x>=75 && x<=405 && !ui.scanning){
        int i=(y-85)/52;
        if(ui.first+i<ui.count){
          ui.chosen=i;
          open(Menu::Password);
        }
      }else if(y>=293 && y<343) return turn(x>=240);
      else if(y>=343 && y<399 && x>=86 && x<394){
        if(x<240) return ui.scanning?Action::None:Action::Scan;
        open(Menu::Phone);
      }
    }else if(m==Menu::Phone && y>=285 && y<365 && x>=105 && x<375) return Action::Portal;
    return Action::None;
  }
};
}
