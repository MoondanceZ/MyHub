// Build the same wire codec and key state machine as the ESP32 with MSVC.
#include <winsock2.h>
#include <ws2tcpip.h>
#include <cassert>
#include <cstdio>
#include <cstdlib>
#include <vector>
#include "../S3Voice/VoiceProtocol.h"
#include "../S3Voice/AppMic.h"
#include "../S3Voice/AssistantPanel.h"
#include "../S3Voice/AlertTone.h"
#include "../S3Voice/BoardKeys.h"
#include "../S3Voice/AssistantVad.h"
#include "../S3Voice/AiPanel.h"
#include "../S3Voice/MonitorPanel.h"
#include "../S3Voice/TouchGesture.h"
#include "../S3Voice/LinkPolicy.h"
#include "../S3Voice/ClockPanel.h"
#include "../S3Voice/DayClock.h"
#include "../S3Voice/PageSlide.h"
#include "../S3Voice/SlideTiming.h"
#include "../S3Voice/MotionTracker.h"
#include "../S3Voice/PowerSave.h"
#include "../S3Voice/SettingsPanel.h"
#include "../S3Voice/DirectStore.h"
#include "../xiaozhi/main/device_state_machine.h"
#include "../xiaozhi/main/boards/waveshare/esp32-s3-touch-amoled-2.16/pc_endpoint.h"
#pragma comment(lib,"ws2_32.lib")

struct Sink {
  SOCKET fd=INVALID_SOCKET;
  int allowance=100000;
  size_t writeSome(const uint8_t* data, size_t len) {
    if (allowance--<=0) return 0;
    size_t n=len<7 ? len : 7; // deliberate partial writes
    if (fd==INVALID_SOCKET) return n;
    int written=send(fd,reinterpret_cast<const char*>(data),int(n),0);
    return written>0 ? written : 0;
  }
};

void profileStoreTests(){
  static const uint8_t legacy[]="https://chat.example/v1\0key\0model\0speech\0voice\0role";
  static const uint8_t site[]="\2\1https://hub.example:8095\0token";
  Preferences p;
  p.putBytes("assistant1",legacy,sizeof(legacy));
  deviceui::State s;
  direct::initialize(s);
  assert(!s.dualProfile && s.profileKind==2 && !direct::switchProfile(s));
  direct::Credentials fresh,loaded;
  uint8_t key[32]={1};
  memcpy(fresh.bytes,site,sizeof(site));
  fresh.size=sizeof(site);
  Preferences::fail="aiSelect";
  assert(!fresh.save(s,key) && loaded.load() && !loaded.view.isHub());
  direct::initialize(s);
  assert(!s.dualProfile && !direct::switchProfile(s));
  Preferences::fail="";
  assert(fresh.save(s,key));
  direct::initialize(s);
  assert(s.dualProfile && s.profileKind==1 && !strcmp(s.profileHost,"hub.example:8095"));
  assert(loaded.load() && loaded.view.isHub());
  assert(direct::switchProfile(s) && s.profileKind==2 && !strcmp(s.profileHost,"chat.example"));
  direct::initialize(s);
  assert(loaded.load() && !loaded.view.isHub() && !strcmp(loaded.view.token,"key"));
  Preferences::fail="aiSelect";
  assert(!direct::switchProfile(s) && s.profileKind==2);
  Preferences::fail="";
  assert(direct::switchProfile(s) && s.profileKind==1);
  assert(fresh.save(s,key) && direct::switchProfile(s) && s.profileKind==2);
  assert(p.putBool("direct",false)); // Retired preference must not affect device AI.
  direct::initialize(s);
  assert(direct::switchProfile(s) && s.profileKind==1);
  assert(direct::erase() && !loaded.load() && Preferences::items.size()==1);
  direct::initialize(s);
  assert(!s.provisioned && !s.dualProfile);
  puts("PASS legacy profile preservation, both slots, failed commits, switching, reboot, ignored legacy mode and removal");
}

void levelDragTests(){
  using namespace deviceui;
  using G=desk::Gesture;
  using S=desk::Surface;
  for(auto theme:{Theme::Night,Theme::Mountain,Theme::White,Theme::Dial})for(auto menu:{Menu::Light,Menu::Sound}){
    Controls c;
    c.ui.theme=theme;
    c.open(menu);
    c.ui.opts.brightness=62;c.ui.opts.volume=10;
    auto original=PublicSettings::from(c.ui);
    int left=levelStart(theme),right=480-left;
    assert(!c.levelHit(left,180) && c.levelHit(left-10,levelY) && c.levelHit(right+10,levelY));
    assert(c.levelAt(left-50)==(menu==Menu::Light?5:0) && c.levelAt(right+50)==100);
    assert(c.levelAt(240)==50 && c.levelAt(244)==51);
    desk::TouchGesture g;
    auto sample=[&](unsigned t,int n,int x,int y){
      return g.sample(S::Settings,t,n,x,y,light(theme),c.levelHit(x,y));
    };
    assert(sample(1,1,left,levelY)==G::None);
    assert(sample(20,1,left+2,levelY-1)==G::None);
    assert(sample(40,1,240,levelY+2)==G::Adjust && g.draggingLevel());
    c.levelX=240;
    auto shown=c.displayOptions();
    assert(shown.brightness==(menu==Menu::Light?50:62) && shown.volume==(menu==Menu::Sound?50:10));
    assert(PublicSettings::from(c.ui).difference(original)==PublicSettings::Same);
    assert(sample(1500,1,right+18,levelY+94)==G::Adjust);
    c.levelX=right+18;
    assert(sample(1530,0,0,0)==G::FinishAdjust && !g.draggingLevel());
    assert(c.finishLevel()==Action::Store && c.finishLevel()==Action::None);
    assert(c.ui.opts.brightness==(menu==Menu::Light?100:62) && c.ui.opts.volume==(menu==Menu::Sound?100:10));
    assert(sample(1600,1,240,levelY)==G::None && sample(1610,1,241,levelY+59)==G::Down);
    assert(sample(1620,0,0,0)==G::None);
    assert(sample(1700,1,240,levelY)==G::None && sample(1710,0,0,0)==G::Tap);
    assert(sample(1800,1,240,levelY)==G::None && sample(1810,1,140,levelY+1)==G::Adjust);
    assert(sample(1820,2,130,levelY+1)==G::None && !g.draggingLevel());
    assert(sample(1830,0,0,0)==G::None);
    assert(sample(1900,1,240,levelY)==G::None && sample(1910,1,left,levelY+1)==G::Adjust);
    g.expire(4500);
    assert(!g.touching() && !g.draggingLevel() && sample(4510,0,0,0)==G::None);
    c.open(Menu::Main);
    assert(!c.levelHit(240,levelY));
  }
  puts("PASS live level drag, single release, limits, vertical swipe, cancellation and timeout");
}

void themeTests(){
  using namespace deviceui;
  Preferences prefs;
  assert(readTheme(prefs)==Theme::Night);
  Preferences::items["theme1"]={1,2};
  assert(readTheme(prefs)==Theme::Night);
  Preferences::items["theme1"]={255};
  assert(readTheme(prefs)==Theme::Night && !writeTheme(prefs,Theme(4)));
  for(Theme theme:{Theme::Night,Theme::Mountain,Theme::White,Theme::Dial}){
    Controls shortcuts;
    auto& s=shortcuts.ui;
    s.theme=theme;
    bool day=light(theme);
    std::vector<uint16_t> background(480*480), pixels(480*480+2,0x1234);
    auto buffer=pixels.data()+1;
    if(day)daylightUI::Canvas(background.data(),theme).background(daylightUI::Scene::detail);
    else desk::drawRim(background.data());
    int backX=day?54:nightBackX,backY=day?DayLayout::heading:nightBackY;
    auto clearFooter=[&](int left,int right){
      for(int y=402;y<440;y++) for(int x=left;x<right;x++)
        assert(buffer[y*480+x]==background[y*480+x]);
    };
    desk::SessionBook book;
    desk::SessionCard card;
    card.source=1;
    for(int count:{0,1,3}){
      card.count=count;
      card.provider=count==3?4:0;
      desk::Face(buffer,theme).detail({},card,book);
      clearFooter(175,305);
      if(day)assert(buffer[45*480+42]==background[45*480+42]);
      else assert(buffer[59*480+144]==background[59*480+144]);
    }
    deviceui::Face face(buffer,theme);
    for(int i=int(Menu::Cover);i<=int(Menu::Confirm);i++){
      State page;
      page.theme=theme;
      page.menu=Menu(i);
      if(page.menu==Menu::Sound) page.opts.volume=30;
      face.draw(page);
      if(page.menu!=Menu::Cover){
        bool drawn=false;
        for(int dy=-18;dy<=18;dy++) for(int dx=-18;dx<=18;dx++)
          if(buffer[(backY+dy)*480+backX+dx]!=background[(backY+dy)*480+backX+dx]) drawn=true;
        assert(drawn);
      }
      Controls nav;
      nav.ui.theme=theme;
      nav.open(page.menu);
      switch(page.menu){
        case Menu::Main:
          assert(nav.tap(backX,backY)==Action::None && nav.ui.menu==Menu::Cover);
          break;
        case Menu::Light: case Menu::Sound: case Menu::Timeout: case Menu::Networks:
        case Menu::Phone: case Menu::More: case Menu::Wave: case Menu::Themes:
        case Menu::Assistant: case Menu::Desktop:
          clearFooter(175,305);
          assert(nav.tap(240,423)==Action::None && nav.ui.menu==page.menu);
          assert(nav.tap(backX,backY)==Action::None && nav.ui.menu!=page.menu);
          break;
        case Menu::Port: case Menu::Password:{
          bool port=page.menu==Menu::Port;
          for(int y=day?390:358;y<(day?437:406);y++)
            for(int x=day?50:110;x<220;x++)assert(buffer[y*480+x]==background[y*480+x]);
          nav.address("192.168.0.1",8765);
          nav.ui.nets[0].open=true;
          assert(nav.tap(day?138:164,day?413:380)==Action::None && nav.ui.menu==page.menu);
          assert(nav.tap(backX,backY)==Action::None && nav.ui.menu==(port?Menu::Host:Menu::Networks));
          nav.open(page.menu);
          assert(nav.tap(day?342:316,day?413:380)==(port?Action::Address:Action::Join));
          break;
        }
        default: break;
      }
      if(day)assert((buffer[0]==0xffff)==(theme==Theme::White));
      if(theme==Theme::Night)assert(buffer[0]==0);
      if(theme==Theme::Mountain)assert(buffer[0]!=buffer[479*480]);
      assert(pixels.front()==0x1234 && pixels.back()==0x1234);
    }
    int tileY=day?166:168;
    for(int x:{day?70:110,day?180:200,day?300:280,day?410:370}){
      bool brightness=x<240;
      s.opts.brightness=65;s.opts.volume=0;
      assert(shortcuts.tap(x,tileY)==Action::None && s.menu==(brightness?Menu::Light:Menu::Sound));
      assert(s.opts.brightness==65 && s.opts.volume==0);
      assert(shortcuts.tap(240,levelY)==Action::Store);
      assert(s.opts.brightness==(brightness?50:65) && s.opts.volume==(brightness?0:50));
      assert(shortcuts.tap(240,423)==Action::None && s.menu==(brightness?Menu::Light:Menu::Sound));
      assert(shortcuts.tap(backX,backY)==Action::None && s.menu==Menu::Cover);
    }
    // Top-right Theme pill on Cover opens Themes directly and returns to Cover.
    assert(shortcuts.tap(themeButtonX(theme),themeButtonY(theme))==Action::None && s.menu==Menu::Themes);
    assert(shortcuts.back()==Action::None && s.menu==Menu::Cover);
    shortcuts.tap(240,day?381:349);
    assert(s.menu==Menu::Main);
    shortcuts.tap(200,menuCenter(theme,0));
    assert(s.menu==Menu::Light && shortcuts.back()==Action::None && s.menu==Menu::Main);
    shortcuts.back();
    assert(s.menu==Menu::Cover);
    shortcuts.tap(240,day?300:280);
    assert(s.menu==Menu::Main);
  }
  puts("PASS cover brightness and volume shortcuts, slider, back and main menu in all themes");
  auto themeCard=[](Theme current,Theme target){
    int idx=int(target);
    int pad=themeGridPad(current),top=themeGridTop(current),gap=themeGridGap(current);
    int cw=themeGridCardW(current),ch=themeGridCardH(current);
    return std::pair<int,int>{pad+(idx%2)*(cw+gap)+cw/2,top+(idx/2)*(ch+gap)+ch/2};
  };
  Controls c;
  c.open(Menu::Main);
  c.tap(themeButtonX(c.ui.theme),themeButtonY(c.ui.theme));
  auto firstCard=themeCard(c.ui.theme,Theme::Night);
  assert(c.ui.menu==Menu::Themes && c.tap(firstCard.first,firstCard.second)==Action::None);
  for(auto theme:{Theme::Mountain,Theme::White,Theme::Night,Theme::Dial}){
    auto pos=themeCard(c.ui.theme,theme);
    assert(c.tap(pos.first,pos.second)==Action::SaveTheme && c.requestedTheme==theme);
    assert(c.commitTheme(writeTheme(prefs,c.requestedTheme)) && !c.ui.error);
    auto again=themeCard(c.ui.theme,theme);
    assert(c.ui.theme==theme && readTheme(prefs)==theme && c.tap(again.first,again.second)==Action::None);
    if(theme==Theme::Dial)break;
    auto dialCard=themeCard(c.ui.theme,Theme::Dial);
    assert(c.tap(dialCard.first,dialCard.second)==Action::SaveTheme);
    Preferences::fail="theme1";
    assert(!c.commitTheme(writeTheme(prefs,c.requestedTheme)) && c.ui.error);
    assert(c.ui.theme==theme && readTheme(prefs)==theme);
    Preferences::fail="";
    assert(c.tap(240,424)==Action::None && c.ui.menu==Menu::Themes);
    c.tap(54,46);
    constexpr Menu rows[]={Menu::Light,Menu::Sound,Menu::Timeout,Menu::Desktop,Menu::Networks,Menu::More};
    for(int i=0;i<6;i++){
      assert(c.ui.menu==Menu::Main);
      c.tap(360,menuCenter(theme,i));
      assert(c.ui.menu==rows[i]);
      c.back();
    }
    c.tap(themeButtonX(theme),themeButtonY(theme));
    assert(c.ui.menu==Menu::Themes);
    using H=desk::Hardware;
    constexpr H parts[]={H::Cpu,H::Gpu,H::Memory,H::Network};
    for(int i=0;i<4;i++)
      assert(desk::navigateHardware(H::Overview,desk::Gesture::Tap,desk::metricY(i),theme)==parts[i]);
    desk::SessionBook book;
    desk::Summary data;
    for(int mask=0;mask<4;mask++){
      data.remaining[0]=mask&1?40:255;
      data.remaining[2]=mask&2?52:255;
      desk::SourceRows layout(data,sourceEnd(theme));
      for(int i=0;i<5;i++){
        book.navigate(data,desk::Gesture::Tap,240,layout.bottom[i]-1,sourceEnd(theme));
        assert(book.open() && book.card().source==i);
        book.close();
      }
    }

    std::vector<uint16_t> pixels(480*480+2,0x1234);
    auto buffer=pixels.data()+1;
    daylightUI::DayClock clock(buffer,theme);
    clock.draw(0,{});
    clock.hourly(0,{});
    clock.forecast(0,{});
    rongan::Weather w{};
    w.measured=1797645600;w.temp=-20;w.low=-26;w.high=-14;w.humidity=100;w.wind=215;
    w.sky=rongan::Sky::Storm;w.daylight=false;w.failed=true;
    w.days[0]={-26,-14,rongan::Sky::Storm,95,2};
    clock.draw(w.measured,w,{100});
    clock.hourly(w.measured,w);
    clock.forecast(w.measured,w);
    assert((buffer[0]==0xffff)==(theme==Theme::White));
    assert((buffer[0]==0)==(theme==Theme::Night));
    deviceui::Face face(buffer,theme);
    State cover;
    cover.theme=theme;
    auto colors=daylightUI::Canvas(buffer,theme).colors();
    for(int volume:{0,5,10,100}){
      cover.opts.volume=uint8_t(volume);
      face.draw(cover,{uint8_t(volume==10?94:volume)});
      assert(pixels.front()==0x1234 && pixels.back()==0x1234);
    }
    face.standby();
    for(int x:{60,119,121,358,360,420}){
      bool inside=x>=120 && x<360;
      assert((buffer[401*480+x]==colors.good)==inside);
      assert(desk::StartButton::contains(x,401,true)==inside);
      assert(desk::StartButton::contains(x,338,false)==inside);
    }
    assert(!desk::StartButton::contains(124,369,true) && !desk::StartButton::contains(124,306));
    assert(!desk::StartButton::contains(240,325,true) && desk::StartButton::contains(240,325));
    Controls day;
    day.ui.theme=theme;
    day.open(Menu::Timeout);
    day.tap(420,325);
    assert(day.ui.menu==Menu::Schedule && day.tap(420,413)==Action::SaveSchedule);
    day.tap(55,185);
    assert(day.ui.menu==Menu::StartTime);
    day.tap(54,152);
    assert(day.ui.digits[0]=='1');
    day.tap(45,45);
    assert(day.ui.menu==Menu::Schedule);
    day.open(Menu::Confirm);
    assert(day.tap(420,380)==Action::None && day.tap(420,413)==Action::Approve);
    desk::AssistantPanel talk;
    std::vector<uint8_t> storage(desk::AssistantPanel::storage);
    talk.attach(storage.data());
    assert(talk.display("正在回答","天气","今天晴天"));
    talk.draw(buffer,3000,true,false,{},theme);
    auto strip=talk.draw(buffer,0,true,true,{},theme);
    assert(strip.first>0 && strip.count<100);
    auto saved=pixels;
    talk.draw(buffer,0,true,false,{},theme);
    assert(saved==pixels);
    std::fill_n(buffer,480*480,uint16_t{});
    daylightUI::tintWave(buffer,480*480,theme);
    saved=pixels;
    std::fill_n(buffer+480*150,480*100,uint16_t{});
    daylightUI::tintWave(buffer+480*150,480*100,theme,150);
    assert(saved==pixels);
    face.standby();
    // Native microphone strokes and outer rings mirror about x=239.5.
    for(int row=144;row<222;row++)for(int x=200;x<240;x++)
      assert(buffer[row*480+x]==buffer[row*480+479-x]);
    assert(buffer[160*480+253]!=buffer[160*480+240]);
    face.listening({});
    voice::ListeningWave loud{{255,240,250,224,220,224,255,255,255,255,255}};
    face.listening(loud,true);
    auto partial=pixels;
    face.listening(loud);
    assert(partial==pixels && pixels.front()==0x1234 && pixels.back()==0x1234);
  }
  prefs.remove("theme1");
  puts("PASS theme picker, persistence, invalid records, save failure, day touch targets and partial redraw");
}

void appMicTests(){
  using K=voice::AppMic;
  K mic;
  uint32_t t=0xffffff00;
  mic.command(K::Renew,1,t);
  assert(!mic.takeStart(true,t));
  mic.command(K::Start,2,t);
  assert(!mic.takeStart(false,t) && !mic.takeStart(true,t));
  mic.command(K::Start,3,t);
  mic.command(K::Stop,4,t);
  assert(!mic.takeStart(true,t));
  mic.command(K::Start,5,t);
  assert(mic.takeStart(true,t)==5 && mic.active);
  mic.command(K::Renew,6,t+550);
  mic.command(K::Stop,5,t+580);
  assert(!mic.expired(t+900));
  mic.command(K::Renew,6,t+950);
  assert(mic.expired(t+1350));
  mic.command(K::Renew,7,t+1360);
  assert(mic.expired(t+1360));
  mic.stopped();
  mic.command(K::Renew,8,t+1400);
  assert(!mic.takeStart(true,t+1400));
  mic.command(K::Start,9,3000);
  assert(mic.takeStart(true,3000)==9);
  mic.command(K::Stop,10,3010);
  assert(mic.expired(3010));
  mic.stopped();
  mic.command(K::Start,11,4000);
  assert(mic.takeStart(true,4000)==11);
  for(unsigned i=1;i<600;i++) mic.command(K::Renew,i+11,4000+i*200);
  assert(!mic.expired(123999) && mic.expired(124000));
  struct Capture {
    std::vector<uint8_t> bytes;
    size_t writeSome(const uint8_t* p,size_t n){bytes.insert(bytes.end(),p,p+n);return n;}
  } out;
  voice::Stream<Capture> stream(out);
  assert(!stream.startAppMic(0) && stream.startAppMic(42));
  const char start[]=R"({"type":"deskhub-mic-start","id":42})";
  assert(out.bytes.size()==5+strlen(start) && !memcmp(out.bytes.data()+5,start,strlen(start)));
  out.bytes.clear();
  int16_t pcm[320]={};
  uint32_t peak=0;
  assert(stream.audio(pcm,160,peak,true) && out.bytes.size()==325 && out.bytes[0]==2);
  assert(stream.stop() && !stream.active());
  deviceui::State settingsState;
  for(auto m:{deviceui::Menu::Cover,deviceui::Menu::Main,deviceui::Menu::Light,deviceui::Menu::Sound,
              deviceui::Menu::Timeout,deviceui::Menu::More,deviceui::Menu::Wave,deviceui::Menu::Themes,
              deviceui::Menu::Desktop,deviceui::Menu::Networks,deviceui::Menu::Phone,deviceui::Menu::Assistant}){
    settingsState.menu=m;
    assert(!settingsState.editing());
  }
  for(auto m:{deviceui::Menu::Host,deviceui::Menu::Port,deviceui::Menu::Password,deviceui::Menu::Joining,
              deviceui::Menu::Schedule,deviceui::Menu::StartTime,deviceui::Menu::EndTime,
              deviceui::Menu::Pair,deviceui::Menu::Confirm}){
    settingsState.menu=m;
    assert(settingsState.editing());
  }
  puts("PASS application microphone busy, release, stale commands, timeout, 10 ms audio and local stop");
}

void rotationTests(){
  using R=desk::Rotation;
  struct FakeImu {
    int starts=0,enables=0,stops=0;
    bool ready=true, readable=true;
    float ax=0.41f;
    bool configure(){return ++starts>1;}
    bool enableAccelerometer(){return ++enables!=2;}
    bool disableAccelerometer(){++stops;return true;}
    bool getDataReady(){return ready;}
    bool getAccelerometer(float& x,float& y,float& z){
      x=ax; y=0; z=0.91f;
      return readable;
    }
  } imu;
  desk::MotionTracker<FakeImu> tracker(imu);
  uint32_t tick=0xfffffc00;
  auto poll=[&](uint32_t delta){tick+=delta;return tracker.poll(tick);};
  assert(!poll(0) && !poll(1999) && imu.starts==1 && imu.enables==0);
  assert(!poll(1) && imu.starts==2 && imu.enables==1);
  for(int i=0;i<7;i++){
    imu.ready=i%2==0;
    assert(poll(40)==(i==6)); // alternate stale and fresh readings at a shallow tilt
  }
  assert(tracker.orientation.current==R::Right);
  imu.ax=-0.41f;
  for(int i=0;i<5;i++) assert(!poll(40));
  tracker.sleep();
  tracker.sleep();
  assert(imu.stops==1 && !poll(40) && imu.enables==2); // failed wake
  assert(!poll(1999) && imu.starts==2 && !poll(1) && imu.starts==3);
  for(int i=0;i<6;i++) assert(poll(40)==(i==5));
  assert(tracker.orientation.current==R::Left);
  imu.readable=false;
  for(int i=0;i<24;i++) assert(!poll(40));
  assert(imu.stops==2 && !poll(1999) && imu.starts==3);
  imu.readable=true;
  imu.ax=0.41f;
  assert(!poll(1) && imu.starts==4);
  for(int i=0;i<6;i++) assert(poll(40)==(i==5));
  assert(tracker.orientation.current==R::Right);
  puts("PASS rotation startup, missed samples, failed wake and sensor recovery");

  desk::Orientation sensor;
  uint32_t now=0xffffff00;
  auto sample=[&](float x,float y,float z){
    now+=40;
    return sensor.sample(now,x,y,z);
  };
  for(int i=0;i<10;i++){
    assert(!sample(0.1f,0.1f,0.99f)); // flat
    assert(!sample(-0.68f,0.73f,0));   // diagonal
    assert(!sample(1.8f,0,0));         // impact
    assert(!sample(-1,0,0));           // transient
  }
  assert(sensor.current==R::Upright);
  for(int i=0;i<5;i++) assert(!sample(1,0,0));
  sensor.cancel();
  assert(!sample(1,0,0));
  now+=2000;
  struct Display {
    std::vector<uint16_t> image=std::vector<uint16_t>(480*480);
    void draw16bitRGBBitmap(int x,int y,uint16_t* data,int w,int h){
      assert(x>=0 && x+w<=480 && y>=0 && y+h<=480 && x%2==0 && w%2==0);
      for(int i=0;i<h;i++) memcpy(&image[(y+i)*480+x],data+i*w,w*2);
    }
  } display;
  std::vector<uint16_t> frame(480*480);
  for(unsigned i=0;i<frame.size();i++) frame[i]=uint16_t(i*397+37);
  for(auto r:{R::Right,R::Inverted,R::Left,R::Upright}){
    float x=r==R::Right?1.f:r==R::Left?-1.f:0.f;
    float y=r==R::Upright?1.f:r==R::Inverted?-1.f:0.f;
    for(int i=0;i<5;i++) assert(!sample(x,y,0));
    assert(sample(x,y,0) && sensor.current==r);
    for(int i=0;i<8;i++) assert(!sample(0,0,1) && sensor.current==r);
    for(bool partial:{false,true}){
      int first=partial?70:0, rows=partial?254:480;
      if(partial) for(int i=first*480;i<(first+rows)*480;i++) frame[i]^=0xffff;
      desk::sendRows(display,r,first,frame.data()+first*480,rows);
      for(int16_t py=0;py<480;py++) for(int16_t px=0;px<480;px++){
        int16_t u=px,v=py;
        desk::logicalPoint(r,u,v);
        assert(u>=0 && u<480 && v>=0 && v<480);
        assert(display.image[py*480+px]==frame[v*480+u]);
      }
      int corner=r==R::Right?479:r==R::Inverted?480*480-1:r==R::Left?479*480:0;
      assert(display.image[corner]==frame[0]);
    }
  }
  puts("PASS four orientations, flat/diagonal/shock rejection, debounce, full and partial refresh, inverse touch");
}

void slideTests(){
  using namespace desk::slide;
  using desk::Slide;
  struct DebugPort {
    bool connected=false;
    int space=0;
    unsigned writes=0;
    explicit operator bool() const {return connected;}
    int availableForWrite() const {return space;}
    void write(const uint8_t* data,int n){
      const char expected[]="Slide main submit=8 queue=5 draw=7 lcd=280 frames=6\n";
      assert(n<=space && n==sizeof(expected)-1 && !memcmp(data,expected,n));
      writes++;
    }
  } port;
  Timing timing{5,12,5};
  auto report=[&](){timing.report(port,"main",0xfffffff8u,0,292);};
  port.space=256;
  report();
  port.connected=true;
  port.space=0;
  for(int i=0;i<1000;i++) report();
  port.space=16;
  report();
  assert(port.writes==0);
  port.space=256;
  report();
  assert(port.writes==1);
  puts("PASS slide diagnostics skip disconnected, full and nearly full USB buffers; timing wraps");
  constexpr int pixels=width*rows;
  std::vector<uint16_t> a(pixels), b(pixels), output(pixels+2,0xdead);
  for(int i=0;i<pixels;i++){
    a[i]=uint16_t(i);
    b[i]=uint16_t(i+pixels);
  }
  assert(distance(0)==0 && distance(duration)==width && distance(duration+200)==width);
  assert(distance(duration/2)>width/2);
  for(uint32_t t=1;t<=duration;t++) assert(distance(t)>=distance(t-1));
  for(int offset=0;offset<=width;++offset){
    for(auto direction:{Slide::Left,Slide::Right}){
      compose(output.data()+1,a.data(),b.data(),direction,offset);
      assert(output.front()==0xdead && output.back()==0xdead);
      for(int i=0;i<pixels;i++){
        int x=i%width+(direction==Slide::Left?offset:-offset);
        int src=i/width*width+(x+width)%width;
        assert(output[i+1]==(x>=0 && x<width?a[src]:b[src]));
      }
    }
  }
  puts("PASS bidirectional slide, all offsets, strip bounds and easing");
  std::vector<uint16_t> from(width*height), to(width*height);
  for(int offset=0;offset<=height;offset++){
    for(auto direction:{Slide::Up,Slide::Down}){
      auto frame=bands(from.data(),to.data(),direction,offset);
      assert(frame.split>=0 && frame.split<=height);
      for(int y=0;y<height;y++){
        int src=y+(direction==Slide::Up?offset:-offset);
        auto* expected=(src>=0 && src<height?from.data():to.data())+((src+height)%height)*width;
        auto* actual=y<frame.split?frame.top+y*width:frame.bottom+(y-frame.split)*width;
        assert(actual==expected);
      }
    }
  }
  puts("PASS vertical slide, every row and offset");
}

void settingsSyncTests(){
  using namespace deviceui;
  SettingsSync link;
  State s;
  auto value=PublicSettings::from(s);
  assert(link.refresh(value,true) && !link.refresh(value,true));
  uint8_t theme[19]={2,0,42,0,0,1,1,0};
  int themes=0;
  auto save=[&](Theme t){ ++themes;return t==Theme::Mountain; };
  assert(link.applyTheme(theme,true,Theme::Night,save)==SettingsSync::Busy);
  assert(link.applyTheme(theme,false,Theme::White,save)==SettingsSync::Stale);
  theme[8]=1;
  assert(link.applyTheme(theme,false,Theme::Night,save)==SettingsSync::Invalid);
  theme[8]=0;theme[6]=4;
  assert(link.applyTheme(theme,false,Theme::Night,save)==SettingsSync::Invalid && !themes);
  theme[6]=2;
  assert(link.applyTheme(theme,false,Theme::Night,save)==SettingsSync::Storage);
  theme[6]=1;
  assert(link.applyTheme(theme,false,Theme::Night,save)==SettingsSync::Ok && themes==2);
  assert(!link.refresh(value,true) && link.revision==1);
  uint8_t frame[24]={7,0,0,0,19};
  memcpy(frame+5,link.report,19);
  frame[7]=42;
  frame[11]=0;
  frame[12]=75;
  desk::PanelReceiver rx;
  for(auto b:frame) assert(rx.feed(&b,1));
  assert(rx.requested && !rx.feed(frame,sizeof(frame)));
  int writes=0;
  auto persist=[&](PublicSettings::Group g,const PublicSettings& next){
    assert(g==PublicSettings::Display && next.options().brightness==75);
    writes++;
    value=next;
    return SettingsSync::Ok;
  };
  assert(link.apply(rx.request,true,persist)==SettingsSync::Busy && !writes);
  assert(link.apply(rx.request,false,persist)==SettingsSync::Ok && writes==1);
  assert(link.refresh(value,true));
  assert(link.apply(rx.request,false,persist)==SettingsSync::Stale && writes==1);
  rx.request[5]=2;
  rx.request[7]=0;
  assert(link.apply(rx.request,false,persist)==SettingsSync::Invalid);
  rx.request[7]=75;
  rx.request[14]=1;
  auto fail=[](PublicSettings::Group g,const PublicSettings& next){
    assert(g==PublicSettings::Plan && next.schedule().enabled);
    return SettingsSync::Storage;
  };
  assert(link.apply(rx.request,false,fail)==SettingsSync::Storage && link.report[14]==0);
  rx.request[12]=10;
  assert(link.apply(rx.request,false,persist)==SettingsSync::Invalid);
  rx.reset();
  uint8_t bad[5]={8,0,0,0,144};
  assert(!rx.feed(bad,5));
  rx.reset();
  uint8_t peer[70]={8,0,0,0,65,7};
  assert(rx.feed(peer,24) && !rx.pairSize && rx.feed(peer+24,46) && rx.pairSize==65 && rx.pairPacket[0]==7);
  rx.reset();
  for(uint8_t op=14;op<=15;op++){
    peer[5]=op;
    assert(rx.feed(peer,70) && rx.pairSize==65 && rx.pairPacket[0]==op);
    rx.reset();
  }
  uint8_t badSwitch[]={8,0,0,0,1,14};
  assert(!rx.feed(badSwitch,sizeof(badSwitch)));
  rx.reset();
  uint8_t encrypted[150]={8,0,0,0,145,2};
  assert(!rx.feed(encrypted,5) && !rx.pairSize);
  rx.reset();
  uint8_t oldPair[]={8,0,0,0,1,5};
  assert(!rx.feed(oldPair,sizeof(oldPair)) && !rx.pairSize);
  rx.reset();
  uint8_t assistantPair[]={8,0,0,0,1,6};
  assert(rx.feed(assistantPair,sizeof(assistantPair)) && rx.pairSize==1 && rx.pairPacket[0]==6);
  rx.reset();
  uint8_t cancelPair[]={8,0,0,0,1,3};
  assert(rx.feed(cancelPair,sizeof(cancelPair)) && rx.pairSize==1 && rx.pairPacket[0]==3);
  puts("PASS reject legacy network pairing and writes, allow assistant pairing and cancellation");
  Controls ctl;
  auto back=[&](Menu child,Menu parent){
    ctl.open(child);
    assert(ctl.back()==Action::None && ctl.ui.menu==parent);
  };
  back(Menu::Cover,Menu::Cover);
  back(Menu::Main,Menu::Cover);
  for(auto item:{Menu::Light,Menu::Sound,Menu::Timeout,Menu::Desktop,Menu::Networks,Menu::More})
    back(item,Menu::Main);
  back(Menu::Wave,Menu::More);
  back(Menu::Host,Menu::Desktop);
  back(Menu::Port,Menu::Host);
  back(Menu::Phone,Menu::Networks);
  ctl.open(Menu::Password);
  ctl.type(65,145);
  assert(ctl.ui.length==1 && ctl.back()==Action::None && ctl.ui.menu==Menu::Networks);
  assert(!ctl.ui.length && !ctl.password[0]);
  auto original=ctl.ui.schedule.start;
  ctl.ui.draft.start=original+1;
  back(Menu::StartTime,Menu::Schedule);
  back(Menu::EndTime,Menu::Schedule);
  back(Menu::Schedule,Menu::Timeout);
  assert(ctl.ui.schedule.start==original);
  ctl.open(Menu::Joining);
  assert(ctl.back()==Action::Cancel);
  ctl.open(Menu::Confirm);
  assert(ctl.back()==Action::Reject);
  ctl.open(Menu::Pair);
  assert(ctl.back()==Action::Reject);
  assert(ctl.tap(312,382)==Action::Reject);
  ctl.open(Menu::Confirm);
  assert(ctl.tap(240,230)==Action::None && ctl.tap(150,380)==Action::Reject && ctl.tap(310,380)==Action::Approve);
  std::vector<uint16_t> pixels(480*480+2,0xbeef);
  for(auto menu:{Menu::Pair,Menu::Confirm}){
    ctl.open(menu);
    strcpy_s(ctl.ui.pairing,"01234567");
    ctl.address("192.168.100.100",8765);
    Face(pixels.data()+1).draw(ctl.ui);
    assert(pixels.front()==0xbeef && pixels.back()==0xbeef);
  }
  puts("PASS settings, fragments, revision conflict, busy, storage failure, assistant pairing frames and physical confirmation");
}

void localTests() {
  {
    Sink sink;
    voice::Stream<Sink> wire(sink);
    voice::AssistantVad gate;
    using V=voice::AssistantVad;
    uint32_t level=0;
    int16_t block[320]{};
    auto push=[&](int amplitude){
      for(int i=0;i<320;i++) block[i]=int16_t(300+(i%4<2?amplitude:-amplitude));
      return gate.push(wire,block,level);
    };
    for(int i=0;i<400;i++) assert(push(40)==V::Listening);
    for(auto sample:gate.waveform().level) assert(!sample);
    for(int i=0;i<5;i++) assert(push(240)==V::Listening);
    assert(gate.waveform().level[0]>60 && !gate.waveform().level[1]);
    for(int i=0;i<10;i++) assert(push(40)==V::Listening);
    assert(push(10000)==V::Listening && push(0)==V::Listening && sink.allowance==100000);
    for(int i=0;i<20;i++) assert(push(2000)==V::Listening);
    assert(wire.active() && level==10300);
    assert(gate.waveform().level[0]>220);
    for(int i=0;i<45;i++) assert(push(20)==V::Listening);
    assert(push(20)==V::Finished && !wire.active());
    gate.reset();
    for(auto sample:gate.waveform().level) assert(!sample);
    for(int i=0;i<60;i++) assert(push(500)==V::Listening && !wire.active());
    for(int i=0;i<20;i++) assert(push(3000)==V::Listening);
    for(int i=0;i<63;i++) assert(push(500)==V::Listening);
    assert(push(500)==V::Finished && !wire.active());
    gate.reset();
    for(int i=0;i<60;i++) assert(push(500)==V::Listening);
    for(int i=0;i<1479;i++) assert(push(3000)==V::Listening);
    assert(push(3000)==V::Finished && !wire.active());
    gate.reset();
    sink.allowance=0;
    for(int i=0;i<11;i++) assert(push(0)==V::Listening);
    for(int i=0;i<11;i++) assert(push(3000)==V::Listening);
    assert(push(3000)==V::Failed && !wire.active());
    puts("PASS local speech onset, silence, DC, steady noise, tail, duration cap and link failure");
  }
  settingsSyncTests();
  slideTests();
  appMicTests();
  rotationTests();
  DeviceStateMachine states;
  assert(!states.CanTransitionTo(kDeviceStateLocalInput));
  assert(states.TransitionTo(kDeviceStateStarting));
  assert(states.TransitionTo(kDeviceStateActivating));
  assert(!states.TransitionTo(kDeviceStateLocalInput));
  assert(states.TransitionTo(kDeviceStateIdle));
  assert(states.TransitionTo(kDeviceStateLocalInput));
  assert(!states.TransitionTo(kDeviceStateConnecting));
  assert(!states.TransitionTo(kDeviceStateListening));
  assert(!states.TransitionTo(kDeviceStateSpeaking));
  assert(states.TransitionTo(kDeviceStateIdle));
  assert(states.TransitionTo(kDeviceStateConnecting));
  assert(!states.TransitionTo(kDeviceStateLocalInput));
  assert(states.TransitionTo(kDeviceStateListening));
  assert(!states.TransitionTo(kDeviceStateLocalInput));
  assert(states.TransitionTo(kDeviceStateSpeaking));
  assert(!states.TransitionTo(kDeviceStateLocalInput));
  assert(states.TransitionTo(kDeviceStateIdle));
  assert(states.TransitionTo(kDeviceStateLocalInput));
  assert(states.TransitionTo(kDeviceStateIdle));
  puts("PASS XiaoZhi standby, PC capture, AI conversation, mutual exclusion, restoration");
  s3voice::Endpoint ep;
  assert(ep.Parse("192.168.0.106",ep) && ep.host==0xc0a8006a && ep.port==8765);
  assert(ep.Parse("10.0.0.1:65535",ep) && ep.host==0x0a000001 && ep.port==65535);
  for (auto input: {"", "010.0.1.2", "192.168.0", "127.0.0.1", "239.1.2.3", "256.1.2.3",
                    "1.2.3.4:", "1.2.3.4:0", "1.2.3.4:65536", "1.2.3.4:77a", "1.2.3.4.5"})
    assert(!ep.Parse(input,ep) && ep.host==0x0a000001 && ep.port==65535);
  puts("PASS IPv4, default/custom port, invalid PC addresses");
  using K=voice::Key;
  K key;
  assert(key.poll(true,0)==K::None && key.poll(true,50)==K::None && !key.ready());
  key.poll(false,60);
  assert(key.poll(false,80)==K::None && key.ready());
  assert(key.poll(true,81)==K::None && key.poll(false,90)==K::None);
  key.poll(true,99);
  assert(key.poll(true,120)==K::Press && key.poll(true,999)==K::None);
  key.poll(false,1000);
  assert(key.poll(true,1010)==K::None);
  key.poll(false,1013);
  assert(key.poll(false,1033)==K::Release && key.poll(false,1111)==K::None);
  key=K{};
  key.poll(false,0xfffffff8u);
  assert(key.poll(false,13)==K::None && key.ready());
  using D=voice::Dictation;
  key.poll(true,20);
  assert(key.poll(true,39)==K::Press);
  key.poll(false,50,D::releaseMs);
  assert(key.poll(false,100,D::releaseMs)==K::None);
  assert(key.poll(true,102)==K::None);
  key.poll(false,120,D::releaseMs);
  assert(key.poll(false,175,D::releaseMs)==K::Release);
  D touchInput;
  assert(touchInput.input(K::None,true)==K::Press && touchInput.byTouch && touchInput.recording);
  assert(touchInput.input(K::None,false)==K::None && touchInput.recording);
  assert(touchInput.input(K::None,true)==K::Release);
  touchInput.stopped();
  assert(!touchInput.recording && !touchInput.byTouch);
  assert(touchInput.input(K::Press,true)==K::Press && !touchInput.byTouch);
  assert(touchInput.input(K::None,true)==K::None && touchInput.input(K::Release,false)==K::Release);
  touchInput.stopped();
  assert(touchInput.input(K::None,true)==K::Press && touchInput.input(K::Press,false)==K::Release);
  touchInput.stopped();
  assert(touchInput.input(K::Release,false)==K::None);
  assert(touchInput.input(K::None,true)==K::Press && touchInput.interrupt(50));
  assert(!touchInput.byTouch && !touchInput.recording && touchInput.input(K::None,false)==K::None);
  puts("PASS tap dictation toggles, key precedence, manual stop and disconnect");
  D hold;
  assert(!hold.interrupt(120));
  hold.recording=true;
  assert(hold.interrupt(0xffffff00u) && !hold.recording);
  assert(!hold.cleared(false,800) && !hold.cleared(true,1500));
  assert(!hold.cleared(false,1540) && hold.cleared(false,1555));
  voice::Greeting g;
  assert(!g.feed(2) && !g.accepted());
  g={};
  assert(g.feed(1) && g.feed(0) && !g.feed(1) && !g.accepted());
  g={};
  assert(g.feed(1) && !g.accepted());
  Sink failing;
  voice::Stream<Sink> stream(failing);
  int16_t stereo[1280]{};
  uint32_t peak=0;
  assert(!stream.audio(stereo,1,peak) && stream.start() && !stream.start());
  hold.recording=true;
  failing.allowance=2;
  assert(!stream.audio(stereo,640,peak) && !stream.active() && !stream.stop());
  assert(hold.interrupt(5000) && !hold.cleared(true,7000));
  assert(hold.cleared(false,7060) && !hold.recording);
  failing.allowance=100;
  assert(stream.start());
  stereo[0]=stereo[1]=-32768;
  assert(stream.audio(stereo,1,peak) && peak==32768);
  failing.allowance=0;
  assert(!stream.stop() && !stream.active());
  failing.allowance=100;
  int16_t mic[]={-1234,456,-2345,0};
  peak=0;
  assert(!stream.mono(mic,4,peak) && stream.start());
  assert(stream.mono(mic,4,peak) && peak==2345 && stream.stop());
  puts("PASS key debounce, hold across reconnect, timer wrap, bad handshake, write failures");
}

void testIndependent(){
  pcLink::Retry r;
  uint32_t now=0xffffff00;
  assert(r.due(now));
  for(auto wait:{2000u,4000u,8000u,16000u,30000u,30000u}){
    r.failed(now);
    assert(!r.due(now+wait-1) && r.due(now+wait));
    now+=wait;
  }
  r.disconnected(now,now-10000);
  assert(r.wait==2000);
  r.reset();
  assert(r.due(now));
  using pcLink::mayDial;
  assert(mayDial(true,true,false,false,false));
  assert(!mayDial(false,true,false,false,false));
  assert(!mayDial(true,false,false,false,false));
  assert(!mayDial(true,true,false,true,false));
  assert(!mayDial(true,true,false,false,true));
  assert(!mayDial(true,true,true,false,false));
  puts("PASS Wi-Fi only, PC disabled, touch and voice priority, backoff and clock wrap");

  using S=desk::Surface;using G=desk::Gesture;
  desk::TouchGesture touch;
  assert(touch.sample(S::Clock,10,1,301,240)==G::None);
  assert(touch.sample(S::Clock,40,1,200,240)==G::Left);
  touch.expire(199);assert(touch.touching());
  touch.expire(200);assert(!touch.touching());
  assert(touch.sample(S::Settings,210,1,180,240)==G::None);
  assert(touch.sample(S::Settings,245,1,300,240)==G::Right);
  touch.expire(999);
  assert(touch.sample(S::Settings,1010,1,320,380)==G::None);
  touch.expire(1510);
  assert(!touch.touching() && touch.sample(S::Settings,1511,0,0,0)==G::None);
  puts("PASS lost lift recovery accepts the next swipe without a phantom tap");

  std::vector<uint16_t> clock(480*480),frame(clock.size());
  rongan::ClockFace(clock.data()).draw(1797574500,{});
  std::vector<uint16_t> completed(clock.size());
  desk::drawRim(completed.data(),waves::shade(0x67f9,56));
  auto check=[&](bool notice=false){
    const auto& expected=notice?completed:clock;
    int tested=0;
    for(int y=0;y<480;y++) for(int x=0;x<480;x++){
      int sq=(x-240)*(x-240)+(y-240)*(y-240);
      if(sq>=226*226 && sq<=230*230 && clock[y*480+x]){
        assert(frame[y*480+x]==expected[y*480+x]); ++tested;
      }
    }
    assert(tested>4000);
  };
  rongan::ClockFace(frame.data()).drawHourly(1797574500,{});check();
  rongan::ClockFace(frame.data()).drawForecast(1797574500,{});check();
  deviceui::State dialState;dialState.theme=deviceui::Theme::Dial;
  deviceui::Face(frame.data(),deviceui::Theme::Dial).draw(dialState);check();
  deviceui::Face(frame.data(),deviceui::Theme::Dial).standby();check();
  deviceui::Face(frame.data(),deviceui::Theme::Dial).interrupted();check();
  deviceui::Face(frame.data(),deviceui::Theme::Dial).launch(6);check();
  desk::AssistantPanel p;
  p.onDemand(malloc);assert(p.display("正在听"));
  p.draw(frame.data(),1800,true,false,{},deviceui::Theme::Dial);check();
  p.display("正在播放","你好","天气不错");p.draw(frame.data(),2000,true,false,{},deviceui::Theme::Dial);check();p.reset();
  desk::MonitorFace monitor(frame.data(),deviceui::Theme::Dial);
  monitor.draw({},true);check();
  monitor.draw({},false);check();
  desk::Face ai(frame.data(),deviceui::Theme::Dial);
  desk::Summary summary{};
  ai.draw(summary,true);check();
  for(auto& source:summary.sources){
    source.finished=1;
    ai.draw(summary,true);check(true);
    bool mintText=false;
    for(int y=125;y<177;y++) for(int x=240;x<330;x++)
      if(frame[y*480+x]==0x67f9) mintText=true;
    assert(mintText);
  }
  ai.draw(summary,false);check();
  desk::SessionBook sessions;
  desk::SessionCard card;
  card.index=1;
  ai.detail({},card,sessions);check();
  card.count=2;card.number=1;
  for(int state=0;state<10;state++){
    card.state=uint8_t(state);
    ai.detail({},card,sessions);check();
  }
  puts("PASS AI completion rims use dim mint and revert to the shared clock rim outside notices");
}

void testPanels(){
  using namespace waves;
  assert(valid(255)==Halo && valid(Count)==Halo);
  assert(shade(white,256)==white && shade(white,0)==0);
  assert((shade(0xf800,130)&0x07ff)==0);
  std::vector<std::vector<uint16_t>> idle;
  for(unsigned id=0;id<Count;id++){
    const auto style=valid(uint8_t(id));
    assert(unsigned(style)==id);
    Panel incremental,full;
    std::vector<uint16_t> a(width*height),b(width*height),lcd(width*height);
    incremental.attach(a.data());
    full.attach(b.data());
    incremental.draw(style,false,0,0,0,true,true);
    for(const auto& other:idle) assert(a!=other);
    idle.push_back(a);
    auto span=[&](int limit){
      int top=height,bottom=0;
      for(int y=0;y<limit;y++) for(int x=0;x<width;x++) if(a[y*width+x]){
        if(y<top) top=y;
        bottom=y;
      }
      return bottom-top;
    };
    const int limit=style==Bars?334:374;
    const int idleSpan=span(limit);
    incremental.draw(style,true,0,0,0,true,true);
    const int quietSpan=span(limit);
    incremental.draw(style,true,0,2900,80,false,false);
    incremental.draw(style,true,0,2900,240,false,false);
    const int loudSpan=span(limit);
    assert(idleSpan>150 && quietSpan>=14 && loudSpan>=quietSpan+100);
    for(unsigned i=0;i<52;++i){
      uint32_t ms=0xfffffc00u+i*80;
      unsigned seconds=i*80/1000;
      uint32_t peak=i%10<4?32768u:0u;
      bool refresh=!i || seconds!=(i-1)*80/1000;
      incremental.draw(style,true,seconds,peak,ms,!i,refresh);
      full.draw(style,true,seconds,peak,ms,!i,true);
      assert(incremental.first>=0 && incremental.first+incremental.rows<=height);
      assert(!(incremental.first%2) && !(incremental.rows%2));
      memcpy(lcd.data()+incremental.first*width,incremental.region(),incremental.rows*width*2);
      assert(lcd==b);
    }
    incremental.draw(style,false,0,0,0,true,true);
    assert(a==idle.back());
  }
  puts("PASS five styles, full/partial RGB565 consistency, rollover, idle restoration");
}

void testSummary(){
  desk::Receiver rx;
  uint8_t frame[]={3,0,0,0,14,1,7,1,1,0,0,1,0,1,0,2,0,0,2};
  assert(rx.feed(frame,7) && !rx.changed);
  assert(rx.feed(frame+7,12) && rx.changed);
  auto s=rx.take();
  assert(s.online && s.done()==2 && s.active()==2 && s.unread==7);
  desk::Display display;
  display.update(s);
  assert(!display.tick(100,false) && !display.tick(12000,false));
  assert(display.tick(0xfffffff0,true) && display.tick(30,true));
  assert(!display.tick(8000,true) && !display.status.done());
  assert(rx.feed(frame,19) && rx.feed(frame,19) && rx.take().done()==4);
  frame[4]=255;
  assert(!rx.feed(frame,19));
  puts("PASS AI frame fragmentation, deferred alerts, timer wrap, coalescing and length validation");
}

void panelKeyTests(){
  boardKeys::BootKey boot;
  // Held during boot and a bouncing edge must not count as a short press.
  assert(!boot.sample(true,0) && !boot.sample(true,100));
  assert(!boot.sample(false,120) && !boot.sample(false,140));
  assert(!boot.sample(true,150) && !boot.sample(false,160) && !boot.sample(false,190));
  auto press=[&](uint32_t start,uint32_t duration){
    assert(!boot.sample(true,start) && !boot.sample(true,start+20));
    assert(!boot.sample(false,start+duration));
    bool clicked=boot.sample(false,start+duration+20);
    assert(!boot.sample(false,start+duration+40));
    return clicked;
  };
  assert(press(200,100) && !press(400,800) && press(0xfffffff0,90));

  assert(!boot.sample(true,3000) && !boot.sample(true,3020) && !boot.launch);
  assert(!boot.sample(true,3820) && boot.launch);
  boot.launch=false;
  assert(!boot.sample(true,4820) && !boot.launch);
  assert(!boot.sample(false,4900) && !boot.sample(false,4920));
  struct Pmu {
    int id=0x4a,enabled=0xa0,flags=0x8c,writes=0;
    bool fail=false;
    int readReg(uint8_t reg){
      if(reg==0x03) return id;
      if(reg==0x41) return enabled;
      assert(reg==0x49);
      return flags;
    }
    bool writeReg(uint8_t reg,uint8_t value){
      ++writes;
      if(fail) return false;
      if(reg==0x41) enabled=value;
      else{assert(reg==0x49 && value==0x08);flags&=~value;}
      return true;
    }
  } bus;
  struct Gauge {
    int id=0x4a,status=8,mode=0x40,level=73,ichg=0x48,reads=0,writes=0;
    int readReg(uint8_t reg){
      ++reads;
      if(reg==3) return id;
      if(reg==0) return status;
      if(reg==1) return mode;
      if(reg==0x62) return ichg;
      assert(reg==0xa4);
      return level;
    }
    bool writeReg(uint8_t reg,uint8_t value){
      assert(reg==0x62);
      ++writes;
      ichg=value;
      return true;
    }
  } gauge;
  using Meter=boardKeys::BatteryMeter;
  assert(Meter::setChargeCurrent(gauge,0x09) && gauge.ichg==0x49 && gauge.writes==1);
  assert(Meter::setChargeCurrent(gauge,0x09) && gauge.writes==1);
  assert(!Meter::setChargeCurrent(gauge,0x20));
  gauge.reads=0;
  Meter meter;
  desk::Battery powerLevel;
  assert(meter.poll(gauge,0xfffffff0,powerLevel) && powerLevel.raw==73);
  assert(!meter.poll(gauge,100,powerLevel) && gauge.reads==4);
  gauge.mode=0x22;
  assert(meter.poll(gauge,5000,powerLevel) && powerLevel.percent()==73 && powerLevel.charging());
  assert(!meter.poll(gauge,10000,powerLevel));
  for(int i=0;i<=100;i++){
    gauge.level=i;
    gauge.mode=0;
    auto value=Meter::read(gauge);
    assert(value.valid() && !value.charging() && value.percent()==unsigned(i));
    assert(value.color()==(i<=10?0xfb4a:i<=20?0xfe49:0xaff6));
  }
  for(int bad:{-1,101,255}){
    gauge.level=bad;
    assert(Meter::read(gauge).raw==desk::Battery::unknown);
  }
  gauge.level=45;gauge.status=0;
  assert(Meter::read(gauge).raw==desk::Battery::absent);
  gauge.status=-1;
  assert(!Meter::read(gauge).valid());
  gauge.status=8;gauge.mode=-1;
  assert(!Meter::read(gauge).valid());
  gauge.mode=0;gauge.id=0;
  assert(!Meter::read(gauge).valid());
  puts("PASS AXP2101 charging, idle, battery removal, low levels, I2C errors and polling wrap");
  boardKeys::PowerKey power;
  bus.id=-1;
  assert(!power.begin(bus,0) && !bus.writes);
  bus.id=0x4a;
  assert(!power.poll(bus,3000) && bus.enabled==0xa8 && bus.flags==0x84);
  assert(!power.poll(bus,3050)); // Long press and an unrelated interrupt.
  bus.flags|=8;
  bus.fail=true;
  assert(!power.poll(bus,3100));
  bus.fail=false;
  assert(power.poll(bus,3150) && !power.poll(bus,3200) && bus.flags==0x84);

  deviceui::Timer timer;
  deviceui::Options always;
  timer.toggle(10);
  assert(timer.update(11,always,false) && timer.update(12,always,true));
  assert(timer.update(13,always,false,true) && timer.update(14,always,false,false));
  timer.toggle(15);
  assert(!timer.update(16,always,false));
  assert(timer.update(17,always,false,true));
  timer.toggle(20);
  assert(!timer.update(30019,always,false,true) && timer.update(30020,always,false,true));
  timer.activity(30021);
  assert(!timer.update(30022,always,false,true));
  timer.toggle(30023);
  timer.activity(30024);
  assert(!timer.update(30025,always,false,true));
  power::Policy pm;
  assert(!pm.sleeping() && pm.loopDelayMs(false)==3 && pm.batteryIntervalMs()==5000 && pm.powerKeyIntervalMs()==50);
  // Wait for the display task to finish DISPOFF + SLPIN before dropping clocks.
  assert(!pm.update(true,false,false,false) && pm.mode==power::Mode::Active);
  assert(pm.update(true,false,false,true) && pm.mode==power::Mode::OnlineSleep);
  assert(pm.sleeping() && !pm.deep() && pm.loopDelayMs(false)==35 && pm.batteryIntervalMs()==60000 && pm.powerKeyIntervalMs()==120);
  // Scheduled blackout stays in OnlineSleep while DeskHub is online so voice input still wakes.
  assert(!pm.update(true,true,false,true,true) && pm.mode==power::Mode::OnlineSleep && !pm.deep());
  // Once DeskHub goes offline during scheduled blackout, upgrade to DeepSleep.
  assert(pm.update(true,true,false,true,false) && pm.mode==power::Mode::DeepSleep && pm.deep());
  // Any busy condition (chime, touch, dictation) wakes immediately to Active.
  assert(pm.update(true,true,true,true) && pm.mode==power::Mode::Active && !pm.sleeping());
  assert(pm.update(true,true,false,true) && pm.mode==power::Mode::DeepSleep);
  assert(pm.update(false,false,false,false) && pm.mode==power::Mode::Active);
  puts("PASS BOOT debounce, long hold and rollover, AXP2101 selective IRQ handling, manual sleep, wake and two-stage power policy");
}

void testAiIcons(bool preview){
  const int size=480*480;
  std::vector<uint16_t> canvas(size+2,0x1234);
  auto* pixels=canvas.data()+1;
  desk::Face face(pixels);
  desk::Summary data;
  data.online=true;
  data.unread=255;
  auto save=[&](const char* file,bool alert){
    face.draw(data,alert);
    assert(canvas.front()==0x1234 && canvas.back()==0x1234);
    if(!preview) return;
    FILE* out=nullptr;
    assert(fopen_s(&out,file,"wb")==0);
    assert(fwrite(pixels,sizeof(uint16_t),size,out)==size);
    fclose(out);
  };
  auto checkIcon=[&](int id,int x,int y){
    // Compare horizontal scan lines above the status badge with the source.
    for(int j=-8;j<=0;j++)
      assert(!memcmp(pixels+(y+j)*480+x-20,desk::icons[id]+(20+j)*40,40*sizeof(uint16_t)));
  };
  for(int i=0;i<5;i++) data.sources[i]={uint8_t(i),0,0,0};
  save("build/ai-idle.rgb",false);
  for(int i=0;i<5;i++){
    checkIcon(i,96,82+(308*i/5+308*(i+1)/5)/2);
    for(int j=0;j<i;j++) assert(memcmp(desk::icons[i],desk::icons[j],sizeof(desk::icons[i])));
  }
  data.sources[2].finished=1;
  save("build/ai-orca.rgb",true);
  checkIcon(2,203,286);
  for(auto& s:data.sources) s={1,255,255,255};
  for(auto& value:data.remaining) value=100;
  save("build/ai-busy.rgb",false);
  save("build/ai-batch.rgb",true);
  for(int i=0;i<5;i++) checkIcon(i,126,198+44*i);
  for(auto theme:{deviceui::Theme::Night,deviceui::Theme::Mountain,deviceui::Theme::White,deviceui::Theme::Dial}){
    std::vector<uint16_t> background(size,0);
    if(deviceui::light(theme))daylightUI::Canvas(background.data(),theme).background(daylightUI::Scene::wave);
    desk::Face(pixels,theme).draw(data,true);
    int x=deviceui::light(theme)?64:126;
    for(int i=0;i<5;i++){
      int y=198+44*i;
      checkIcon(i,x,y);
      for(int dx:{-20,19})for(int dy:{-20,19}){
        int corner=(y+dy)*480+x+dx;
        assert(pixels[corner]==background[corner]);
      }
      // Pixel (2,2) is on the antialiased arc of a 9 px radius.
      int edge=(y-18)*480+x-18;
      assert(pixels[edge]==waves::mix(background[edge],desk::icons[i][82],(361-338)*256/72));
    }
    assert(canvas.front()==0x1234 && canvas.back()==0x1234);
  }
  puts("PASS rounded source icons in status, single and grouped notices");
}

void testMonitorIcons(bool preview){
  using desk::MetricIcon;
  std::vector<uint16_t> canvas(480*480+2,0x1234);
  auto* pixels=canvas.data()+1;
  desk::MonitorFace face(pixels);
  desk::Metrics data;
  auto draw=[&](bool fresh,const char* name){
    face.draw(data,fresh);
    assert(canvas.front()==0x1234 && canvas.back()==0x1234);
    if(!preview || !name) return;
    FILE* out=nullptr;
    assert(fopen_s(&out,name,"wb")==0 && fwrite(pixels,2,480*480,out)==480*480);
    fclose(out);
  };
  auto check=[&](MetricIcon id,int cx,int cy,uint16_t color){
    const auto* sprite=desk::metricSprites[unsigned(id)];
    int side=sprite[1], solid=0;
    for(int y=0;y<side;y++) for(int x=0;x<side;x++){
      int i=y*side+x;
      auto v=desk::metricInk[sprite[0]+i/2];
      if((i%2?v&15:v>>4)==15){
        assert(pixels[(cy-side/2+y)*480+cx-side/2+x]==color);
        solid++;
      }
    }
    assert(solid>=8);
  };
  draw(false,"build/system-wait.rgb");
  check(MetricIcon::Activity,195,57,0xfe49);
  data.cpuTemp=581; data.gpuTemp=643; data.watts=497;
  data.load[0]=0; data.load[1]=500; data.load[2]=1000;
  draw(true,nullptr);
  check(MetricIcon::Activity,173,57,0x67f9);
  check(MetricIcon::Cpu,91,122,0x67f9);
  check(MetricIcon::Memory,91,196,0xc43f);
  check(MetricIcon::Gpu,91,270,0x65bf);
  check(MetricIcon::Thermometer,200,110,0xb61b);
  check(MetricIcon::Power,274,110,0xb61b);
  check(MetricIcon::Thermometer,235,258,0xb61b);
  check(MetricIcon::Download,137,343,0x65bf);
  check(MetricIcon::Upload,293,343,0x67f9);
  assert(pixels[137*480+131]!=0x67f9 && pixels[285*480+220]==0x65bf &&
         pixels[285*480+310]!=0x65bf && pixels[211*480+397]==0xc43f);
  for(auto& value:data.load) value=1000;
  data.cpuTemp=1000; data.watts=3250; data.gpuTemp=999;
  data.used=data.total=128*1024; data.up=1047552; data.down=128*1024*1024;
  draw(true,"build/system-full.rgb");
  check(MetricIcon::Thermometer,197,110,0xb61b);
  check(MetricIcon::Power,265,110,0xb61b);
  data.cpuTemp=data.gpuTemp=2000; data.watts=65534;
  data.used=data.total=data.up=data.down=0xfffffffeU;
  draw(true,"build/system-max.rgb");
  puts("PASS hardware, activity and network icons, zero/half/full bars and maximum metrics");
}

void testSettings(bool preview){
  using namespace deviceui;
  Controls c;
  auto& s=c.ui;
  s.theme=Theme::Dial;
  c.address("192.168.1.100",8765);
  s.wifi=s.pc=true;
  std::vector<uint16_t> frame(480*480+2,0xdef0);
  auto saveFrame=[&](const char* name){
    assert(frame.front()==0xdef0 && frame.back()==0xdef0);
    if(!preview) return;
    FILE* f;char file[120];
    sprintf_s(file,"build/settings-%s.rgb",name);
    assert(!fopen_s(&f,file,"wb"));
    assert(fwrite(frame.data()+1,2,480*480,f)==480*480);fclose(f);
  };
  auto draw=[&](const char* name){
    Face(frame.data()+1,Theme::Dial).draw(s,{},c.passwordLine());
    saveFrame(name);
  };
  auto micHeight=[&](int cy,uint16_t color){
    int top=480,bottom=0;
    for(int y=cy-42;y<cy+42;y++) for(int x=198;x<282;x++){
      if(frame[1+480*y+x]!=color) continue;
      if(y<top) top=y;
      bottom=y;
    }
    return bottom-top+1;
  };
  Face(frame.data()+1,Theme::Dial).standby();saveFrame("standby");
  const int micSize=micHeight(196,0x67f9);
  Face(frame.data()+1,Theme::Dial).interrupted();saveFrame("interrupted");
  assert(micSize>=60 && micHeight(159,0xfda9)==micSize);
  waves::Panel rec;
  rec.attach(frame.data()+1);
  rec.draw(waves::Halo,true,4,300,4000,true,true);
  saveFrame("dictation");
  for(auto theme:{Theme::Night,Theme::Mountain,Theme::White,Theme::Dial}){
    for(int i=0;i<waves::Count;i++){
      rec.draw(waves::Style(i),true,4,900,4000,true,true,false);
      daylightUI::tintWave(rec.framebuffer(),480*480,theme);
      Face(rec.framebuffer(),theme).dictationButton(true,4);
      auto* button=rec.framebuffer()+480*desk::DictationButton::top;
      auto* center=button+480*(desk::DictationButton::height/2);
      assert(center[121]==center[358] && center[121]!=center[119] && center[358]!=center[360]);
      std::vector<uint16_t> saved(button,button+480*desk::DictationButton::height);
      rec.draw(waves::Style(i),true,4,1600,4080,false,false,false);
      daylightUI::tintWave(rec.region(),rec.rows*480,theme,rec.first);
      assert(rec.first+rec.rows<=desk::DictationButton::top && std::equal(saved.begin(),saved.end(),button));
    }
  }
  puts("PASS stop button survives partial waveform updates in all themes");
  c.open(Menu::Pair);
  draw("pair-wait");
  strcpy_s(s.pairing,"01234567");
  draw("pair-ai");
  s.pairing[0]=0;
  c.open(Menu::Confirm);
  draw("confirm-ai");
  c.open(Menu::Cover);
  draw("cover");
  assert(c.swipeUp()==Action::None && s.menu==Menu::Main);
  assert(c.swipeUp()==Action::None && s.menu==Menu::Main);
  assert(c.back()==Action::None && s.menu==Menu::Cover);
  c.tap(240,349);assert(s.menu==Menu::Main);draw("main");
  for(int y=400;y<=440;y++) for(int x=180;x<=300;x++) assert(!frame[1+480*y+x]);
  for(int x:{150,201,260,340}) assert(c.tap(x,423)==Action::None && s.menu==Menu::Main);
  c.tap(220,menuCenter(Theme::Dial,0));c.tap(406,levelY);assert(s.opts.brightness==100);
  draw("light");c.tap(74,levelY);assert(s.opts.brightness==5);
  c.tap(nightBackX,nightBackY);assert(s.menu==Menu::Main);
  c.tap(200,menuCenter(Theme::Dial,1));assert(c.tap(240,levelY)==Action::Store && s.opts.volume==50);
  assert(c.tap(240,360)==Action::Preview && s.opts.volume==50);
  s.opts.volume=0;
  assert(c.tap(240,360)==Action::Preview && s.opts.volume==0);
  s.opts.volume=50;
  draw("sound");
  c.tap(nightBackX,nightBackY);c.tap(200,menuCenter(Theme::Dial,2));c.tap(320,127);draw("timeout");assert(s.opts.timeout==1);
  c.timer.activity(0xffffff00);
  assert(!c.timer.update(14743,s.opts,false) && c.timer.update(14744,s.opts,false));
  assert(!c.timer.update(14745,s.opts,true));
  // Exercise the real hit boxes, including replacement, backspace and cancel.
  c.tap(320,325);assert(s.menu==Menu::Schedule && !s.draft.enabled);
  c.tap(300,119);draw("schedule-sync");
  s.clockReady=true;
  draw("schedule");
  assert(c.tap(315,380)==Action::SaveSchedule && !s.schedule.enabled);
  s.schedule=s.draft;c.open(Menu::Timeout);
  draw("scheduled");
  c.tap(320,325);c.tap(230,185);assert(s.menu==Menu::StartTime);
  auto typeTime=[&](const char* digits){
    for(;*digits;digits++){
      int k=*digits=='0'?10:*digits-'1';
      c.tap(144+k%3*96,152+k/3*56);
    }
  };
  typeTime("2400");c.tap(316,382);
  assert(s.error && s.menu==Menu::StartTime);
  typeTime("2260");c.tap(316,382);assert(s.error);
  typeTime("2231");c.tap(336,320);typeTime("0");draw("schedule-time");
  c.tap(316,382);assert(s.menu==Menu::Schedule && s.draft.start==1350);
  c.tap(230,252);typeTime("2230");c.tap(316,382);
  assert(c.tap(316,380)==Action::None && s.error && !s.draft.valid());
  c.tap(230,252);typeTime("0645");c.tap(316,382);
  assert(s.draft.end==405 && s.draft.valid());
  c.tap(164,380);assert(s.menu==Menu::Timeout && s.schedule.start==1380 && s.schedule.end==420);
  c.tap(320,325);c.tap(300,119);assert(c.tap(316,380)==Action::SaveSchedule && !s.draft.enabled);
  s.schedule=s.draft;c.open(Menu::Timeout);

  constexpr int64_t midnight=rongan::epochStart+86400-rongan::zone;
  SleepSchedule night{1350,405,1}, day{720,810,1};
  assert(!night.active(0) && !night.active(rongan::epochStart-1));
  assert(!SleepSchedule{}.active(midnight));
  assert(!night.active(midnight-5401) && night.active(midnight-5400));
  assert(night.active(midnight) && night.active(midnight+405*60-1) && !night.active(midnight+405*60));
  for(int i=0;i<2880;i++){
    int m=i%1440;
    assert(night.active(midnight+i*60)==(m>=1350 || m<405));
    assert(day.active(midnight+i*60)==(m>=720 && m<810));
  }
  Timer timer;
  Options always;
  assert(timer.update(1,always,false,true));
  timer.activity(0xffffff00);
  assert(!timer.update(29743,always,false,true) && timer.update(29744,always,false,true));
  assert(!timer.update(30000,always,true,true) && timer.update(60000,always,false,true));
  assert(!timer.update(61000,s.opts,false,false));
  assert(!timer.update(75999,s.opts,false) && timer.update(76000,s.opts,false));
  puts("PASS schedule editing, cancellation, clock sync, same-day and overnight windows, wake timeout and resume");
  c.tap(nightBackX,nightBackY);c.tap(240,menuCenter(Theme::Dial,3));draw("desktop");
  assert(s.menu==Menu::Desktop && s.pcEnabled);
  assert(c.tap(300,133)==Action::PcLink);
  s.pcEnabled=s.pc=false;
  draw("desktop-off");
  assert(c.tap(300,133)==Action::PcLink && s.wifi);
  c.tap(240,326);assert(s.menu==Menu::Host);draw("host");
  assert(validAddress(s.host) && !validAddress("127.0.0.1") && !validAddress("1.2.3.999") &&
         !validAddress("1.2.3.") && !validAddress("1.2.03.4") && !validAddress("1.2.3.4."));
  c.tap(302,380);draw("port");assert(c.tap(302,380)==Action::Address);
  assert(parsePort("65535")==65535 && !parsePort("65536") && !parsePort("0"));
  c.open(Menu::Main);assert(c.tap(200,menuCenter(Theme::Dial,4))==Action::Scan);
  s.count=8;
  s.nets[0]={"DeskHub-5F"};
  s.nets[1]={"客厅 Wi-Fi"};
  s.nets[2]={"Workstation 2.4G"};
  s.nets[3]={"Guest",true};
  draw("networks");assert(c.swipeUp()==Action::List && s.first==4);
  assert(c.turn(false)==Action::List && s.first==0);
  c.tap(200,160);assert(s.menu==Menu::Password);
  assert(c.tap(300,381)==Action::None && s.error);
  draw("password-empty");
  c.tap(106,322);c.tap(60,159);c.tap(106,322);
  c.tap(64,213);c.tap(96,267);c.tap(420,159);c.tap(416,213);c.tap(384,267);
  c.tap(195,322);c.tap(60,159);c.tap(420,159);c.tap(64,213);
  c.tap(284,322);assert(!strcmp(c.password,"Qazplm10! "));
  c.tap(373,322);c.tap(106,322);
  assert(!strcmp(c.passwordLine().text,"Qazplm10!"));
  draw("password");
  auto visible=frame;
  Face(frame.data()+1).draw(s);
  assert(visible!=frame);
  c.tap(105,312);draw("caps");c.tap(194,312);draw("numbers");c.tap(194,312);draw("symbols");
  assert(c.tap(300,381)==Action::Join && !c.passwordLine().text[0]);
  assert(!strcmp(c.password,"Qazplm10!"));draw("joining");
  assert(c.tap(240,380)==Action::Cancel);
  c.open(Menu::Networks);assert(!s.length && !c.password[0]);
  c.tap(312,371);draw("phone");assert(c.tap(240,320)==Action::Portal);
  c.open(Menu::Main);c.tap(200,menuCenter(Theme::Dial,5));draw("more");c.tap(246,120);assert(!s.opts.rotate);
  assert(c.tap(246,268)==Action::Gain && s.gain==10);
  assert(c.tap(246,300)==Action::None && s.menu==Menu::Wave && s.wave==waves::Halo);
  draw("wave");
  for(int i=0;i<waves::Count;i++){
    assert(c.tap(240,113+60*i)==Action::SaveWave && s.wave==i);
    assert(c.tap(240,113+60*i)==Action::None);
    auto settings=PublicSettings::from(s);
    State restored;
    settings.restore(restored);
    assert(settings.valid() && restored.wave==i);
  }
  c.tap(nightBackX,nightBackY);assert(s.menu==Menu::More);
  assert(c.tap(240,360)==Action::None && s.menu==Menu::Assistant);
  draw("assistant-mode");
  assert(c.tap(162,130)==Action::None && c.tap(318,130)==Action::None);
  assert(c.tap(240,282)==Action::None);
  s.provisioned=s.dualProfile=true;s.profileKind=1;
  strcpy_s(s.profileHost,"203.0.113.18:8095");
  draw("assistant-site");
  assert(c.tap(240,282)==Action::SwitchProfile);
  s.profileKind=2;
  strcpy_s(s.profileHost,"api.example.com");
  draw("assistant-custom");
  assert(c.tap(240,282)==Action::SwitchProfile);
  assert(c.tap(240,351)==Action::None && s.erase);
  assert(c.tap(240,351)==Action::Forget && !s.erase);
  c.tap(nightBackX,nightBackY);assert(s.menu==Menu::More);
  c.tap(nightBackX,nightBackY);assert(s.menu==Menu::Main);
  puts("PASS local profile switch and double-confirm local removal");
  puts("PASS Halo default, all five settings choices, state round trip and back navigation");
  bool chars[128]{};chars[32]=true;
  c.open(Menu::Password);
  for(int layer=0;layer<4;layer++){
    s.layer=uint8_t(layer);
    for(int row=0;row<3;row++){
      KeyRow r(layer,row);
      assert(!r.at(r.left-1) && !r.at(480-r.left));
      for(int j=0;j<r.count;j++){
        int x=r.left+r.pitch*j;
        char key=keys[layer][row][j];
        assert(r.at(x)==key && r.at(x+r.pitch-1)==key);
        c.tap(x+r.pitch/2,r.cy);
        assert(s.length==1 && c.passwordLine().text[0]==key);
        c.tap(373,322);
        assert(!s.length && !c.passwordLine().text[0]);
        chars[int(key)]=true;
      }
    }
  }
  for(int k=32;k<127;k++) assert(chars[k]);
  s.layer=0;
  for(int i=0;i<62;i++) c.tap(100,159);
  c.tap(60,159);c.tap(420,159);
  assert(s.length==63 && c.passwordLine().text[62]=='q' && !c.passwordLine().text[63]);
  draw("password-long");
  auto tail=frame;
  c.tap(373,322);c.tap(420,159);draw("password-tail");
  assert(tail!=frame);
  c.back();assert(!s.length && !c.passwordLine().text[0] && !c.password[0]);
  s.chosen=3;c.open(Menu::Password);c.tap(60,159);
  assert(!s.length && c.tap(300,381)==Action::Join && !c.passwordLine().text[0]);
  puts("PASS QWERTY hit targets, visible password tail, length limit, backspace and open network");
  puts("PASS settings menu, sleep timer wrap, address validation, network pages, printable ASCII keyboard, credential clearing");
}

void testHardware(bool preview){
  using H=desk::Hardware;
  using M=desk::Metrics;
  desk::Monitor monitor;
  desk::Trend trend;
  M m;
  using G=desk::Gesture;
  for(int y:{110,122,158,159,196,232,233,270,306,307,343,383}){
    auto part=y<159?H::Cpu:y<233?H::Memory:y<307?H::Gpu:H::Network;
    assert(navigateHardware(H::Overview,G::Tap,y)==part);
    assert(navigateHardware(H::Overview,G::Up,y)==H::Cpu);
    assert(navigateHardware(part,G::Tap,y)==H::Overview);
  }
  assert(navigateHardware(H::Overview,G::Down)==H::Overview);
  assert(navigateHardware(H::Cpu,G::Right)==H::Cpu);
  assert(navigateHardware(H::Cpu,G::Down)==H::Overview);
  assert(navigateHardware(H::Cpu,G::Up)==H::Cpu);
  assert(navigateHardware(H::Network,G::Left)==H::Network);
  H current=H::Cpu;
  for(auto part:{H::Memory,H::Gpu,H::Network}){
    assert(navigateHardware(current,G::Left)==part && navigateHardware(part,G::Right)==current);
    assert(navigateHardware(part,G::Down)==H::Overview && navigateHardware(part,G::Up)==part);
    assert(navigateHardware(part,G::Tap)==H::Overview);
    current=part;
  }
  monitor.part=H::Cpu;
  m.load[0]=1000;
  monitor.update(m,0xffffff00);
  m.load[0]=0;
  monitor.update(m,0xffffff00+250);
  m.load[0]=400;
  monitor.update(m,744);
  monitor.update(m,2744);
  monitor.snapshot(trend);
  assert(trend.values[0][56]==0 && trend.values[0][57]==400 && trend.values[0][58]==M::absent);
  assert(trend.average()==267 && trend.peak(0)==400 && trend.peak(1)==M::absent);
  m.load[0]=1000;
  monitor.update(m,9000);
  monitor.snapshot(trend);
  assert(trend.values[0][58]==M::absent && trend.average()==1000);

  std::vector<uint16_t> canvas(480*480+2,0x1234);
  auto* pixels=canvas.data()+1;
  desk::MonitorFace face(pixels);
  auto draw=[&](H page,const char* name){
    monitor.part=page;
    monitor.snapshot(trend);
    face.hardware(monitor.sample,monitor.fresh,trend);
    // The rim follows the selected indicator, even with stale or missing data.
    const auto accent=pixels[389*480+213+(int(page)-1)*18];
    const auto rim=pixels[12*480+240];
    auto luma=[](uint16_t rgb){
      int r=(rgb>>11)*255/31, g=((rgb>>5)&63)*255/63, b=(rgb&31)*255/31;
      return (21*r+72*g+7*b)/100;
    };
    assert(waves::absolute(luma(rim)-luma(desk::rimColor))<=4);
    bool themed=false;
    for(int level=1;level<256;++level) if(waves::shade(accent,level)==rim) themed=true;
    assert(themed && rim!=accent);
    for(int offset:{-228,228}){
      assert(pixels[(240+offset)*480+240]==rim);
      assert(pixels[240*480+240+offset]==rim);
    }
    // Keep the page indicators, but no navigation text beneath them.
    for(int i=0;i<4;i++) assert(pixels[389*480+213+i*18]!=0);
    for(int y=400;y<432;y++) for(int x=165;x<315;x++) assert(pixels[y*480+x]==0);
    assert(canvas.front()==0x1234 && canvas.back()==0x1234);
    if(!preview || !name) return;
    FILE* out=nullptr;
    assert(fopen_s(&out,name,"wb")==0 && fwrite(pixels,2,480*480,out)==480*480);
    fclose(out);
  };
  for(unsigned i=0;i<60;i++){
    m.load[0]=170+(i*47)%113+(i%21<10?i%21*53:0);
    m.load[1]=300+(i*37)%180+(i/12%2?379:0);
    m.load[2]=uint16_t(490+i*3+(i%7)*2);
    m.cpuTemp=597; m.watts=486; m.gpuTemp=560+m.load[1]/7;
    m.total=32768; m.used=m.total*m.load[2]/1000;
    m.down=(i%13<6?280:60)*1024*uint32_t(19+i*17%51);
    m.up=45*1024*uint32_t(36+i*11%55);
    monitor.update(m,10000+i*1000);
  }
  draw(H::Cpu,"build/system-cpu.rgb");
  assert(trend.values[0][0]==170 && trend.peak(0)<1000);
  draw(H::Gpu,"build/system-gpu.rgb");
  assert(trend.values[0][59]==m.load[1] && trend.peak(1)>=m.gpuTemp);
  draw(H::Memory,"build/system-memory.rgb");
  assert(trend.values[0][59]==m.load[2] && trend.peak(1)==M::absent);
  draw(H::Network,"build/system-network.rgb");
  assert(trend.values[0][59]==m.down && trend.values[1][59]==m.up);
  assert(monitor.expire(74000));
  draw(H::Cpu,"build/system-detail-wait.rgb");
  assert(trend.average()==M::absent && trend.peak(0)==M::absent);
  monitor.update(M{},75000);
  draw(H::Gpu,nullptr);
  m.down=m.up=0;
  monitor.update(m,76000);
  draw(H::Network,nullptr);
  assert(trend.peak(1)==0);
  m.down=m.up=m.total=m.used=0xfffffffeU;
  m.cpuTemp=m.watts=m.gpuTemp=65534;
  for(auto& value:m.load) value=1000;
  monitor.update(m,77000);
  for(auto page:{H::Cpu,H::Gpu,H::Memory,H::Network}) draw(page,nullptr);
  assert(trend.peak(0)==0xfffffffeU);
  puts("PASS hardware detail navigation and boundaries, 60-second rollover, jitter, gaps, stale data, max and missing sensors");
}

void testMonitor(){
  desk::PanelReceiver mixed;
  uint8_t bytes[53]={4,0,0,0,29,1,3,232,0,0,255,255};
  bytes[34]=3; bytes[38]=14; bytes[39]=1; bytes[40]=3;
  assert(mixed.feed(bytes,2) && !mixed.changed);
  assert(mixed.feed(bytes+2,51) && mixed.changed && mixed.ai.changed);
  assert(mixed.metrics.load[0]==1000 && mixed.metrics.load[1]==0 &&
         mixed.metrics.load[2]==desk::Metrics::missing && mixed.ai.take().unread==3);
  desk::Monitor monitor;
  monitor.update(mixed.metrics,0xfffffff0);
  assert(!monitor.expire(4983) && monitor.expire(4984) && !monitor.expire(4985));
  assert(!monitor.fresh && monitor.sample.load[0]==desk::Metrics::missing);
  monitor.update(mixed.metrics,7000);
  assert(monitor.fresh && monitor.sample.load[0]==1000);
  using P=desk::Page;
  assert(desk::home(true)==P::Clock && desk::home(false)==P::Ai);
  for(bool graphics:{false,true}) for(bool ai:{false,true}) for(bool system:{false,true}){
    std::vector<P> pages;
    if(graphics) pages.push_back(P::Clock);
    if(ai) pages.push_back(P::Ai);
    if(graphics && ai && system) pages.push_back(P::System);
    pages.push_back(P::Voice);
    if(graphics) pages.push_back(P::Settings);
    for(size_t i=0;i<pages.size();++i){
      auto here=pages[i], next=pages[(i+1)%pages.size()];
      assert(desk::adjacent(here,true,system,graphics,ai)==next);
      assert(desk::adjacent(next,false,system,graphics,ai)==here);
    }
  }
  assert(desk::visiblePage(P::System,false,true,true)==P::Ai);
  assert(desk::visiblePage(P::Ai,false,true,false)==P::Voice);
  assert(desk::visiblePage(P::Clock,false,true,false)==P::Clock);

  using S=desk::Surface;
  using G=desk::Gesture;
  desk::TouchGesture touch;
  auto startTouch=[&](S surface){
    assert(touch.sample(surface,100,1,240,240)==G::None);
  };
  auto release=[&](S surface,G action){
    assert(touch.sample(surface,300,0,0,0)==action);
  };
  for(bool day:{false,true}){
    for(auto s:{S::Voice,S::Dictating}){
      desk::TouchGesture button;
      for(int x:{60,119,121,240,358,360,420}){
        bool hit=x>120 && x<359;
        assert(button.sample(s,100,1,x,407,day)==(hit && s==S::Dictating?G::Tap:G::None));
        assert(button.sample(s,200,0,0,0,day)==(hit && s==S::Voice?G::Tap:G::None));
      }
      for(auto point:{std::pair{124,378},std::pair{240,370}}){
        assert(button.sample(s,100,1,point.first,point.second,day)==G::None);
        assert(button.sample(s,200,0,0,0,day)==G::None);
      }
      for(bool vertical:{true,false}){
        assert(button.sample(s,100,1,240,407,day)==(s==S::Dictating?G::Tap:G::None));
        assert(button.sample(s,150,1,vertical?240:90,vertical?299:407,day)==
               (s==S::Dictating?G::None:vertical?G::Up:G::Left));
        assert(button.sample(s,200,0,0,0,day)==G::None);
      }
    }
  }
  {
    desk::TouchGesture button;
    voice::Dictation input;
    using K=voice::Key;
    auto step=[&](uint32_t t,unsigned fingers,int x=240){
      button.expire(t);
      auto g=button.sample(input.recording?S::Dictating:S::Voice,t,fingers,x,407);
      auto edge=input.input(K::None,g==G::Tap);
      if(edge==K::Release) input.stopped();
      return edge;
    };
    uint32_t t=0xfffffe00;
    for(int i=0;i<100;i++,t+=2000){
      assert(step(t,1)==K::None && step(t+60,0)==K::Press);
      assert(step(t+120,2)==K::None && step(t+140,0)==K::None);
      assert(step(t+200,1,80)==K::None && step(t+230,1)==K::None && step(t+250,0)==K::None);
      assert(step(t+400,1)==K::Release && !input.recording);
      if(i%2==0){ // lost lift, second tap crosses millis rollover
        assert(step(t+600,1)==K::None && step(t+710,0)==K::None);
      }else{ // hold with drift after the recording has stopped
        for(int j=450;j<=1050;j+=50) assert(step(t+j,1,270)==K::None);
        assert(step(t+1100,0)==K::None);
      }
    }
  }
  puts("PASS dictation stop on press, dropped lift, drift, restart guard and bounds");
  for(auto surface:{S::Panel,S::Voice,S::Offline}){
    startTouch(surface);
    assert(touch.sample(surface,130,1,201,242)==G::None);
    assert(touch.sample(surface,160,1,175,257)==G::Left);
    assert(touch.sample(surface,200,1,65,245)==G::None);
    assert(touch.sample(surface,260,1,350,240)==G::None);
    release(surface,G::None);
    startTouch(surface);
    assert(touch.sample(surface,180,1,296,228)==G::Right);
    release(surface,G::None);
    startTouch(surface);
    release(surface,G::None);
  }
  startTouch(S::Locked);
  assert(touch.sample(S::Locked,200,1,380,240)==G::None);
  release(S::Locked,G::None);
  for(int dx:{-100,100}){
    startTouch(S::Notice);
    assert(touch.sample(S::Notice,200,1,240+dx,240)==(dx<0?G::Left:G::Right));
    release(S::Notice,G::None);
  }
  startTouch(S::Notice);
  release(S::Notice,G::Dismiss);
  for(auto surface:{S::Hourly,S::Forecast,S::AssistantStart,S::Assistant}){
    bool weatherPage=surface==S::Hourly || surface==S::Forecast;
    for(int dx:{-100,100}){
      startTouch(surface);
      assert(touch.sample(surface,200,1,240+dx,240)==(weatherPage?(dx<0?G::Left:G::Right):G::None));
      release(surface,G::None);
    }
    startTouch(surface);
    release(surface,weatherPage?G::Tap:G::None);
  }
  touch.sample(S::AssistantStart,100,1,240,338);
  release(S::AssistantStart,G::Tap);
  touch.sample(S::AssistantStart,100,1,240,338);
  assert(touch.sample(S::AssistantStart,180,1,150,338)==G::None);
  release(S::AssistantStart,G::None);
  for(auto surface:{S::Ai,S::System,S::Clock,S::Voice,S::Assistant,S::AssistantStart,S::Hourly,S::Forecast,S::Panel,S::Offline,S::Locked,S::Notice,S::Settings}){
    for(int dy:{-56,56}){
      startTouch(surface);
      assert(touch.sample(surface,120,1,241,240+dy/2)==G::None);
      bool vertical=(surface==S::Voice && dy<0) || ((surface==S::Assistant || surface==S::AssistantStart || surface==S::Forecast || surface==S::Hourly) && dy>0) || surface==S::Settings || surface==S::Clock || surface==S::Ai || surface==S::System;
      auto expected=vertical?(dy<0?G::Up:G::Down):G::None;
      assert(touch.sample(surface,150,1,225,240+dy)==expected);
      assert(touch.sample(surface,180,1,245,240+dy*2)==G::None);
      release(surface,G::None);
    }
  }
  startTouch(S::Ai);
  release(S::Ai,G::Tap);
  startTouch(S::Clock);
  release(S::Clock,G::Tap);
  startTouch(S::System);
  release(S::System,G::Tap);
  startTouch(S::Voice);
  assert(touch.sample(S::Voice,150,1,312,322)==G::None); // ambiguous diagonal
  assert(touch.sample(S::Voice,180,1,242,245)==G::None);
  release(S::Voice,G::None);
  startTouch(S::Voice);
  assert(touch.sample(S::Voice,145,1,240,115)==G::Up);
  assert(touch.sample(S::Voice,185,1,380,240)==G::None);
  release(S::Voice,G::None);
  startTouch(S::Voice);
  assert(touch.sample(S::Voice,180,2,340,241)==G::None);
  assert(touch.sample(S::Voice,220,1,350,241)==G::None);
  release(S::Voice,G::None);
  startTouch(S::Voice);
  touch.cancel(); // IO18 pressed
  release(S::Voice,G::None);
  startTouch(S::Voice);
  release(S::Notice,G::None);
  startTouch(S::Voice);
  assert(touch.sample(S::Voice,650,0,0,0)==G::None);
  assert(touch.sample(S::Voice,0xfffffff0,1,240,240)==G::None);
  assert(touch.sample(S::Voice,50,1,242,237)==G::None);
  assert(touch.sample(S::Voice,100,0,0,0)==G::None);
  bytes[4]=255; assert(!mixed.feed(bytes,5));
  desk::PanelReceiver bad;
  bytes[4]=29; bytes[5]=2; assert(!bad.feed(bytes,6+28));
  uint8_t extended[31]={3,0,0,0,26,3};
  extended[27]=100; extended[28]=0; extended[29]=101; extended[30]=255;
  desk::PanelReceiver panel;
  assert(panel.feed(extended,28) && !panel.ai.changed && panel.feed(extended+28,3));
  auto quota=panel.ai.take();
  assert(quota.remaining[0]==100 && quota.remaining[1]==0 &&
         quota.remaining[2]==255 && quota.remaining[3]==255);
  assert(panel.feed(bytes+34,19) && panel.ai.take().remaining[0]==255);
  puts("PASS mixed packets, missing sensors, stale timeout, rollover, page cycle, invalid frames");
}

void sessionTests(){
  using G=desk::Gesture;
  using D=desk::Slide;
  desk::SessionBook book;
  desk::PanelReceiver link;
  desk::Summary data;
  for(int mask=0;mask<4;++mask){
    data.remaining[0]=(mask&1)?23:255;
    data.remaining[2]=(mask&2)?70:255;
    desk::SourceRows rows(data);
    assert(rows.source(51)==5 && rows.source(409)==5 && rows.bottom[4]==390);
    for(int i=0;i<5;++i){
      assert(rows.source(i?rows.bottom[i-1]:82)==i && rows.source(rows.bottom[i]-1)==i);
    }
  }
  book.navigate(data,G::Tap,240,240);assert(!book.card().supported && book.open());
  uint8_t empty[]={5,0,0,0,1,1};
  assert(link.feed(empty,sizeof(empty),&book) && book.card().supported && !book.card().count);
  book.close();
  uint8_t list[]={5,0,0,0,17,129,0,1,0,8,0,0,0,1,0,2,0,9,0,0,0,2};
  assert(link.feed(list,13,&book) && !book.card().count);
  assert(link.feed(list+13,sizeof(list)-13,&book));
  assert(book.navigate(data,G::Down)==D::None && !book.open());
  assert(book.navigate(data,G::Up)==D::Up && book.card().number==1);
  assert(book.navigate(data,G::Up)==D::None && book.card().number==1);
  assert(book.navigate(data,G::Right)==D::Right && book.card().number==2);
  assert(book.navigate(data,G::Left)==D::Left && book.card().number==1);
  assert(book.navigate(data,G::Down)==D::Down && !book.open());
  book.navigate(data,G::Tap,240,254);
  assert(book.open() && !book.card().count && book.card().source==2 && !book.requestedTitle(90));
  assert(book.navigate(data,G::Left)==D::None && book.open());
  book.navigate(data,G::Tap,240,240);
  assert(!book.open());
  book.navigate(data,G::Tap,240,112);
  assert(book.card().count==2 && book.card().number==1 && book.requestedTitle(100)==1);
  assert(book.navigate(data,G::Left)==D::Left && book.card().number==2 && (book.key()>>16)==1);
  assert(book.navigate(data,G::Down)==D::Down && !book.open() && !book.requestedTitle(110));
  book.navigate(data,G::Tap,240,112);assert(book.card().number==1);
  book.navigate(data,G::Tap,336,372);assert(book.card().number==2 && book.requestedTitle(120)==2);
  book.navigate(data,G::Tap,144,372);assert(book.card().number==1 && book.requestedTitle(130)==1);
  uint8_t pixels[desk::SessionBook::titleBytes]={12};
  auto painted=[](const uint8_t* p){return p[0]==12;};
  book.receiveTitle(2,pixels);
  assert(!book.paintTitle(2,painted) && book.awaiting(230) && !book.awaiting(270));
  book.receiveTitle(1,pixels);
  assert(book.paintTitle(1,painted));
  assert(link.feed(list,sizeof(list),&book) && book.paintTitle(1,painted));
  uint8_t notice[33]={3,0,0,0,28,4,1};
  notice[10]=1;
  notice[32]=2; // Second session of the same source completed.
  assert(link.feed(notice,31,&book) && !link.ai.changed);
  assert(link.feed(notice+31,2,&book) && link.ai.changed);
  auto event=link.ai.take();
  assert(event.noticeId==2 && event.done()==1 && !link.ai.latest.noticeId);
  book.focusNotice(event.noticeId);
  assert(book.card().number==1 && book.requestedTitle(150)==2);
  book.receiveTitle(1,pixels);
  assert(!book.paintTitle(1,painted));
  book.receiveTitle(2,pixels);
  assert(book.paintTitle(2,painted));
  book.focusNotice(0);
  assert(book.card().number==1 && book.requestedTitle(200)==1 && !book.paintTitle(2,painted));
  book.focusNotice(2);
  book.receiveTitle(2,pixels);
  list[5]=1;
  assert(link.feed(list,sizeof(list),&book) && !book.paintTitle(1,painted) && !book.requestedTitle(300));
  book.receiveTitle(2,pixels);
  assert(!book.paintTitle(2,painted));
  notice[32]=0;
  assert(!link.feed(notice,sizeof(notice),&book));link.reset();
  notice[5]=5;
  assert(!link.feed(notice,sizeof(notice),&book));link.reset(); // No waiting sessions.
  notice[9]=1;
  assert(link.feed(notice,sizeof(notice),&book));
  auto pending=link.ai.take();
  assert(pending.needsInput && !pending.noticeId && pending.done()==1);
  notice[32]=2;
  assert(link.feed(notice,sizeof(notice),&book));
  pending=link.ai.take();
  assert(pending.needsInput && pending.noticeId==2);
  desk::Summary resumed;
  resumed.online=true;
  auto cancelled=pending;
  cancelled.merge(resumed);
  assert(!cancelled.done() && !cancelled.needsInput && !cancelled.noticeId);
  pending.merge(event);
  assert(pending.done()==1 && !pending.needsInput && pending.noticeId==2);
  puts("PASS pending input with or without title, resume and completion");
  puts("PASS completion ID, fragmented frames, title opt-out and restore underlying detail");
  assert(link.feed(empty,sizeof(empty),&book) && !book.open());
  std::vector<uint8_t> full(6+512*8);
  full[0]=5;full[3]=16;full[4]=full[5]=1;
  for(int i=0;i<512;i++){full[6+i*8]=uint8_t((i+1)>>8);full[7+i*8]=uint8_t(i+1);}
  assert(link.feed(full.data(),full.size(),&book) && book.card().count==512);
  book.navigate(data,G::Tap,240,51);
  assert(book.navigate(data,G::Right)==D::Right && book.card().number==512);
  assert(book.navigate(data,G::Left)==D::Left && book.card().number==1);
  book.navigate(data,G::Tap,144,372);assert(book.card().number==512);
  book.navigate(data,G::Tap,336,372);assert(book.card().number==1);
  book.navigate(data,G::Tap,240,417);assert(!book.open());
  full[4]=9;
  assert(!link.feed(full.data(),5,&book));link.reset();
  list[8]=5;
  assert(!link.feed(list,sizeof(list),&book) && book.card().count==512);link.reset();
  list[0]=6;
  assert(!link.feed(list,5,&book));
  puts("PASS session navigation, identity, stale titles, opt-out, max size and malformed frames");
}

void displayTest(Sink& sink, voice::Stream<Sink>& stream,bool live){
  assert(stream.subscribeMonitor());
  desk::PanelReceiver link;
  desk::SessionBook book;
  auto readByte=[&](){
    uint8_t b;
    assert(recv(sink.fd,reinterpret_cast<char*>(&b),1,0)==1 && link.feed(&b,1,&book));
  };
  auto save=[&](const char* path){
    std::vector<uint16_t> pixels(480*480);
    desk::Face(pixels.data()).detail(link.ai.latest,book.card(),book);
    FILE* out=nullptr;
    assert(fopen_s(&out,path,"wb")==0 && fwrite(pixels.data(),2,pixels.size(),out)==pixels.size());
    fclose(out);
  };
  auto& rx=link.ai;
  int samples=0;
  for(int i=0;i<3;++i){
    while(!rx.changed){
      readByte();
      if(book.changed){
        book.changed=false;
        if(book.card().count==5){
          book.select();assert(book.card().state==8 && book.card().number==1);
          save("build/ai-session.rgb");
          book.select(5,3);assert(book.card().provider==1);
          save("build/ai-orca-session.rgb");
          book.select();
        }
      }
      if(link.changed){
        link.changed=false;
        const auto& m=link.metrics;
        if(samples==0){
          if(live) assert(m.load[0]<=1000 && m.load[2]<=1000);
          else assert(m.load[0]==376 && m.load[1]==725 && m.load[2]==635 && m.cpuTemp==581 &&
                      m.gpuTemp==643 && m.watts==497 && m.used==20808 && m.total==32768 &&
                      m.down==13107200 && m.up==688128);
        }else{
          assert(m.load[0]==0 && m.load[1]==desk::Metrics::missing &&
                 m.cpuTemp==desk::Metrics::missing && m.down==desk::Metrics::absent && m.up==0);
        }
        std::vector<uint16_t> screen(480*480);
        desk::MonitorFace(screen.data()).draw(m,true);
        FILE* out=nullptr;
        const char* file=samples?"build/system-unavailable.rgb":live?"build/system-live.rgb":"build/system-status.rgb";
        assert(fopen_s(&out,file,"wb")==0 && fwrite(screen.data(),2,screen.size(),out)==screen.size());
        fclose(out);
        ++samples;
      }
    }
    auto data=rx.take();
    if(!live) assert(data.remaining[0]==9 && data.remaining[1]==100 &&
                     data.remaining[2]==98 && data.remaining[3]==0);
    if(!i) assert(data.online && data.active()==4 && data.sources[1].waiting==1 && data.sources[3].running==1 && data.sources[4].state==7 && !data.done());
    if(i==1) assert(data.done()==3 && data.sources[0].finished==1 && data.sources[3].finished==1 && data.sources[4].finished==1 && data.unread==3);
    if(i==2) assert(!data.unread && !data.done());
    if(i>0) assert(book.card().index==2 && book.card().number==1 && book.card().unread==(i==1));
    if(i==1) save("build/ai-session-done.rgb");
    std::vector<uint16_t> image(480*480);
    desk::Face(image.data()).draw(data,i==1);
    if(i<2){
      FILE* out=nullptr;
      assert(fopen_s(&out,i?"build/ai-notice.rgb":live?"build/ai-live.rgb":"build/ai-status.rgb","wb")==0);
      assert(fwrite(image.data(),2,image.size(),out)==image.size());
      fclose(out);
    }
  }
  assert(samples==2);
  while(!book.card().titles) readByte();
  assert(stream.requestTitle(book.requestedTitle(500)));
  while(book.awaiting(510)) readByte();
  assert(book.paintTitle(1,[](const uint8_t* data){
    for(unsigned i=0;i<desk::SessionBook::titleBytes;i++) if(data[i]) return true;
    return false;
  }));
  save("build/ai-session-title.rgb");
  using namespace deviceui;
  SettingsSync settings;
  auto value=PublicSettings::from(State{});
  assert(settings.refresh(value,true) && stream.settings(settings.report,sizeof(settings.report)));
  while(!rx.changed) readByte();
  auto completion=rx.take();
  assert(completion.noticeId==4 && completion.done()==1 && completion.sources[3].finished==1);
  book.focusNotice(completion.noticeId);
  assert(stream.requestTitle(book.requestedTitle(600)));
  while(book.awaiting(610)) readByte();
  assert(book.card().number==1 && book.paintTitle(4,[](const uint8_t*){return true;}));
  std::vector<uint16_t> notice(480*480);
  desk::Face(notice.data()).draw(completion,true,&book);
  assert(notice[12*480+240]==waves::shade(0x67f9,56));
  FILE* out=nullptr;
  assert(fopen_s(&out,"build/ai-notice-title.rgb","wb")==0);
  assert(fwrite(notice.data(),2,notice.size(),out)==notice.size());fclose(out);
  book.focusNotice(0);
  while(!link.requested) readByte();
  auto result=settings.apply(link.request,false,[&](auto group,const auto& next){
    assert(group==PublicSettings::Plan && next.schedule().enabled && next.schedule().start==1350);
    value=next;
    return SettingsSync::Ok;
  });
  assert(result==SettingsSync::Ok && settings.refresh(value,true));
  memcpy(settings.report+1,link.request+1,2);
  assert(stream.settings(settings.report,sizeof(settings.report)));
  while(!link.pairSize) readByte();
  assert(link.pairSize==1 && link.pairPacket[0]==6 && stream.pairStatus(4));
  puts("PASS DeskHub TCP to firmware status, completion, read receipt, RGB565");
}

void testAlertTone(){
  for(unsigned volume:{0,5,80,100}){
    chime::AlertTone tone{0,volume};
    int16_t stereo[chime::frames*2]{};
    int peaks[2]{};
    for(unsigned block=0;block<chime::AlertTone::count;block++){
      assert(tone.next(stereo));
      for(unsigned i=0;i<chime::frames;i++){
        int sample=abs(int(stereo[i*2]));
        assert(stereo[i*2]==stereo[i*2+1] && sample<=145*int(volume));
        if(block<6 || (block>=25 && block<28)) assert(!sample);
        auto& peak=peaks[block>=28?1:0];
        if(sample>peak) peak=sample;
      }
    }
    assert(!tone.next(stereo));
    for(int peak:peaks) assert(peak>=140*int(volume));
  }
  puts("PASS two tone envelopes, muted output, stereo, startup silence and finite playback");
}

void testLocalCaptionFont(){
  std::vector<uint16_t> frame(480*480);
  deviceui::Face face(frame.data());
  auto render=[&](const char* text){
    memset(frame.data(),0,frame.size()*sizeof(uint16_t));
    face.dialogue("",text,"");
  };
  render("?");
  auto fallback=frame;
  for(auto s:{"《","》","“","”","‘","’","—","…","。","，","、","「","」","【","】"}){
    render(s);
    assert(frame!=fallback);
    bool visible=false;
    for(auto pixel:frame) if(pixel) visible=true;
    assert(visible);
  }
  // A former menu glyph and a former SSID-only glyph must use the same cell.
  render("声陌");
  for(int x:{217,240}){
    bool smooth=false;
    for(int y=228;y<252;y++) for(int i=x;i<x+23;i++){
      auto pixel=frame[y*480+i];
      if(pixel && pixel!=0xffff) smooth=true;
    }
    assert(smooth);
  }
  render("声\n陌");
  auto split=frame;
  render("声 陌");
  assert(frame==split);
  puts("PASS local caption antialiasing, Chinese punctuation and whitespace");
}

void testCaptionTurns(){
  desk::AssistantPanel p;
  std::vector<uint8_t> mem(p.storage);
  p.attach(mem.data());
  constexpr size_t strip=288*56/4;
  auto send=[&](unsigned op,uint8_t fill){
    std::vector<uint8_t> packet(strip+1,fill);
    packet[0]=uint8_t(op);
    assert(p.feed(packet.data(),packet.size()));
  };
  std::vector<uint16_t> frame(480*480),full(480*480);
  auto meter=[&](int top,int height){
    assert(p.draw(frame.data(),0,true,true).count==480);
    voice::ListeningWave wave;
    for(unsigned peak:{0,50,1500,3000,32768,20,0}){
      wave.push(float(peak),65);
      auto part=p.draw(frame.data(),peak,true,true,wave);
      assert(part.first==top && part.count==height);
      p.draw(full.data(),peak,true,false,wave);
      if(top==124){
        int center=0;
        for(int y=124;y<318;y++) if(frame[y*480+240]) ++center;
        if(peak==50) assert(center<=36);
        if(peak==1500) assert(center>150 && !frame[160*480+272]);
        if(peak==32768) assert(center>=190 && center<=192 && frame[160*480+272]);
      }
      if(frame!=full) for(size_t k=0;k<frame.size();k++) if(frame[k]!=full[k]){
        fprintf(stderr,"Mismatch top %d peak %u at %u,%u: %x vs %x\n",top,peak,unsigned(k%480),unsigned(k/480),frame[k],full[k]);
        break;
      }
      assert(frame==full);
    }
  };
  send(10,1);meter(124,194);
  puts("PASS listening wave range, staggered response and partial refresh bounds");
  send(6,2);send(2,3);send(3,4);send(4,5);send(5,6);
  meter(22,62);
  uint8_t pcm[]={7,1,2};
  assert(p.feed(pcm,sizeof(pcm)));
  send(8,7);
  p.state=desk::AssistantPanel::Played;
  send(10,8);
  std::vector<uint8_t> old(mem.begin(),mem.begin()+4*strip);
  send(6,9);
  assert(!memcmp(mem.data(),old.data(),old.size()));
  send(2,10);
  assert(!memcmp(mem.data(),old.data(),old.size()));
  send(3,11);
  assert(mem[0]==10 && mem[strip]==11 && mem[4*strip]==9);
  for(size_t i=2*strip;i<4*strip;i++) assert(!mem[i]);
  send(4,12);assert(!mem[2*strip]);
  send(5,13);assert(mem[2*strip]==12 && mem[3*strip]==13);
  std::vector<uint8_t> packet(3201,7);
  assert(p.feed(packet.data(),packet.size()) && !p.playable());
  send(4,14);
  assert(!p.feed(pcm,sizeof(pcm)) && mem[2*strip]==12);
  send(5,15);
  assert(p.feed(packet.data(),packet.size()) && p.playable() && p.state==desk::AssistantPanel::Waiting);
  assert(p.used==6400 && mem[2*strip]==14 && mem[3*strip]==15);
  for(int i=2;i<300;i++) assert(p.feed(packet.data(),packet.size()));
  assert(!p.feed(packet.data(),packet.size()) && !p.creditDue(159999));
  assert(p.creditDue(160000) && !p.creditDue(160000));
  for(int i=0;i<50;i++) assert(p.feed(packet.data(),packet.size()));
  assert(p.used==35*32000 && !p.feed(packet.data(),packet.size()));
  send(8,16);
  assert(p.playable() && p.state==desk::AssistantPanel::Playing && !p.feed(pcm,sizeof(pcm)));
  puts("PASS playback after 200 ms of PCM, atomic caption updates and final marker");
  p.reset();
  assert(!mem[0] && !mem.back());
  p.display("正在听");meter(124,194);
  p.display("正在播放","明天会下雨吗","明天有雨，记得带伞。");
  meter(22,62);
  chime::SpeechMeter envelope;
  envelope.update(160ull*4500*4500,160);
  auto loud=envelope.level;
  assert(loud>=2500 && loud<=3000);
  p.draw(frame.data(),loud,true,true);
  for(int i=0;i<30;i++) envelope.update(0,160);
  assert(envelope.level<10);
  p.draw(full.data(),envelope.level,true);
  assert(frame!=full && !memcmp(frame.data()+480*84,full.data()+480*84,(480-84)*480*2));
  p.display("正在识别");
  p.draw(frame.data(),0,true);
  assert(!memcmp(frame.data()+480*84,full.data()+480*84,300*480*2));
  p.reset();
  puts("PASS playback meter follows PCM envelope, isolates caption rows and preserves last reply");
  desk::AssistantPanel dynamic;
  dynamic.onDemand(malloc);
  std::vector<uint8_t> ready(strip+1,0);
  ready[0]=10;
  uint8_t close=0;
  for(int i=0;i<500;i++){
    assert(dynamic.available() && !dynamic.allocated());
    assert(dynamic.display("正在听") && dynamic.allocated());
    dynamic.display("正在播放","下一轮","上一轮");
    dynamic.reset();
    assert(!dynamic.allocated() && !dynamic.active());
    assert(dynamic.feed(ready.data(),ready.size()) && dynamic.allocated());
    dynamic.cancel();
    assert(!dynamic.allocated() && !dynamic.active());
    assert(dynamic.feed(ready.data(),ready.size()) && !dynamic.allocated());
    assert(dynamic.feed(&close,1) && !dynamic.allocated());
  }
  dynamic.onDemand([](size_t)->void*{return nullptr;});
  assert(!dynamic.display("正在听") && !dynamic.feed(ready.data(),ready.size()) && !dynamic.active());
  puts("PASS 500 local + 500 desktop caption buffer cycles, late packets and allocation failure");
  puts("PASS no caption clearing or mixing before both new question strips arrive");
}

void exchange(unsigned short port, bool drop, bool dashboard, bool live) {
  Sink sink;
  sink.fd=socket(AF_INET,SOCK_STREAM,0);
  sockaddr_in addr{};
  addr.sin_family=AF_INET;
  addr.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
  addr.sin_port=htons(port);
  DWORD timeout=3000;
  setsockopt(sink.fd,SOL_SOCKET,SO_RCVTIMEO,reinterpret_cast<char*>(&timeout),sizeof(timeout));
  assert(connect(sink.fd,reinterpret_cast<sockaddr*>(&addr),sizeof(addr))==0);
  voice::Greeting greeting;
  while (!greeting.accepted()) {
    char b;
    assert(recv(sink.fd,&b,1,0)==1 && greeting.feed(uint8_t(b)));
  }
  voice::Stream<Sink> s(sink);
  if(dashboard) displayTest(sink,s,live);
  voice::Key key;
  key.poll(false,0);
  key.poll(false,20);
  for (int i=0;i<(drop?1:2);++i) {
    uint32_t t=100+1000*i;
    key.poll(true,t);
    assert(key.poll(true,t+20)==voice::Key::Press && s.start());
    uint32_t peak=0;
    int16_t data[320];
    for (int block=0;block<(drop?5:(i?4:9));++block) {
      for (int j=0;j<160;++j) {
        int sample=block*160+j-800;
        data[j*2]=int16_t(sample-23);
        data[j*2+1]=int16_t(sample+23);
      }
      if (i || drop) {
        for (int j=0;j<160;++j) data[j]=int16_t(block*160+j-800);
        assert(s.mono(data,160,peak));
      } else {
        assert(s.audio(data,160,peak));
      }
    }
    if (drop) { s.abort(); break; }
    key.poll(false,t+400);
    assert(key.poll(false,t+420)==voice::Key::Release && s.stop());
    assert(!s.stop() && !s.audio(data,160,peak));
  }
  shutdown(sink.fd,SD_SEND);
  closesocket(sink.fd);
}

int main(int argc,char** argv) {
  if (argc!=3) return 2;
  WSADATA data{};
  if (WSAStartup(MAKEWORD(2,2),&data)) return 3;
  profileStoreTests();
  levelDragTests();
  themeTests();
  localTests();
  panelKeyTests();
  testIndependent();
  testPanels();
  testSummary();
  testAiIcons(argv[2][0]>='2');
  testMonitor();
  sessionTests();
  testMonitorIcons(argv[2][0]>='2');
  testHardware(argv[2][0]>='2');
  testAlertTone();
  testLocalCaptionFont();
  testCaptionTurns();
  testSettings(argv[2][0]>='2');
  exchange(static_cast<unsigned short>(atoi(argv[1])),argv[2][0]=='1',argv[2][0]>='2',argv[2][0]=='3');
  WSACleanup();
}
