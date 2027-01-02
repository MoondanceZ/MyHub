#pragma once
#include "MonitorSync.h"
#include "MonitorFont.h"
#include "MonitorIcons.h"
#include "PanelRim.h"
#ifndef __wasm__
#include "SettingsPanel.h"
#endif

namespace desk {
// Fixed-size glyph runs, no String allocations, shared PSRAM framebuffer.
class MonitorFace {
  uint16_t* pixels;
  bool day=false;
  deviceui::Theme theme=deviceui::Theme::Night;
  uint16_t background=0,separator=0x1946;
  uint16_t white=0xffff, dim=0xb61b, mint=accents::mint, blue=accents::blue, lilac=accents::lilac;
  struct Run {
    uint8_t ids[32]{};
    int count=0, width=0;
    void add(int id){
      if(count>=32) return;
      ids[count++]=uint8_t(id);
      width+=int(systemLabels[id][1])-1;
    }
    int span(int tighten) const { return width-(count>0?count-1:0)*tighten; }
    void compactDetail(){
      // The font generator repeats glyphs 7..31 at 16 px starting at 44.
      width=0;
      for(int i=0;i<count;i++){
        ids[i]+=44-7;
        width+=int(systemLabels[ids[i]][1])-1;
      }
    }
    void num(unsigned n,int base=7){
      if(n>=10) num(n/10,base);
      add(base+n%10);
    }
    void tenth(unsigned n){
      num(n/10);
      if(n%10){ add(17); num(n%10); }
    }
    void percent(uint32_t value,int base=7){
      if(value>1000){add(base==7?30:base+12);return;}
      num(value/10,base);
      if(value%10){add(base+10);num(value%10,base);}
      add(base+11);
    }
    void sensor(uint32_t value,bool watts){
      if(value>=Metrics::missing){add(30);return;}
      tenth(value);
      if(watts) add(21);
      else {add(19);add(20);}
    }
    void amount(uint32_t mib){
      if(mib==Metrics::absent){add(30);return;}
      unsigned scale=mib>=1024000?1048576:1024;
      tenth(unsigned((uint64_t(mib)*10+scale/2)/scale));
      add(scale==1024?22:29);add(23);add(24);
    }
    void temp(uint16_t value){
      if(value==Metrics::missing){ add(30); return; }
      num((value+5)/10); add(19); add(20);
    }
    void speed(uint32_t b){
      if(b==Metrics::absent){add(30);return;}
      unsigned scale=1;
      int unit=0;
      while(unit<3 && b/scale>=1024){scale*=1024;unit++;}
      if(!unit || b/scale>=100) num(b/scale);
      else tenth(unsigned((uint64_t(b)*10+scale/2)/scale));
      if(unit) add(unit==1?27:unit==2?28:22);
      add(24); add(25); add(26);
    }
    void capacity(uint32_t used,uint32_t total){
      if(used==Metrics::absent || total==Metrics::absent || total==0 || used>total){add(30);return;}
      unsigned scale=total>=1024000 ? 1048576 : 1024;
      if(used/scale<100) tenth(unsigned((uint64_t(used)*10+scale/2)/scale));
      else num(used/scale);
      add(25); num((uint64_t(total)+scale/2)/scale);
      add(scale==1024?22:29); add(23); add(24);
    }
  };
  // Both atlases store two 4-bit coverage samples per byte.
  uint16_t tint(uint16_t color,int alpha)const{
    return background?waves::mix(background,color,alpha):waves::shade(color,alpha);
  }
  void blit(const uint8_t* src,int x,int y,int width,int height,uint16_t color){
    for(int row=0;row<height;row++){
      auto* dst=pixels+(y+row)*480+x;
      for(int col=0;col<width;col+=2){
        uint8_t v=*src++;
        if(v>>4) dst[col]=tint(color,(v>>4)*17+1);
        if(v&15) dst[col+1]=tint(color,(v&15)*17+1);
      }
    }
  }
  void icon(MetricIcon id,int cx,int cy,uint16_t color){
    const auto* sprite=metricSprites[unsigned(id)];
    int side=sprite[1];
    blit(metricInk+sprite[0],cx-side/2,cy-side/2,side,side,color);
  }
  void glyph(int id,int x,int center,uint16_t color){
    blit(systemInk+systemLabels[id][0],x,center-23,systemLabels[id][1],46,color);
  }
  void text(const Run& run,int x,int y,uint16_t color,int tighten=0){
    for(int i=0;i<run.count;i++){
      int id=run.ids[i];
      glyph(id,x,y,color);
      x+=int(systemLabels[id][1])-1-tighten;
    }
  }
  void bar(int y,uint16_t load,uint16_t color){
    constexpr int left=126, width=278;
    int fill=load<=1000?(load*width+500)/1000:0;
    uint16_t track=tint(color,38);
    // Rounded ends with one-pixel edge coverage. An empty bar stays empty.
    constexpr int inset[]={2,1,0,0,0,0,1,2};
    for(int j=0;j<8;j++){
      auto* dst=pixels+(y+j-4)*480+left;
      int pad=inset[j];
      for(int x=pad;x<width-pad;x++){
        uint16_t c=x<fill?color:track;
        dst[x]=(x==pad || x==width-pad-1)?waves::shade(c,160):c;
      }
    }
  }
  void detail(const Metrics& m,int row,int y,int right){
    constexpr int left=189;
    Run value,power;
    if(row==2) value.capacity(m.used,m.total);
    else value.temp(row==0?m.cpuTemp:m.gpuTemp);
    if(row==0){
      if(m.watts==Metrics::missing) power.add(30);
      else {power.num((m.watts+5)/10);power.add(21);}
    }
    // Preserve the units for unusually wide readings, including 100% load.
    int tighten=1;
    int gap=10;
    auto width=[&](){
      return value.span(tighten)+power.span(tighten)+(row!=2?18:0)
           +(row==0?16+gap:0);
    };
    if(width()>right-left) tighten=2;
    if(width()>right-left){
      value.compactDetail();
      power.compactDetail();
      gap=6;
      tighten=1;
      while(width()>right-left && tighten<3) ++tighten;
    }
    // Keep the secondary readings stationary when utilization crosses 10%.
    int x=left+(right-left-width())/2;
    if(row!=2){
      icon(MetricIcon::Thermometer,x+8,y,dim);
      x+=18;
    }
    text(value,x,y,dim,tighten);
    if(row!=0) return;
    x+=value.span(tighten)+gap;
    icon(MetricIcon::Power,x+7,y,dim);
    text(power,x+16,y,dim,tighten);
  }
  // Label order in tools/make-monitor-font.cjs, following the overview atlas.
  enum Label { CpuTitle=69, GpuTitle, RamTitle, NetworkTitle, Window, Average, Peak,
               Temperature, Power, PeakTemp, Used, Available, Total, DownPeak, UpPeak,
               TapBack, NoData, LargeDigit };
  void label(int id,int cx,int y,uint16_t color){
    glyph(id,cx-int(systemLabels[id][1])/2,y,color);
  }
  void dot(int x,int y,int radius,uint16_t color){
    for(int j=-radius;j<=radius;j++) for(int i=-radius;i<=radius;i++){
      int d=radius*radius-i*i-j*j;
      if(d>=0) pixels[(y+j)*480+x+i]=d>=radius?color:tint(color,150);
    }
  }
  void trace(const uint32_t* data,uint32_t scale,uint16_t color,bool fill){
    constexpr int bottom=249;
    int previous=-1;
    for(int i=0;i<Trend::seconds;i++){
      auto point=[&](int j){return day?40+j*400/(Trend::seconds-1):63+j*6;};
      int x=point(i);
      if(data[i]==Metrics::absent){previous=-1;continue;}
      int y=bottom-int((uint64_t(data[i])*84+scale/2)/scale);
      if(previous<0) dot(x,y,2,color);
      else{
        int dy=y-previous,dx=x-point(i-1);
        if(fill) for(int col=1;col<=dx;col++){
          for(int row=previous+dy*col/dx;row<bottom;row++)
            pixels[row*480+x-dx+col]=tint(color,12+(bottom-row)*70/84);
        }
        // Follow the longer axis. Blend the two outer pixels of the line.
        bool steep=waves::absolute(dy)>dx;
        int steps=steep?waves::absolute(dy):dx;
        int across=steep?1:480;
        for(int j=0;j<=steps;j++){
          int minor=(steep?dx:dy)*j*256/steps;
          int px=steep?x-dx+(minor>>8):x-dx+j;
          int py=steep?previous+(dy<0?-j:j):previous+(minor>>8);
          auto* p=pixels+py*480+px;
          int a=minor&255;
          p[-across]=waves::mix(p[-across],color,256-a);
          p[0]=p[across]=color;
          p[2*across]=waves::mix(p[2*across],color,a);
        }
      }
      if(i==Trend::seconds-1) dot(x,y,4,color);
      previous=y;
    }
  }
  void stat(int cx,int id,const Run& value,uint16_t color){
    if(id==Temperature || id==Power || id==PeakTemp){
      icon(id==Power?MetricIcon::Power:MetricIcon::Thermometer,cx-int(systemLabels[id][1])/2,322,color);
      label(id,cx+12,322,dim);
    }else label(id,cx,322,color);
    text(value,cx-value.span(1)/2,353,white,1);
  }
  void summary(int cx,int id,uint32_t load,uint16_t color){
    Run value;
    value.percent(load);
    int left=cx-(int(systemLabels[id][1])+7+value.span(1))/2;
    glyph(id,left,277,dim);
    text(value,left+int(systemLabels[id][1])+7,277,color,1);
  }
public:
  explicit MonitorFace(uint16_t* buf):pixels(buf){}
#ifndef __wasm__
  MonitorFace(uint16_t* buf,deviceui::Theme t):pixels(buf),day(deviceui::light(t)),theme(t){
    if(!day)return;
    const auto& c=daylightUI::Canvas(buf,t).colors();
    white=c.text;dim=c.sub;mint=c.good;blue=c.scenic?c.cool:c.action;lilac=c.secondary;
    background=c.base;separator=c.rule;
  }
  void overview(const Metrics& m,bool fresh){
    deviceui::Face ui(pixels,theme);
    ui.pageHeader("系统监控",daylightUI::Scene::monitor);
    daylightUI::Canvas canvas(pixels,theme);
    if(fresh)canvas.disc(350,45,4,mint);
    ui.caption(fresh?"已连接":"等待更新",435,45,fresh?mint:(background?daylightUI::orange:0xfe49),132,true);
    const uint16_t colors[]={mint,blue,lilac};
    for(int i=0;i<3;i++){
      int y=metricY(i);
      auto c=colors[i];
      icon(MetricIcon(i),60,y+7,c);
      glyph(i+1,106,y,white);
      Run pct;
      if(m.load[i]<=1000){pct.num((m.load[i]+5)/10);pct.add(18);}
      else pct.add(30);
      int right=438-pct.span(1);
      text(pct,right,y,c,1);
      detail(m,i,y,right-6);
      canvas.line(110,y+30,434,y+30,4,separator);
      if(m.load[i] && m.load[i]<=1000)canvas.line(110,y+30,110+324*m.load[i]/1000,y+30,4,c);
    }
    canvas.divider(362);
    for(int i=0;i<2;i++){
      Run value;
      value.speed(i?m.up:m.down);
      int x=i?279:56;
      icon(i?MetricIcon::Upload:MetricIcon::Download,x,409,i?mint:blue);
      text(value,x+26,409,white,value.span(0)>138?1:0);
    }
  }
#endif
  void draw(const Metrics& m,bool fresh){
#ifndef __wasm__
    if(day){overview(m,fresh);return;}
#endif
    memset(pixels,0,480*480*sizeof(uint16_t));
    const uint16_t accents[]={mint,blue,lilac};
    constexpr MetricIcon devices[]={MetricIcon::Cpu,MetricIcon::Gpu,MetricIcon::Memory};
    drawRim(pixels);
    int title=fresh?0:4;
    int titleLeft=260-int(systemLabels[title][1])/2;
    icon(MetricIcon::Activity,titleLeft-24,57,fresh?mint:0xfe49);
    glyph(title,titleLeft,57,white);
    for(int row=0;row<3;++row){
      int i=metricIndex(Hardware(row+1));
      int y=hardwareRowY(row);
      auto accent=accents[i];
      icon(devices[i],91,y+12,accent);
      glyph(1+i,125,y,white);
      Run pct;
      if(m.load[i]<=1000){pct.num((m.load[i]+5)/10,32);pct.add(42);}
      else pct.add(43);
      int tighten=pct.count==4?2:0;
      int x=406-pct.span(tighten);
      text(pct,x,y,accent,tighten);
      detail(m,i,y,x<337?x-6:331);
      bar(y+27,m.load[i],accent);
    }
    for(int y=329;y<394;y++) pixels[y*480+240]=0x1946;
    for(int i=0;i<2;i++){
      int x=i?318:162;
      auto color=i?mint:blue;
      icon(i?MetricIcon::Upload:MetricIcon::Download,x-25,343,color);
      glyph(5+i,x,343,color);
      Run rate;
      rate.speed(i?m.up:m.down);
      text(rate,x-rate.width/2,383,white);
    }
  }
  void hardware(const Metrics& m,bool fresh,const Trend& trend){
    const uint16_t colors[]={mint,blue,lilac,blue};
    constexpr MetricIcon devices[]={MetricIcon::Cpu,MetricIcon::Gpu,MetricIcon::Memory,MetricIcon::Activity};
    const int index=metricIndex(trend.part);
    if(index<0 || index>=4){draw(m,fresh);return;}
    const bool network=trend.part==Hardware::Network;
    const auto color=colors[index];
#ifndef __wasm__
    if(day){
      daylightUI::Canvas canvas(pixels,theme);
      canvas.background(daylightUI::Scene::detail);
      icon(devices[index],59,45,color);
      glyph(CpuTitle+index,89,45,white);
      canvas.divider(82);
    }else
#endif
    {
      memset(pixels,0,480*480*sizeof(uint16_t));drawRim(pixels,themedRimColor(color));
      int left=240+(network?21:29)-int(systemLabels[CpuTitle+index][1])/2;
      icon(devices[index],left-(network?21:32),65,color);
      glyph(CpuTitle+index,left,65,white);
    }

    if(network){
      for(int i=0;i<2;i++){
        Run rate;
        rate.speed(i?m.up:m.down);
        int x=(i?328:152)-rate.span(1)/2+17;
        icon(i?MetricIcon::Upload:MetricIcon::Download,x-20,121,i?mint:blue);
        text(rate,x,121,i?mint:blue,1);
      }
    }else{
      Run load;
      load.percent(m.load[index],LargeDigit);
      text(load,240-load.span(1)/2,120,color,1);
    }
    uint32_t peak=trend.peak(0), other=trend.peak(1);
    if(peak==Metrics::absent && (!network || other==Metrics::absent)){
      label(fresh?NoData:4,240,206,fresh?dim:background?0xc9c0:0xfe49);
    }else{
      for(int y=165;y<=249;y+=42)
        for(int x=day?36:63;x<=(day?443:417);x++) if(x%10<6) pixels[y*480+x]=day?separator:0x2146;
      if(network){
        uint32_t scale=peak==Metrics::absent?0:peak;
        if(other!=Metrics::absent && other>scale) scale=other;
        if(!scale) scale=1;
        trace(trend.values[0],scale,blue,true);
        trace(trend.values[1],scale,mint,false);
      }else trace(trend.values[0],1000,color,true);
    }
    label(Window,101,277,dim);
    if(network){
      dot(196,277,4,blue); label(5,231,277,blue);
      dot(324,277,4,mint); label(6,359,277,mint);
    }else{
      summary(221,Average,trend.average(),white);
      summary(355,Peak,peak,color);
    }
    for(int x=day?36:69;x<(day?444:411);x++) pixels[299*480+x]=separator;
    Run a,b,c;
    if(network){
      a.speed(peak); b.speed(other);
      stat(151,DownPeak,a,blue); stat(329,UpPeak,b,mint);
    }else if(trend.part==Hardware::Memory){
      bool valid=m.used!=Metrics::absent && m.total!=Metrics::absent && m.total && m.used<=m.total;
      a.amount(valid?m.used:Metrics::absent);
      b.amount(valid?m.total-m.used:Metrics::absent);
      c.amount(m.total?m.total:Metrics::absent);
      stat(122,Used,a,lilac); stat(240,Available,b,dim); stat(358,Total,c,dim);
    }else{
      bool cpu=trend.part==Hardware::Cpu;
      a.sensor(cpu?m.cpuTemp:m.gpuTemp,false);
      b.sensor(cpu?m.watts:other,cpu);
      stat(157,Temperature,a,color); stat(323,cpu?Power:PeakTemp,b,color);
    }
    for(int i=0;i<4;i++){
      bool active=i+1==int(trend.part);
      dot(213+i*18,day?420:389,active?4:3,active?color:day?separator:0x4269);
    }
  }
};
}
