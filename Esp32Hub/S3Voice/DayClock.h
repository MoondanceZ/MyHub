#pragma once
#include <algorithm>
#include <cmath>
#include <cstdio>
#include "DayArt.h"
#include "ClockArt.h"
#include "ClockData.h"
#include "Battery.h"
#include "Utf8Text.h"

namespace daylightUI {
namespace atlas=rongan::art;

struct AlarmPalette {
  Color bg, border, fg, solid;
};

inline AlarmPalette alarmColors(uint8_t level, bool darkBg){
  switch(level){
    case 4: // 红色预警
      return {darkBg?rgb(0x3a1014):rgb(0xfee2e2), rgb(0xef4444),
              darkBg?rgb(0xfca5a5):rgb(0xb91c1c), rgb(0xdc2626)};
    case 3: // 橙色预警
      return {darkBg?rgb(0x381b09):rgb(0xffedd5), rgb(0xf97316),
              darkBg?rgb(0xfdba74):rgb(0xc2410c), rgb(0xea580c)};
    case 2: // 黄色预警
      return {darkBg?rgb(0x332606):rgb(0xfef9c3), rgb(0xeab308),
              darkBg?rgb(0xfde047):rgb(0xa16207), rgb(0xca8a04)};
    default: // 蓝色预警
      return {darkBg?rgb(0x0d2042):rgb(0xdbeafe), rgb(0x3b82f6),
              darkBg?rgb(0x93c5fd):rgb(0x1d4ed8), rgb(0x2563eb)};
  }
}

inline Color aqiColor(uint8_t level, bool darkBg){
  switch(level){
    case 1: return darkBg?rgb(0x34d399):rgb(0x059669); // 优
    case 2: return darkBg?rgb(0x84cc16):rgb(0x65a30d); // 良
    case 3: return darkBg?rgb(0xf59e0b):rgb(0xd97706); // 轻度
    case 4: return darkBg?rgb(0xf97316):rgb(0xea580c); // 中度
    case 5: return darkBg?rgb(0xef4444):rgb(0xdc2626); // 重度
    case 6: return darkBg?rgb(0xc084fc):rgb(0x9333ea); // 严重
    default: return darkBg?rgb(0x8e8e96):rgb(0x50647e);
  }
}

class DayClock:public Canvas {
  using Sky=rongan::Sky;
  using Local=rongan::LocalTime;
  static constexpr int body=atlas::body,tiny=atlas::tiny;

  bool darkMode() const { return p.base==0x0000; }

  struct Text {
    int length=0,width=0,ids[24]{};
    void add(int id){
      if(length==24)return;
      ids[length++]=id;
      width+=int(atlas::labels[id][1])-2;
    }
    void num(int n,int base=body,bool pair=false){
      if(n<0){add(base+10);n=-n;}
      if(n>9||pair)num(n/10,base);
      add(base+n%10);
    }
    void temp(int n,int base=body){
      num(n,base);add(base+11);add(base+12);
    }
    int span(int gap)const{return width+(length-1)*gap+2;}
  };

  void glyph(int id,int left,int cy,Color c){
    auto g=atlas::labels[id];
    auto data=atlas::ink+g[0];
    int w=g[1],h=g[2];
    for(int j=0;j<h;j++)for(int x=0;x<w;x++){
      int v=data[(j*w+x)/2],a=x%2?v&15:v>>4;
      if(a) paint(left+x,cy-h/2+j,c,a/15.f);
    }
  }
  void label(int id,int cx,int cy,Color c){
    glyph(id,cx-int(atlas::labels[id][1])/2,cy,c);
  }
  void text(const Text& run,int cx,int cy,Color c,int gap=0){
    int x=cx-run.span(gap)/2;
    for(int i=0;i<run.length;i++){
      int id=run.ids[i];
      glyph(id,x,cy,c);x+=int(atlas::labels[id][1])-2+gap;
    }
  }
  int utf(const char* s,int x,int cy,Color c,int limit=380,int num=1,int den=1,int align=0){
    return deviceui::utf8::draw(frame,s,x,cy,c,limit,num,den,align);
  }

  void fillRoundRect(int x,int y,int w,int h,int r,Color c,float opacity=1.f){
    if(r*2>w) r=w/2;
    if(r*2>h) r=h/2;
    for(int j=0;j<h;++j){
      int py=y+j;
      if(py<0 || py>=480) continue;
      for(int i=0;i<w;++i){
        int px=x+i;
        if(px<0 || px>=480) continue;
        float dx=0, dy=0;
        if(i<r) dx=float(r-i);
        else if(i>=w-r) dx=float(i-(w-r-1));
        if(j<r) dy=float(r-j);
        else if(j>=h-r) dy=float(j-(h-r-1));
        float dist=hypotf(dx,dy);
        if(dist<=r-0.5f) paint(px,py,c,opacity);
        else if(dist<r+0.5f) paint(px,py,c,opacity*(r+0.5f-dist));
      }
    }
  }

  void strokeRoundRect(int x,int y,int w,int h,int r,float strokeW,Color c,float opacity=1.f){
    if(r*2>w) r=w/2;
    if(r*2>h) r=h/2;
    float inner=float(r)-strokeW;
    for(int j=0;j<h;++j){
      int py=y+j;
      if(py<0 || py>=480) continue;
      for(int i=0;i<w;++i){
        int px=x+i;
        if(px<0 || px>=480) continue;
        bool onEdge=i<r+int(strokeW)+1 || i>=w-r-int(strokeW)-1 || j<r+int(strokeW)+1 || j>=h-r-int(strokeW)-1;
        if(!onEdge) continue;
        float dx=0, dy=0;
        if(i<r) dx=float(r-i);
        else if(i>=w-r) dx=float(i-(w-r-1));
        if(j<r) dy=float(r-j);
        else if(j>=h-r) dy=float(j-(h-r-1));
        float dist=hypotf(dx,dy);
        if(dist>=inner-0.5f && dist<=r+0.5f){
          float aOut=(std::min)(1.f,r+0.5f-dist);
          float aIn=(std::min)(1.f,dist-(inner-0.5f));
          paint(px,py,c,opacity*(std::min)(aOut,aIn));
        }
      }
    }
  }

  void time(const Local& t,bool hasAlarm){
    constexpr int h=atlas::hours;
    int cy=p.scenic?(hasAlarm?118:128):(hasAlarm?128:139);
    Text hm;
    if(t.month){
      hm.num(t.hour,h,true);hm.add(h+10);hm.num(t.minute,h,true);
    }else for(int i=0;i<5;i++)hm.add(h+(i==2?10:11));
    int left=t.month?48:75;
    for(int n=0;n<hm.length;n++){
      auto g=atlas::labels[hm.ids[n]];
      int w=g[1],height=g[2];
      auto value=[&](int i,int j){
        int v=atlas::ink[g[0]+(j*w+i)/2];
        return i%2?v&15:v>>4;
      };
      for(int j=0;j*25<(height-1)*31;j++)for(int i=0;i*25<(w-1)*31;i++){
        int u=i*25/31,v=j*25/31,a=i*25%31,b=j*25%31;
        int top=value(u,v)*(31-a)+value(u+1,v)*a;
        int bottom=value(u,v+1)*(31-a)+value(u+1,v+1)*a;
        int alpha=top*(31-b)+bottom*b;
        if(alpha)paint(left+i,cy-71+j,p.text,alpha/(31.f*31*15));
      }
      left+=((w-3)*31+12)/25;
    }
    if(t.month){
      Text ss;ss.num(t.second,atlas::seconds,true);
      text(ss,415,cy+36,p.scenic?orange:p.action,1);
    }
    if(!p.scenic){
      int tickY=hasAlarm?204:218;
      for(int i=0;i<60;i++){
        float x=43+394.f*i/59;
        int size=i%5?3:7;
        if(t.month && i==t.second)disc(x,tickY,4.3f,p.base?orange:rgb(0xfb923c));
        else line(x,tickY-size,x,tickY+size,.85f,i<t.second?p.action:(p.base?rgb(0xb1c5db):rgb(0x3f3f48)));
      }
    }
  }

  // Original teardrop pin icon + dynamic Chinese city name (right-aligned to rightX)
  void cityRight(const char* name,int rightX,int y,int num=7,int den=8){
    const char* labelText=(name && name[0])?name:"定位中";
    int textLeft=utf(labelText,rightX,y,p.text,160,num,den,1);
    int px=textLeft-14;
    disc(px,y-2,6.5f,p.action);
    for(int i=0;i<9;i++) disc(px,y+i,(9-i)*.55f,p.action);
    disc(px,y-2,2.5f,p.base);
  }

  void cityCentered(const char* name,int cx,int y){
    const char* labelText=(name && name[0])?name:"定位中";
    int tw=deviceui::utf8::measure(labelText,7,8);
    int px=cx-tw/2-12;
    disc(px,y-2,6.5f,p.action);
    for(int i=0;i<9;i++) disc(px,y+i,(9-i)*.55f,p.action);
    disc(px,y-2,2.5f,p.base);
    utf(labelText,px+15,y,p.text,200,7,8,-1);
  }

  // Original droplet icon with highlight dot
  void dropletIcon(int cx,int cy){
    auto drop=p.scenic?p.good:p.cool;
    disc(cx,cy+3,7.3f,drop);
    for(int i=0;i<11;i++) disc(cx,cy+3-i,(11-i)*.62f,drop);
    disc(cx-2.5f,cy+5,1.7f,p.base);
  }

  // Original 3-line curled breeze icon
  void windIcon(int cx,int cy){
    for(int i=-1;i<=1;i++){
      int x=cx+6+(i==0?5:0), row=cy+6*i;
      line(cx-10,row,x,row,1.2f,p.good);
      for(float a=0;a<2.8f;a+=.22f)
        disc(x+2.6f*sinf(a),row+(i==1?1:-1)*2.6f*(1-cosf(a)),1.15f,p.good);
    }
  }

  // Matching clean AQI leaf icon
  void aqiLeafIcon(int cx,int cy,Color c){
    // Leaf contour + inner vein matching windIcon's 1.25px stroke aesthetic
    line(cx-7,cy+6,cx+5,cy-6,1.15f,c);
    for(int step=0;step<=16;++step){
      float t=step/16.f;
      // Upper arch
      float ux=cx-7+15*t;
      float uy=cy+5-12*t-5.5f*sinf(t*waves::pi);
      disc(ux,uy,1.1f,c);
      // Lower arch
      float lx=cx-6+14*t;
      float ly=cy+6-13*t+5.2f*sinf(t*waves::pi);
      disc(lx,ly,1.1f,c);
    }
  }

  void sunRiseIcon(int cx,int cy,Color c,bool isSet){
    line(cx-8,cy+4,cx+8,cy+4,1.1f,c);
    for(int deg=0;deg<=180;deg+=12){
      float a=deg*waves::pi/180.f;
      disc(cx-5*cosf(a),cy+4-5*sinf(a),1.1f,c);
    }
    if(isSet){
      line(cx,cy-6,cx,cy-1,1.0f,c);
      line(cx-2.5f,cy-3,cx,cy-0.5f,1.0f,c);
      line(cx+2.5f,cy-3,cx,cy-0.5f,1.0f,c);
    }else{
      line(cx,cy-1,cx,cy-6,1.0f,c);
      line(cx-2.5f,cy-3.5f,cx,cy-6,1.0f,c);
      line(cx+2.5f,cy-3.5f,cx,cy-6,1.0f,c);
    }
  }

  void weatherIcon(int x,int y,Sky id,bool day,bool compact,float scaleOverride=0.f){
    if(id==Sky::Unknown){
      line(x-10,y,x+10,y,2,p.sub);return;
    }
    if(id==Sky::Clear && day && !compact && scaleOverride==0.f){sun(x,y);return;}
    float s=scaleOverride>0.f?scaleOverride:(compact?1.f:1.55f);
    if(id==Sky::Clear || id==Sky::Partly){
      int cx=x-int((id==Sky::Clear?0:8)*s), cy=y-int((id==Sky::Clear?0:7)*s);
      int r=int((id==Sky::Clear?12:8.5f)*s);
      if(r<5) r=5;
      if(day){
        for(int j=0;j<8;j++){
          float a=j*waves::pi/4;
          line(cx+(r+3)*cosf(a),cy+(r+3)*sinf(a),cx+(r+6)*cosf(a),cy+(r+6)*sinf(a),1.2f,orange);
        }
        disc(cx,cy,r,rgb(0xffa518));
      }else{
        for(int j=-r;j<=r;j++)for(int i=-r;i<=r;i++)
          if(i*i+j*j<=r*r && (i-r/2)*(i-r/2)+(j+r/3)*(j+r/3)>r*r)
            paint(cx+i,cy+j,p.cool);
      }
      if(id==Sky::Clear)return;
    }
    int cy=y+int((id==Sky::Partly?3:id==Sky::Overcast?0:-7)*s);
    Color cloud=p.scenic?rgb(0x77949a):p.base?rgb(0x819dbd):rgb(0x9ca3af);
    if(id==Sky::Partly)cloud=p.scenic?rgb(0x87beb7):p.base?rgb(0x91c3f7):rgb(0xb4c2d4);
    line(x-10*s,cy+4*s,x+12*s,cy+4*s,7.5f*s,cloud);
    disc(x,cy-s,11.5f*s,cloud);
    if(id==Sky::Fog){
      line(x-14*s,y+10*s,x+9*s,y+10*s,1.5f*s,p.sub);
      line(x-9*s,y+15*s,x+14*s,y+15*s,1.5f*s,p.sub);
    }else if(id==Sky::Storm){
      line(x+2*s,y+5*s,x-4*s,y+12*s,1.9f*s,orange);
      line(x-4*s,y+12*s,x+4*s,y+12*s,1.9f*s,orange);
      line(x+4*s,y+12*s,x-2*s,y+19*s,1.9f*s,orange);
    }else if(id==Sky::Drizzle||id==Sky::Rain||id==Sky::Snow){
      for(int i=-1;i<=1;i++){
        float cx=x+i*11*s;
        if(id==Sky::Snow){
          line(cx-3*s,y+13*s,cx+3*s,y+13*s,s,p.cool);
          line(cx,y+10*s,cx,y+16*s,s,p.cool);
        }else line(cx+2*s,y+10*s,cx-s,y+16*s,1.5f*s,p.cool);
        if(id==Sky::Rain)disc(cx-3*s,y+20*s,1.5f*s,p.cool);
      }
    }
  }

  void pageDots(int activeIndex,int y=448){
    disc(232,y,activeIndex==0?4.2f:3.2f,activeIndex==0?p.action:p.rule);
    disc(248,y,activeIndex==1?4.2f:3.2f,activeIndex==1?p.action:p.rule);
  }

  void drawAlarmPill(const rongan::WeatherAlarm& alarm,int y){
    auto ap=alarmColors(alarm.level,darkMode());
    int x=42, w=396, h=40;
    fillRoundRect(x,y,w,h,20,ap.bg,darkMode()?0.92f:0.95f);
    strokeRoundRect(x,y,w,h,20,1.4f,ap.border,0.9f);
    disc(x+22,y+20,8,ap.solid);
    utf("!",x+22,y+20,0xffff,16,3,4,0);
    utf(alarm.title,x+38,y+20,ap.fg,240,3,4,-1);
    if(alarm.timeText[0]) utf(alarm.timeText,x+w-18,y+20,ap.fg,90,2,3,1);
  }

public:
  using Canvas::Canvas;

  void draw(int64_t now,const rongan::Weather& w,desk::Battery battery={}){
    background(Scene::clock);
    Color warm=p.base?orange:rgb(0xfb923c);
    Local t(now);
    const bool valid=w.valid(now);
    const bool hasAlarm=valid && w.alarm.active;

    // 1. Original top bar: date + weekday + battery
    if(t.month){
      Text date;date.num(t.month);date.add(atlas::date);date.num(t.day);date.add(atlas::date+1);
      text(date,44+date.span(0)/2,48,p.text);
      label(atlas::date+2+t.weekday,84+date.span(0),48,p.action);
    }else label(atlas::state,103,48,warm);
    if(battery.valid()){
      Text level;level.num(battery.percent());level.add(body+13);
      auto c=battery.charging()?p.action:battery.percent()<=10?(p.base?rgb(0xc32628):rgb(0xf87171)):battery.percent()<=20?warm:p.good;
      int width=level.span(0);
      battery.icon(frame,438-width-39,48,c,p.base);
      text(level,438-width/2,48,c);
    }

    // 2. Original large clock + 60-tick ruler
    time(t,hasAlarm);

    if(valid){
      // 3. Original hero weather row
      int sy=p.scenic?(hasAlarm?236:256):(hasAlarm?268:292);
      Text temp;temp.temp(w.temperature,atlas::temperature);
      int desc=atlas::description+int(w.sky);
      weatherIcon(76,sy-2,w.sky,w.daylight,false);
      int tempLeft=120;
      text(temp,tempLeft+temp.span(0)/2,sy+2,p.text);
      glyph(desc,tempLeft+temp.span(0)+14,sy+2,w.daylight?warm:p.cool);

      bool range=rongan::dayNumber(now)==rongan::dayNumber(w.measured);
      cityRight(w.cityName,438,range?sy-12:sy+2,7,8);
      if(range){
        Text limits;limits.num(w.low);limits.add(body+19);limits.temp(w.high);
        text(limits,438-limits.span(0)/2,sy+18,p.sub,limits.length>7?-1:0);
      }

      // 4. Original-style borderless metric strip: Droplet | Breeze | AQI Leaf
      int my=p.scenic?(hasAlarm?324:362):(hasAlarm?346:388);
      char humBuf[12];
      snprintf(humBuf,sizeof(humBuf),"%d%%",w.humidity);
      char windBuf[20];
      if(w.windLabel[0]) snprintf(windBuf,sizeof(windBuf),"%s",w.windLabel);
      else snprintf(windBuf,sizeof(windBuf),"%d.%dm/s",w.windTenths/10,w.windTenths%10);

      if(w.aqi>0){
        // 3 balanced columns across 40..440
        int c1=106, c2=240, c3=376;
        int hw=deviceui::utf8::measure(humBuf,5,6);
        dropletIcon(c1-hw/2-12,my-1);
        utf(humBuf,c1-hw/2+4,my,p.text,88,5,6,-1);

        for(int i=-12;i<=12;i++) paint(173,my+i,p.good,.34f);

        int ww=deviceui::utf8::measure(windBuf,5,6);
        windIcon(c2-ww/2-12,my);
        utf(windBuf,c2-ww/2+6,my,p.text,105,5,6,-1);

        for(int i=-12;i<=12;i++) paint(307,my+i,p.good,.34f);

        Color ac=aqiColor(w.aqiLevel?w.aqiLevel:rongan::aqiLevelFromValue(w.aqi),darkMode());
        char aqiNum[16];
        snprintf(aqiNum,sizeof(aqiNum),"%u",unsigned(w.aqi));
        const char* lvStr=rongan::aqiLabel(w.aqiLevel?w.aqiLevel:rongan::aqiLevelFromValue(w.aqi));
        int aw=deviceui::utf8::measure(aqiNum,5,6)+(lvStr[0]?deviceui::utf8::measure(lvStr,2,3)+4:0);
        int aLeft=c3-aw/2-8;
        aqiLeafIcon(aLeft,my,ac);
        utf(aqiNum,aLeft+15,my,p.text,60,5,6,-1);
        if(lvStr[0]) utf(lvStr,aLeft+15+deviceui::utf8::measure(aqiNum,5,6)+4,my+1,ac,52,2,3,-1);
      }else{
        // Clean 2-column fallback when AQI unavailable (Open-Meteo fallback)
        int hw=deviceui::utf8::measure(humBuf,5,6);
        dropletIcon(148-hw/2-12,my-1);
        utf(humBuf,148-hw/2+4,my,p.text,110,5,6,-1);
        for(int i=-12;i<=12;i++) paint(240,my+i,p.good,.34f);
        int ww=deviceui::utf8::measure(windBuf,5,6);
        windIcon(332-ww/2-12,my);
        utf(windBuf,332-ww/2+6,my,p.text,130,5,6,-1);
      }

      // 5. Bottom: ONLY active national-standard warning pill; zero footer source text!
      if(hasAlarm) drawAlarmPill(w.alarm,398);
    }else{
      cityCentered(w.cityName,240,260);
      label(atlas::state+(w.failed||w.measured?2:1),240,p.scenic?356:326,w.failed?orange:p.sub);
    }
  }

  // Subpage 1: Today Hourly Curve + 6 Time Slots + Alarm/Sunrise Strip
  void hourly(int64_t now,const rongan::Weather& w){
    background(Scene::forecast);
    utf("今日分时段",40,46,p.text,180,1,1,-1);
    cityRight(w.cityName,440,46,7,8);
    divider(74);

    if(!w.valid(now)){
      label(now<rongan::epochStart?atlas::state:atlas::forecast+(!w.measured&&!w.failed?2:3),240,240,w.failed?orange:p.sub);
      pageDots(0);
      return;
    }

    Color warm=p.base?orange:rgb(0xfb923c);
    Color cardBg=darkMode()?rgb(0x11131a):(p.scenic?rgb(0xf2faf8):0xffff);
    Color cardBorder=darkMode()?rgb(0x242836):(p.scenic?rgb(0xbfd8d2):rgb(0xdce6f4));
    int chartTop=90;

    if(w.alarm.active){
      auto ap=alarmColors(w.alarm.level,darkMode());
      fillRoundRect(38,chartTop,404,64,14,ap.bg,0.95f);
      strokeRoundRect(38,chartTop,404,64,14,1.3f,ap.border,0.9f);
      disc(58,chartTop+21,7,ap.solid);
      utf("!",58,chartTop+21,0xffff,14,2,3,0);
      utf(w.alarm.title,72,chartTop+21,ap.fg,240,3,4,-1);
      if(w.alarm.timeText[0]) utf(w.alarm.timeText,428,chartTop+21,ap.fg,90,2,3,1);
      utf(w.alarm.tip,52,chartTop+47,p.text,378,2,3,-1);
      chartTop+=78;
    }else{
      int sy=chartTop+14;
      if(w.sunriseMin && w.sunsetMin){
        char sr[12], ss[12];
        snprintf(sr,sizeof(sr),"%02u:%02u",unsigned(w.sunriseMin/60),unsigned(w.sunriseMin%60));
        snprintf(ss,sizeof(ss),"%02u:%02u",unsigned(w.sunsetMin/60),unsigned(w.sunsetMin%60));
        sunRiseIcon(52,sy,warm,false);
        utf(sr,66,sy+1,p.sub,72,2,3,-1);
        sunRiseIcon(136,sy,p.cool,true);
        utf(ss,150,sy+1,p.sub,72,2,3,-1);
      }
      if(w.aqi>0){
        uint8_t lv=w.aqiLevel?w.aqiLevel:rongan::aqiLevelFromValue(w.aqi);
        Color ac=aqiColor(lv,darkMode());
        char abuf[32];
        snprintf(abuf,sizeof(abuf),"AQI %u %s",unsigned(w.aqi),rongan::aqiLabel(lv));
        int left=utf(abuf,440,sy+1,ac,180,2,3,1);
        aqiLeafIcon(left-14,sy,ac);
      }
      chartTop+=38;
    }

    int count=w.hourlyCount;
    if(count<2){
      utf("暂无分时段数据",240,250,p.sub,260,7,8,0);
      pageDots(0);
      return;
    }
    if(count>rongan::hourlySlots) count=rongan::hourlySlots;

    int minT=100, maxT=-100;
    for(int i=0;i<count;++i){
      minT=(std::min)(minT,int(w.hourly[i].temp));
      maxT=(std::max)(maxT,int(w.hourly[i].temp));
    }

    int chartH=w.alarm.active?96:116;
    int chartL=58, chartR=422;
    float px[rongan::hourlySlots]{}, py[rongan::hourlySlots]{};
    for(int i=0;i<count;++i){
      px[i]=chartL+float(chartR-chartL)*i/float(count-1);
      float norm=(maxT==minT)?0.5f:float(w.hourly[i].temp-minT)/float(maxT-minT);
      py[i]=float(chartTop+chartH-18)-norm*float(chartH-42);
    }

    // Smooth curve with subtle area wash below
    int bottomY=chartTop+chartH-4;
    for(int i=0;i<count-1;++i){
      int steps=24;
      float x0=px[i], y0=py[i], x1=px[i+1], y1=py[i+1];
      float mx=(x0+x1)*0.5f;
      for(int s=0;s<=steps;++s){
        float t=s/float(steps);
        float mt=1.f-t;
        // Horizontal cubic Hermite S-curve between slot points
        float cx=mt*mt*mt*x0 + 3*mt*mt*t*mx + 3*mt*t*t*mx + t*t*t*x1;
        float cy=mt*mt*mt*y0 + 3*mt*mt*t*y0 + 3*mt*t*t*y1 + t*t*t*y1;
        int ix=int(cx+0.5f), iy=int(cy+0.5f);
        for(int fy=iy+2; fy<bottomY; ++fy){
          float fade=1.f-float(fy-iy)/float((std::max)(1,bottomY-iy));
          paint(ix,fy,warm,0.18f*fade*fade);
        }
        disc(cx,cy,1.7f,warm);
      }
    }

    // Nodes + temperature labels above curve
    for(int i=0;i<count;++i){
      bool isPeak=w.hourly[i].temp==maxT && maxT!=minT;
      bool isLow=w.hourly[i].temp==minT && maxT!=minT;
      Color dotC=isPeak?warm:isLow?p.cool:p.action;
      disc(px[i],py[i],isPeak||isLow?5.8f:4.5f,p.base);
      disc(px[i],py[i],isPeak||isLow?4.3f:3.2f,dotC);
      char tb[12];
      snprintf(tb,sizeof(tb),"%d°",int(w.hourly[i].temp));
      utf(tb,int(px[i]),int(py[i])-16,p.text,52,2,3,0);
    }

    // 6 Hourly Slot Cards
    int stripY=chartTop+chartH+10;
    int stripH=124;
    int gap=6;
    int totalW=404;
    int slotW=(totalW-gap*(count-1))/count;
    for(int i=0;i<count;++i){
      const auto& sl=w.hourly[i];
      int sx=38+i*(slotW+gap);
      int cx=sx+slotW/2;
      fillRoundRect(sx,stripY,slotW,stripH,12,cardBg,p.scenic?0.78f:1.f);
      strokeRoundRect(sx,stripY,slotW,stripH,12,i==0?1.6f:1.f,i==0?p.action:cardBorder,1.f);
      char hb[12];
      snprintf(hb,sizeof(hb),"%02u时",unsigned(sl.hour));
      utf(hb,cx,stripY+21,i==0?p.action:p.sub,slotW-4,2,3,0);
      weatherIcon(cx,stripY+58,sl.sky,sl.daylight,true,0.72f);
      char tb[12];
      snprintf(tb,sizeof(tb),"%d°",int(sl.temp));
      utf(tb,cx,stripY+92,p.text,slotW-4,3,4,0);
      if(sl.wind[0]) utf(sl.wind,cx,stripY+111,p.sub,slotW-2,7,12,0);
    }

    pageDots(0);
  }

  // Subpage 2: 5-Day Forecast (clean, with AQI color dots & minimal page dots)
  void forecast(int64_t now,const rongan::Weather& w){
    background(Scene::forecast);
    utf("未来 5 天",40,46,p.text,180,1,1,-1);
    cityRight(w.cityName,440,46,7,8);
    divider(74);

    int minT=100,maxT=-100;
    for(int i=1;i<=5;i++){
      auto d=w.forecast(now,i);
      if(d.sky==Sky::Unknown)continue;
      minT=(std::min)(minT,int(d.low));maxT=(std::max)(maxT,int(d.high));
    }
    if(minT>maxT){
      label(now<rongan::epochStart?atlas::state:atlas::forecast+(!w.measured&&!w.failed?2:3),240,240,w.failed?orange:p.sub);
      pageDots(1);
      return;
    }

    for(int i=0;i<5;i++){
      int y=114+i*66;
      auto d=w.forecast(now,i+1);
      Local date(now+86400*(i+1));
      label(i?atlas::date+2+date.weekday:atlas::forecast+1,66,y-9,i?p.text:p.action);
      Text md;md.num(date.month,tiny,true);md.add(tiny+11);md.num(date.day,tiny,true);
      text(md,66,y+15,p.sub,1);
      weatherIcon(124,y,d.sky,true,true);
      label(atlas::summary+int(d.sky),180,y,p.text);
      if(d.aqi>0 || d.aqiLevel>0){
        uint8_t lv=d.aqiLevel?d.aqiLevel:rongan::aqiLevelFromValue(d.aqi);
        disc(228,y,4.3f,aqiColor(lv,darkMode()));
      }
      if(d.sky!=Sky::Unknown){
        Text lo,hi;lo.num(d.low);lo.add(body+11);hi.num(d.high);hi.add(body+11);
        text(lo,268-lo.span(0)/2,y,p.action);
        text(hi,394+hi.span(0)/2,y,p.base?orange:rgb(0xfb923c));
        auto pos=[&](int n){return minT==maxT?48:94*(n-minT)/(maxT-minT);};
        line(282,y,380,y,3.8f,p.rule);
        for(int x=pos(d.low);x<=pos(d.high);x++)disc(284+x,y,3.8f,blend(p.cool,rgb(0xff922c),x/94.f));
      }
      if(i<4) divider(y+33);
    }
    pageDots(1);
  }
};
}
