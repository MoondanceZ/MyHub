// Offline design study. Render the same sample with the S3 glyphs and the current clock.
#include "../S3Voice/ClockPanel.h"
#include "../S3Voice/DayClock.h"
#include "../S3Voice/SettingsPanel.h"
#include "../S3Voice/MonitorPanel.h"
#include "../S3Voice/AiPanel.h"
#include "../S3Voice/SettingsArt.h"
#include "../S3Voice/MonitorIcons.h"
#include "../S3Voice/AiIcons.h"
#include <algorithm>
#include <cstdio>
#include <iterator>
#include <string_view>
#include <cmath>
#include <fstream>
#include <initializer_list>
#include <random>
#include <stdexcept>

namespace {
using namespace rongan;
using Color=uint16_t;
constexpr Color rgb(unsigned c){
  return Color((c>>8&0xf800)|(c>>5&0x7e0)|(c>>3&31));
}
constexpr Color ink=rgb(0x10383b), muted=rgb(0x476466), teal=rgb(0x00776c),
                orange=rgb(0xd75119), paper=rgb(0xfff9eb);
Color frame[480*480];
Color blend(Color a,Color b,double t){
  t=std::clamp(t,0.,1.);
  auto channel=[&](int mask){
    return int((a&mask)*(1-t)+(b&mask)*t+(mask&-mask)*.5)&mask;
  };
  return Color(channel(0xf800)|channel(0x7e0)|channel(31));
}
void paint(int x,int y,Color c,double opacity=1){
  Color& p=frame[y*480+x];
  p=blend(p,c,opacity);
}
void disc(double x,double y,double r,Color c){
  for(int j=int(y-r);j<=y+r+1;j++)for(int i=int(x-r);i<=x+r+1;i++)
    paint(i,j,c,r+.5-std::hypot(i-x,j-y));
}
void line(double x,double y,double u,double v,double r,Color c){
  int n=int(std::hypot(u-x,v-y)*2)+1;
  for(int i=0;i<=n;i++)disc(x+(u-x)*i/n,y+(v-y)*i/n,r,c);
}

// Use the firmware's 4-bit coverage masks against the actual background.
void label(int cx,int cy,Color c,std::initializer_list<int> ids,int spacing=-1){
  int width=-spacing;
  for(int id:ids)width+=art::labels[id][1]+spacing;
  int x=cx-width/2;
  for(int id:ids){
    auto g=art::labels[id];
    int w=g[1],h=g[2];
    for(int j=0;j<h;j++)for(int i=0;i<w;i++){
      int v=art::ink[g[0]+(j*w+i)/2];
      int a=i%2?v&15:v>>4;
      if(a)paint(x+i,cy-h/2+j,c,a/15.);
    }
    x+=w+spacing;
  }
}

struct Peak {int x,y;};
void boat(int x0,int y0,std::minstd_rand& random){
  for(int x=0;x<36;x++){
    int depth=std::min({4,x/2,(35-x)/2});
    for(int y=0;y<depth;y++)paint(x0+x,y0+y,ink,.78);
    if(x%3)paint(x0+x,y0+7+random()%3,teal,.35);
  }
  for(int x=0;x<16;x++)for(int y=0;y<5;y++){
    if(x>1 && x<14 && y>1 && x%5)continue;
    paint(x0+7+x,y0-5+y+int(abs(x-8)*.20),ink,.78);
  }
  disc(x0+28,y0-9,1.5,ink);
  line(x0+28,y0-6,x0+29,y0,1.1,ink);
  line(x0+25,y0-8,x0+31,y0-8,.6,ink);
  line(x0+25,y0-6,x0+41,y0+4,.45,ink);
}
void landscape(bool full){
  std::minstd_rand random(7);
  auto noise=[&](){return int(random()%101)/100.-.5;};
  for(int y=0;y<480;y++)for(int x=0;x<480;x++){
    double t=y<300?(300-y)/300.:(480-y)/180.*std::min(1.,(y-300)/16.);
    frame[y*480+x]=blend(paper,y<300?rgb(0xe1f3ee):rgb(0xc7e6dc),t+noise()*.135);
  }
  // Soft limestone ridges and their broken reflections.
  auto ridge=[&](Color color,int shore,std::initializer_list<Peak> peaks){
    auto b=peaks.begin()+1;
    double grain=0;
    for(int x=0;x<480;x++){
      if(x>b->x)++b;
      auto a=b-1;
      double t=double(x-a->x)/(b->x-a->x);
      grain=grain*.82+noise()*2.1;
      double top=a->y+(b->y-a->y)*(.5-.5*cos(t*waves::pi))+grain;
      for(int y=int(top);y<=shore;y++){
        double fade=(y-top)/(shore+1-top);
        double edge=full?1.:std::clamp((224-hypot(x-240,y-240))/26.,0.,1.);
        paint(x,y,color,(1-.82*fade+noise()*.1)*std::min(1.,1+y-top)*edge);
        if(random()%3)paint(x,2*shore-y,color,.13*fade*edge);
      }
    }
  };
  ridge(rgb(0xa4cfc6),306,{{0,164},{18,188},{43,171},{65,218},{79,221},{111,266},
    {119,273},{163,309},{222,304},{304,308},{363,293},{377,266},{408,207},{422,215},{459,156},{480,184}});
  ridge(rgb(0x68a7a3),310,{{0,205},{14,220},{34,197},{56,243},{63,237},{95,284},
    {110,277},{153,310},{324,315},{386,262},{396,271},{432,186},{452,230},{480,209}});
  ridge(rgb(0x287875),314,{{0,221},{20,258},{39,247},{66,287},{80,282},{110,314},
    {353,317},{403,291},{426,252},{437,258},{464,216},{480,219}});
  for(int i=0;i<125;i++){
    int x=15+random()%420,y=310+random()%31;
    int n=3+random()%28;
    for(int j=0;j<n;j++)paint(x+j,y,i%3?paper:teal,.22*(341-y)/31.);
  }
  if(full){
    // Ripples and a small boat near the far bank.
    for(int i=0;i<80;i++){
      int x=random()%455,y=315+random()%35;
      int width=4+random()%19;
      for(int j=0;j<width;j++)paint(x+j,y,paper,.4);
    }
    boat(276,314,random);
  }
  for(auto p:{Peak{343,211},Peak{362,202},Peak{366,220}}){
    if(full){p.x+=14;p.y-=9;}
    for(int i=-6;i<=6;i++)
      disc(p.x+i,p.y-1.3*sqrt(abs(i))-.14*i,.85,muted);
  }
}
void dial(int second){
  for(int y=0;y<480;y++)for(int x=0;x<480;x++){
    double r=hypot(x-239.5,y-239.5);
    if(r>197)paint(x,y,paper,std::clamp((r-197)/20.,0.,1.)*std::clamp((253-r)/23.,0.,1.));
    if(r>227)paint(x,y,teal,.65*(1.3-abs(r-230)));
  }
  for(int i=0;i<60;i++){
    double a=i*waves::pi/30,s=sin(a),c=-cos(a);
    Color color=i<second?teal:rgb(0x87aaa4);
    if(i==second)disc(240+216*s,240+216*c,5,orange);
    else if(i%5==0)line(240+212*s,240+212*c,240+219*s,240+219*c,1.6,color);
    else disc(240+216*s,240+216*c,1.45,color);
  }
}

// Fixed sample for visual review only, matching the weather and time in main().
void battery(int left,int cy,Color color){
  Color marker[480*18]{};
  desk::Battery{86}.icon(marker,0,9);
  for(int y=0;y<18;y++)for(int x=0;x<32;x++)
    if(marker[480*y+x])paint(left+x,cy-9+y,color);
}
void sun(int cx,int cy){
  for(int i=0;i<12;i++){
    double a=i*waves::pi/6;
    line(cx+26*cos(a),cy+26*sin(a),cx+32*cos(a),cy+32*sin(a),1.9,orange);
  }
  for(int y=-21;y<=21;y++)for(int x=-21;x<=21;x++)
    paint(cx+x,cy+y,blend(rgb(0xffbb35),rgb(0xfa611d),(y+21)/42.),21.5-hypot(x,y));
}
void city(int cx,int cy,Color text,Color accent,Color bg){
  disc(cx,cy-2,6.8,accent);
  for(int i=0;i<10;i++)disc(cx,cy+i,(10-i)*.55,accent);
  disc(cx,cy-2,2.7,bg);
  label(cx+45,cy,text,{art::city});
}
void wind(int left,int cy,Color text,Color accent){
  constexpr int b=art::body;
  for(int i=-1;i<=1;i++){
    int x=left+17+(i==0?7:0),y=cy+6*i;
    line(left,y,x,y,1.2,accent);
    for(double a=0;a<2.8;a+=.2)disc(x+2.8*sin(a),y+(i==1?1:-1)*2.8*(1-cos(a)),1.2,accent);
  }
  label(left+80,cy,text,{b+2,b+14,b+5,b+16,b+15,b+17});
}

void roundStudy(){
  constexpr int h=art::hours,s=art::seconds,d=art::date,t=art::temperature,
                b=art::body,f=art::tiny;
  landscape(false);
  dial(24);
  label(167,81,muted,{b+1,b+2,d,b+1,b+9,d+1},-2);
  label(247,81,teal,{d+8});
  battery(283,81,teal);
  label(345,81,teal,{b+8,b+6,b+13},-2);
  label(215,148,ink,{h+1,h,h+10,h,h+8},-3);
  label(379,174,orange,{s+2,s+4});

  sun(134,237);
  label(242,238,ink,{t+2,t+2,t+11,t+12},-2);
  label(324,239,orange,{art::description});
  city(141,288,ink,teal,paper);
  label(289,288,muted,{b+1,b+2,b+19,b+2,b+4,b+11,b+12},-2);

  disc(115,349,7.7,teal);
  for(int i=0;i<12;i++)disc(115,349-i,(12-i)*.62,teal);
  disc(112,351,1.7,paper);
  label(163,346,ink,{b+6,b+1,b+13});
  for(int y=334;y<=358;y++)paint(240,y,teal,.4);
  wind(261,346,ink,teal);
  label(202,381,muted,{art::source});
  disc(257,381,1.8,muted);
  label(292,381,muted,{f+1,f,f+10,f,f});
  for(int y=401;y<=439;y++)for(int x=170;x<=310;x++)
    paint(x,y,teal,19.5-hypot(std::max(0,abs(x-240)-50),y-420));
  label(231,420,paper,{art::forecast});
  desk::arrow(frame,289,420,true,paper);
}

void save(const char* name){
  std::ofstream out(name,std::ios::binary);
  for(int y=0;y<480;y++)for(int x=0;x<480;x++){
    auto p=frame[y*480+x];
    out.put(char((p>>11)*255/31));
    out.put(char((p>>5&63)*255/63));
    out.put(char((p&31)*255/31));
    out.put(char(-1)); // The glass clips only the corners of the square display.
  }
  out.close();
  if(!out)throw std::runtime_error(name);
}
}

// Feed representative data to the production renderers. Only the historical
// round mockup above has its own layout.
int main() try {
  using deviceui::Theme;
  roundStudy();
  save("build/clock-day.rgba");
  Weather weather{1797645600,22,12,24,61,25,Sky::Clear,true,false,
    {{12,25,Sky::Clear},{14,23,Sky::Partly},{11,20,Sky::Overcast},{9,17,Sky::Drizzle},{10,21,Sky::Partly}}};
  auto now=weather.measured+8*60+24;
  desk::Summary activity;
  activity.online=true;activity.unread=3;
  activity.sources[0].running=2;activity.sources[1].waiting=1;activity.sources[2].running=1;
  activity.sources[3].state=activity.sources[4].state=2;
  desk::Metrics metrics{{360,270,580},560,480,420,19046,32768,13421772,2516582};
  voice::ListeningWave wave{{120,253,163,217,192,87,176,79,106,57,19}};
  for(Theme theme:{Theme::Night,Theme::Mountain,Theme::White}){
    deviceui::State settings;
    settings.theme=theme;settings.menu=deviceui::Menu::Themes;
    settings.wifi=settings.pc=true;settings.opts.timeout=3;
    deviceui::Face(frame).draw(settings,{86});
    save(theme==Theme::Night?"build/clock-picker-night.rgba":
         theme==Theme::Mountain?"build/clock-picker-shan.rgba":"build/clock-picker-white.rgba");
    settings.menu=deviceui::Menu::Main;
    deviceui::Face(frame).draw(settings,{86});
    if(theme==Theme::Night){
      save("build/clock-night-settings.rgba");
      rongan::ClockFace(frame).draw(now,weather,{86});
      save("build/clock-night.rgba");
      continue;
    }
    bool shan=theme==Theme::Mountain;
    save(shan?"build/clock-shan-settings.rgba":"build/clock-settings.rgba");
    daylightUI::DayClock clock(frame,theme);
    clock.draw(now,weather,{86});
    save(shan?"build/clock-landscape.rgba":"build/clock-white.rgba");
    clock.forecast(now,weather);
    save(shan?"build/clock-shan-forecast.rgba":"build/clock-forecast.rgba");
    desk::Face(frame,theme).draw(activity,false);
    save(shan?"build/clock-shan-sessions.rgba":"build/clock-sessions.rgba");
    desk::MonitorFace(frame,theme).draw(metrics,true);
    save(shan?"build/clock-shan-monitor.rgba":"build/clock-monitor.rgba");
    deviceui::Face(frame,theme).listening(wave);
    save(shan?"build/clock-shan-voice.rgba":"build/clock-voice.rgba");
  }
} catch(const std::exception& error){
  std::fprintf(stderr,"%s\n",error.what());
  return 1;
}
