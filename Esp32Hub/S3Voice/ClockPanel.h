#pragma once
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <string.h>
#include "WavePanel.h"
#include "ClockData.h"
#include "ClockArt.h"
#include "PanelRim.h"
#include "Battery.h"
#include "Utf8Text.h"
#include "DayClock.h"

namespace rongan {
// Circular dark dial theme ("圆盘") renderer on the 480x480 PSRAM framebuffer.
class ClockFace {
  uint16_t* pixels;
  static constexpr uint16_t white=0xffff, dim=0x9516, mint=desk::accents::mint,
    blue=desk::accents::blue, gold=0xfe49, cardBg=0x08a3, cardBorder=0x1989, rule=0x1968;

  struct Text {
    int length=0, width=0;
    int ids[24]{};
    void add(int id){
      if(length>=24) return;
      ids[length++]=id;
      width+=int(art::labels[id][1])-2;
    }
    void number(int value,int base=art::body){
      if(value<0){add(base+10);value=-value;}
      if(value>=10) number(value/10,base);
      add(base+value%10);
    }
    void pair(int value,int base){
      add(base+value/10%10);
      add(base+value%10);
    }
  };

  void paint(int x,int y,uint16_t c,float a=1.f){
    if(unsigned(x)>=480 || unsigned(y)>=480 || a<=0) return;
    int dx=x-240, dy=y-240;
    if(dx*dx+dy*dy>228*228) return; // clip cleanly inside circular bezel
    pixels[y*480+x]=a>=1.f?c:waves::mix(pixels[y*480+x],c,int(a*256));
  }
  void disc(float cx,float cy,float r,uint16_t c){
    for(int j=int(cy-r);j<=int(cy+r)+1;++j)
      for(int i=int(cx-r);i<=int(cx+r)+1;++i)
        paint(i,j,c,r+0.5f-hypotf(i-cx,j-cy));
  }
  void line(float x0,float y0,float x1,float y1,float r,uint16_t c){
    int n=int(hypotf(x1-x0,y1-y0)*2)+1;
    for(int i=0;i<=n;++i) disc(x0+(x1-x0)*i/n,y0+(y1-y0)*i/n,r,c);
  }
  void fillRoundRect(int x,int y,int w,int h,int r,uint16_t c){
    if(r*2>w) r=w/2;
    if(r*2>h) r=h/2;
    for(int j=0;j<h;++j) for(int i=0;i<w;++i){
      float dx=i<r?float(r-i):i>=w-r?float(i-(w-r-1)):0.f;
      float dy=j<r?float(r-j):j>=h-r?float(j-(h-r-1)):0.f;
      float d=hypotf(dx,dy);
      if(d<=r-0.5f) paint(x+i,y+j,c,1.f);
      else if(d<r+0.5f) paint(x+i,y+j,c,r+0.5f-d);
    }
  }
  void strokeRoundRect(int x,int y,int w,int h,int r,float sw,uint16_t c){
    if(r*2>w) r=w/2;
    if(r*2>h) r=h/2;
    float inner=float(r)-sw;
    for(int j=0;j<h;++j) for(int i=0;i<w;++i){
      if(i>=r+int(sw)+1 && i<w-r-int(sw)-1 && j>=r+int(sw)+1 && j<h-r-int(sw)-1) continue;
      float dx=i<r?float(r-i):i>=w-r?float(i-(w-r-1)):0.f;
      float dy=j<r?float(r-j):j>=h-r?float(j-(h-r-1)):0.f;
      float d=hypotf(dx,dy);
      if(d>=inner-0.5f && d<=r+0.5f)
        paint(x+i,y+j,c,(std::min)((std::min)(1.f,r+0.5f-d),(std::min)(1.f,d-(inner-0.5f))));
    }
  }
  void dot(int cx,int cy,int r,uint16_t color){
    for(int y=-r;y<=r;y++) for(int x=-r;x<=r;x++)
      if(x*x+y*y<=r*r && unsigned(cx+x)<480 && unsigned(cy+y)<480)
        pixels[(cy+y)*480+cx+x]=color;
  }
  void glyph(int id,int left,int cy,uint16_t color){
    const auto* g=art::labels[id];
    const auto* src=art::ink+g[0];
    int w=int(g[1]), h=int(g[2]), top=cy-h/2;
    for(int y=0;y<h;y++) for(int x=0;x<w;x+=2){
      unsigned b=*src++;
      if(b>>4 && unsigned(left+x)<480 && unsigned(top+y)<480)
        pixels[(top+y)*480+left+x]=waves::mix(pixels[(top+y)*480+left+x],color,(b>>4)*17+1);
      if((b&15) && unsigned(left+x+1)<480 && unsigned(top+y)<480)
        pixels[(top+y)*480+left+x+1]=waves::mix(pixels[(top+y)*480+left+x+1],color,(b&15)*17+1);
    }
  }
  void label(int id,int cx,int cy,uint16_t color){ glyph(id,cx-int(art::labels[id][1])/2,cy,color); }
  void text(const Text& run,int x,int cy,uint16_t color,int tighten=2){
    for(int i=0;i<run.length;i++){
      int id=run.ids[i];
      glyph(id,x,cy,color);
      x+=int(art::labels[id][1])-tighten;
    }
  }
  int utf(const char* s,int x,int cy,uint16_t c,int limit=340,int num=1,int den=1,int align=0){
    return deviceui::utf8::draw(pixels,s,x,cy,c,limit,num,den,align);
  }
  void dial(const LocalTime& t,desk::Battery battery,bool hasAlarm){
    desk::drawRim(pixels);
    const int y=66;
    Text date,level;
    int dayOffset=0, width=int(art::labels[art::state][1]);
    if(t.month){
      date.number(t.month);date.add(art::date);date.number(t.day);date.add(art::date+1);
      dayOffset=date.width+11;
      width=dayOffset+int(art::labels[art::date+2+t.weekday][1]);
    }
    const int tighten=3;
    if(battery.valid()){
      level.number(battery.percent());level.add(art::body+13);
      level.width-=(level.length-1)*(tighten-2);
    }
    int total=width+(level.length?51+level.width:0);
    int left=240-total/2;
    if(t.month){
      text(date,left,y,white);
      glyph(art::date+2+t.weekday,left+dayOffset,y,dim);
    }else glyph(art::state,left,y,gold);
    if(level.length){
      battery.icon(pixels,left+width+14,y);
      text(level,left+width+51,y,battery.color(),tighten);
    }
    Text hm,ss;
    if(t.month){
      hm.pair(t.hour,art::hours);hm.add(art::hours+10);hm.pair(t.minute,art::hours);
      ss.pair(t.second,art::seconds);
    }else{
      for(int i=0;i<5;i++)hm.add(art::hours+(i==2?10:11));
    }
    int timeLeft=240-(hm.width+ss.width+(t.month?9:0))/2;
    int ty=hasAlarm?140:148;
    text(hm,timeLeft,ty,white);
    text(ss,timeLeft+hm.width+9,ty+27,mint);
    int ry=hasAlarm?198:208;
    for(int x=93;x<=387;x++) pixels[ry*480+x]=waves::shade(0x328c,256-waves::absolute(240-x)*3/2);
  }
  void picture(int id,int cx,int cy,int radius=44){
    const auto* p=art::runs+art::offsets[id];
    int left=0;
    uint16_t color=0;
    for(int y=cy-radius;y<cy+radius;y++) for(int x=cx-radius;x<cx+radius;x++){
      if(!left){left=*p++;color=*p++;}
      if(color && unsigned(x)<480 && unsigned(y)<480) pixels[y*480+x]=color;
      --left;
    }
  }
  void locationRight(const char* name,int rightX,int y,int num=3,int den=4){
    const char* s=(name && name[0])?name:"定位中";
    int textLeft=utf(s,rightX,y,white,150,num,den,1);
    int px=textLeft-13;
    dot(px,y-2,6,blue);
    for(int i=0;i<8;i++) dot(px,y+i,(8-i)/2,blue);
    dot(px,y-2,2,0);
  }
  void locationCenter(const char* name,int cx,int y){
    const char* s=(name && name[0])?name:"定位中";
    int w=deviceui::utf8::measure(s,3,4);
    int px=cx-w/2-10;
    dot(px,y-2,6,blue);
    for(int i=0;i<8;i++) dot(px,y+i,(8-i)/2,blue);
    dot(px,y-2,2,0);
    utf(s,px+13,y,white,180,3,4,-1);
  }
  void dropletIcon(int cx,int cy){
    dot(cx,cy+2,7,blue);
    for(int i=0;i<11;i++) dot(cx,cy+2-i,(11-i)*2/3,blue);
    dot(cx-3,cy+4,2,white);
  }
  void windIcon(int cx,int cy){
    for(int i=-1;i<=1;i++){
      int end=cx+(i==0?8:3);
      for(int x=cx-9;x<=end;x++) dot(x,cy+i*5,1,mint);
      dot(end+1,cy+i*5+(i==1?2:-2),1,mint);
    }
  }
  void aqiLeafIcon(int cx,int cy,uint16_t c){
    line(float(cx-6),float(cy+5),float(cx+5),float(cy-5),1.1f,c);
    for(int s=0;s<=12;++s){
      float t=s/12.f;
      disc(cx-6+13*t,cy+4-10*t-4.5f*sinf(t*waves::pi),1.0f,c);
      disc(cx-5+12*t,cy+5-11*t+4.2f*sinf(t*waves::pi),1.0f,c);
    }
  }
  void pageDots(int activeIndex,int y=424){
    disc(232,float(y),activeIndex==0?4.f:3.f,activeIndex==0?blue:rule);
    disc(248,float(y),activeIndex==1?4.f:3.f,activeIndex==1?blue:rule);
  }
  void forecastRow(int row,const LocalTime& date,const Daily& day,int minimum,int maximum){
    const int y=118+row*58;
    label(row?art::date+2+date.weekday:art::forecast+1,106,y-9,row?white:mint);
    Text md;
    md.pair(date.month,art::tiny);md.add(art::tiny+11);md.pair(date.day,art::tiny);
    text(md,106-md.width/2,y+14,dim);
    picture(11+int(day.sky),160,y,22);
    label(art::summary+int(day.sky),208,y,day.sky==Sky::Unknown?dim:white);
    if(day.aqi>0 || day.aqiLevel>0){
      uint8_t lv=day.aqiLevel?day.aqiLevel:aqiLevelFromValue(day.aqi);
      disc(244,float(y),4.f,daylightUI::aqiColor(lv,true));
    }
    if(day.sky!=Sky::Unknown){
      Text lo,hi;
      lo.number(day.low);lo.add(art::body+11);
      hi.number(day.high);hi.add(art::body+11);
      text(lo,295-lo.width,y,blue);
      text(hi,346,y,gold);
      auto position=[&](int temp){
        return maximum==minimum?16:(temp-minimum)*32/(maximum-minimum);
      };
      int start=position(day.low),end=position(day.high);
      for(int x=0;x<=32;x++)dot(304+x,y,2,0x1926);
      for(int x=start;x<=end;x++)dot(304+x,y,2,waves::mix(blue,gold,x*8));
    }else{
      for(int x=309;x<=331;x++)pixels[y*480+x]=dim;
    }
    if(row+1<forecastDays)
      for(int x=84;x<=396;x++)pixels[(y+29)*480+x]=0x10e5;
  }

public:
  explicit ClockFace(uint16_t* frame):pixels(frame){}

  void draw(int64_t now,const Weather& w,desk::Battery battery={}){
    memset(pixels,0,480*480*sizeof(uint16_t));
    bool valid=w.valid(now);
    bool hasAlarm=valid && w.alarm.active;
    dial(LocalTime(now),battery,hasAlarm);
    if(!valid){
      picture(10,240,265);
      locationCenter(w.cityName,240,326);
      label(art::state+(w.failed || w.measured?2:1),240,368,w.failed?gold:dim);
      return;
    }
    int id=int(w.sky);
    int wy=hasAlarm?254:270;
    picture(id<=1?2*id+!w.daylight:id+2,98,wy);
    Text temp;
    temp.number(w.temperature,art::temperature);
    temp.add(art::temperature+11);temp.add(art::temperature+12);
    text(temp,134,wy-10,white);
    utf(skyLabel(w.sky),134+temp.width+8,wy-8,w.daylight?gold:blue,60,3,4,-1);
    locationRight(w.cityName,410,wy-14,2,3);
    if(dayNumber(now)==dayNumber(w.measured)){
      Text range;
      range.number(w.low);range.add(art::body+19);range.number(w.high);
      range.add(art::body+11);range.add(art::body+12);
      text(range,410-range.width,wy+18,dim);
    }

    int my=hasAlarm?328:356;
    char humBuf[12], windBuf[20];
    snprintf(humBuf,sizeof(humBuf),"%d%%",w.humidity);
    if(w.windLabel[0]) snprintf(windBuf,sizeof(windBuf),"%s",w.windLabel);
    else snprintf(windBuf,sizeof(windBuf),"%d.%dm/s",w.windTenths/10,w.windTenths%10);

    if(w.aqi>0){
      int c1=128, c2=240, c3=352;
      int hw=deviceui::utf8::measure(humBuf,3,4);
      dropletIcon(c1-hw/2-11,my-1);
      utf(humBuf,c1-hw/2+4,my,white,72,3,4,-1);
      for(int y=my-12;y<=my+12;y++) pixels[y*480+184]=0x2a28;
      int ww=deviceui::utf8::measure(windBuf,3,4);
      windIcon(c2-ww/2-10,my);
      utf(windBuf,c2-ww/2+6,my,white,90,3,4,-1);
      for(int y=my-12;y<=my+12;y++) pixels[y*480+296]=0x2a28;
      uint8_t lv=w.aqiLevel?w.aqiLevel:aqiLevelFromValue(w.aqi);
      uint16_t ac=daylightUI::aqiColor(lv,true);
      char ab[16];
      snprintf(ab,sizeof(ab),"%u",unsigned(w.aqi));
      int aw=deviceui::utf8::measure(ab,3,4);
      aqiLeafIcon(c3-aw/2-10,my,ac);
      utf(ab,c3-aw/2+5,my,ac,60,3,4,-1);
    }else{
      int hw=deviceui::utf8::measure(humBuf,3,4);
      dropletIcon(164-hw/2-11,my-1);
      utf(humBuf,164-hw/2+4,my,white,90,3,4,-1);
      for(int y=my-12;y<=my+12;y++) pixels[y*480+240]=0x2a28;
      int ww=deviceui::utf8::measure(windBuf,3,4);
      windIcon(316-ww/2-10,my);
      utf(windBuf,316-ww/2+6,my,white,110,3,4,-1);
    }

    if(hasAlarm){
      auto ap=daylightUI::alarmColors(w.alarm.level,true);
      int x=92, y=376, wd=296, h=38;
      fillRoundRect(x,y,wd,h,19,ap.bg);
      strokeRoundRect(x,y,wd,h,19,1.3f,ap.border);
      disc(float(x+20),float(y+19),7.f,ap.solid);
      utf("!",x+20,y+19,white,14,2,3,0);
      utf(w.alarm.title,x+34,y+19,ap.fg,196,2,3,-1);
      if(w.alarm.timeText[0]) utf(w.alarm.timeText,x+wd-16,y+19,ap.fg,72,7,12,1);
    }
  }

  void drawHourly(int64_t now,const Weather& w){
    memset(pixels,0,480*480*sizeof(uint16_t));
    desk::drawRim(pixels);
    utf("今日分时段",104,66,white,130,3,4,-1);
    locationRight(w.cityName,376,66,2,3);
    for(int x=82;x<=398;x++) pixels[86*480+x]=rule;

    if(!w.valid(now) || w.hourlyCount<2){
      picture(10,240,210);
      label(now<epochStart?art::state:art::forecast+(!w.failed && !w.measured?2:3),240,283,w.failed?gold:dim);
      pageDots(0);
      return;
    }

    int chartTop=96;
    if(w.alarm.active){
      auto ap=daylightUI::alarmColors(w.alarm.level,true);
      fillRoundRect(74,chartTop,332,56,14,ap.bg);
      strokeRoundRect(74,chartTop,332,56,14,1.3f,ap.border);
      disc(92.f,float(chartTop+19),6.f,ap.solid);
      utf("!",92,chartTop+19,white,14,7,12,0);
      utf(w.alarm.title,104,chartTop+19,ap.fg,210,2,3,-1);
      if(w.alarm.timeText[0]) utf(w.alarm.timeText,396,chartTop+19,ap.fg,70,7,12,1);
      utf(w.alarm.tip,86,chartTop+42,white,310,7,12,-1);
      chartTop+=66;
    }else if(w.sunriseMin && w.sunsetMin){
      char sr[24];
      snprintf(sr,sizeof(sr),"日出 %02u:%02u  日落 %02u:%02u",
        unsigned(w.sunriseMin/60),unsigned(w.sunriseMin%60),
        unsigned(w.sunsetMin/60),unsigned(w.sunsetMin%60));
      utf(sr,240,chartTop+12,dim,300,7,12,0);
      chartTop+=28;
    }

    int count=w.hourlyCount>hourlySlots?hourlySlots:w.hourlyCount;
    int minT=100,maxT=-100;
    for(int i=0;i<count;++i){
      minT=(std::min)(minT,int(w.hourly[i].temp));
      maxT=(std::max)(maxT,int(w.hourly[i].temp));
    }
    int chartH=w.alarm.active?86:104;
    int chartL=88, chartR=392;
    float px[hourlySlots]{}, py[hourlySlots]{};
    for(int i=0;i<count;++i){
      px[i]=chartL+float(chartR-chartL)*i/float(count-1);
      float norm=maxT==minT?0.5f:float(w.hourly[i].temp-minT)/float(maxT-minT);
      py[i]=float(chartTop+chartH-16)-norm*float(chartH-38);
    }
    for(int i=0;i<count-1;++i){
      float x0=px[i],y0=py[i],x1=px[i+1],y1=py[i+1],mx=(x0+x1)*0.5f;
      for(int s=0;s<=20;++s){
        float t=s/20.f, mt=1.f-t;
        float cx=mt*mt*mt*x0+3*mt*mt*t*mx+3*mt*t*t*mx+t*t*t*x1;
        float cy=mt*mt*mt*y0+3*mt*mt*t*y0+3*mt*t*t*y1+t*t*t*y1;
        disc(cx,cy,1.6f,gold);
      }
    }
    for(int i=0;i<count;++i){
      disc(px[i],py[i],4.2f,i==0?mint:blue);
      char tb[12];
      snprintf(tb,sizeof(tb),"%d°",int(w.hourly[i].temp));
      utf(tb,int(px[i]),int(py[i])-14,white,44,7,12,0);
    }

    int stripY=chartTop+chartH+8;
    int stripH=112;
    int gap=5;
    int totalW=332;
    int slotW=(totalW-gap*(count-1))/count;
    for(int i=0;i<count;++i){
      const auto& sl=w.hourly[i];
      int sx=74+i*(slotW+gap), cx=sx+slotW/2;
      fillRoundRect(sx,stripY,slotW,stripH,10,cardBg);
      strokeRoundRect(sx,stripY,slotW,stripH,10,i==0?1.5f:1.f,i==0?mint:cardBorder);
      char hb[12];
      snprintf(hb,sizeof(hb),"%02u时",unsigned(sl.hour));
      utf(hb,cx,stripY+18,i==0?mint:dim,slotW-2,7,12,0);
      picture(11+int(sl.sky),cx,stripY+52,22);
      char tb[12];
      snprintf(tb,sizeof(tb),"%d°",int(sl.temp));
      utf(tb,cx,stripY+84,white,slotW-2,2,3,0);
      if(sl.wind[0]) utf(sl.wind,cx,stripY+101,dim,slotW-2,1,2,0);
    }
    pageDots(0);
  }

  void drawForecast(int64_t now,const Weather& w){
    memset(pixels,0,480*480*sizeof(uint16_t));
    desk::drawRim(pixels);
    utf("未来 5 天",104,66,white,120,3,4,-1);
    locationRight(w.cityName,376,66,2,3);
    for(int x=82;x<=398;x++) pixels[86*480+x]=rule;
    int minimum=100,maximum=-100;
    for(int i=1;i<=forecastDays;i++){
      auto day=w.forecast(now,i);
      if(day.sky==Sky::Unknown) continue;
      if(day.low<minimum) minimum=day.low;
      if(day.high>maximum) maximum=day.high;
    }
    if(minimum>maximum){
      picture(10,240,210);
      bool waiting=!w.failed && !w.measured;
      label(now<epochStart?art::state:art::forecast+(waiting?2:3),240,283,waiting?dim:gold);
      pageDots(1);
      return;
    }
    for(int i=0;i<forecastDays;i++)
      forecastRow(i,LocalTime(now+(i+1)*86400),w.forecast(now,i+1),minimum,maximum);
    pageDots(1);
  }
};
}
