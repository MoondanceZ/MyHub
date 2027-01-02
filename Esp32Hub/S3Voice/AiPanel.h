#pragma once
#include "PanelRim.h"
#include "AiSync.h"
#include "AiFont.h"
#include "AiIcons.h"
#include "SessionBook.h"
#ifndef __wasm__
#include "ClockData.h"
#include "SettingsPanel.h"
#endif

namespace desk {
// Draw on the existing PSRAM canvas, no second framebuffer or dynamic strings.
class Face {
  uint16_t* pixels;
  bool day=false;
#ifndef __wasm__
  deviceui::Theme theme=deviceui::Theme::Night;
#endif
  uint16_t separator=0x1946;
  uint16_t mint=accents::mint, blue=accents::blue, gold=0xfe49, dim=0x9516, white=0xffff;
  static_assert(sizeof(icons)/sizeof(icons[0])==5, "One icon per AI source");
  void icon(int id,int cx,int cy){
    // Two units per pixel place the samples at pixel centres. Blend the
    // one-pixel edge of the 9 px radius into the existing page background.
    constexpr int radius=9, inner=2*radius-1, outer=2*radius+1;
    constexpr int straight=iconSize-2*radius;
    for(int row=0;row<iconSize;row++){
      auto* dst=pixels+(cy-iconSize/2+row)*480+cx-iconSize/2;
      auto* src=icons[id]+row*iconSize;
      int dy=waves::absolute(2*row+1-iconSize)-straight;
      if(dy<=0){memcpy(dst,src,iconSize*sizeof(uint16_t));continue;}
      for(int x=0;x<iconSize;x++){
        int dx=waves::absolute(2*x+1-iconSize)-straight;
        int d2=dy*dy+(dx>0?dx*dx:0);
        if(d2<=inner*inner)dst[x]=src[x];
        else if(d2<outer*outer)
          dst[x]=waves::mix(dst[x],src[x],(outer*outer-d2)*256/(outer*outer-inner*inner));
      }
    }
  }
  void dot(int cx,int cy,int r,uint16_t color){
    for(int y=-r;y<=r;y++) for(int x=-r;x<=r;x++)
      if(x*x+y*y<=r*r) pixels[(cy+y)*480+cx+x]=color;
  }
  void cover(uint16_t& dst,uint16_t color,int coverage){
    dst=day?waves::mix(dst,color,coverage):waves::shade(color,coverage);
  }
  void label(int id,int cx,int cy,uint16_t color){
    int w=labels[id][1];
    auto src=ink+labels[id][0];
    for(int y=cy-26;y<cy+26;y++) for(int x=cx-w/2;x<cx+w/2;x+=2){
      unsigned b=*src++;
      if(b>>4) cover(pixels[y*480+x],color,(b>>4)*17+1);
      if(b&15) cover(pixels[y*480+x+1],color,(b&15)*17+1);
    }
  }
  void number(unsigned value,int right,int y,uint16_t color,bool compact=false){
    do {
      label((compact?36:19)+value%10,right-(compact?6:9),y,color);
      right-=compact?12:17;
      value/=10;
    } while(value);
  }
  static int name(int i){ return i<3 ? 10+i : 29+(i-3); }
  static int width(int id){return int(labels[id][1]);}
  uint16_t stateColor(int state){
#ifndef __wasm__
    bool lightBg=day && !deviceui::dark(theme);
#else
    bool lightBg=day;
#endif
    return state==9?gold:state==8?mint:state==2||state==7?blue:state==4?(lightBg?0xc946:waves::coral):dim;
  }
  static int digits(unsigned n){return n>=1000?4:n>=100?3:n>=10?2:1;}
  void quota(const uint8_t* values,int provider,int y){
    int id=provider ? (values[0]<=100 && values[1]<=100 ? 48 : 32) : 31;
    label(id,126+width(id)/2,y,dim);
    int right=404;
    for(int j=1;j>=0;j--){
      unsigned value=values[j];
      if(value>100) continue;
      auto color=value<=10?gold:mint;
      label(35,right-10,y,color);
      number(value,right-20,y,color,true);
      right-=24+digits(value)*12;
      label(33+j,right-width(33+j)/2,y,dim);
      right-=width(33+j)+12;
    }
  }
  void footer(unsigned unread,int y=421){
    if(unread){
      int end=240+(17*digits(unread)-width(14)-6)/2;
      number(unread,end,y,gold);
      label(14,end+6+width(14)/2,y,gold);
    } else label(15,240,y,dim);
  }
  bool title(SessionBook& sessions,uint16_t number,int top){
    return sessions.paintTitle(number,[&](const uint8_t* image){
      bool inked=false;
      for(int y=0;y<int(SessionBook::titleHeight);y++) for(int x=0;x<int(SessionBook::titleWidth);x++){
        unsigned value=(image[(y*SessionBook::titleWidth+x)/4]>>(6-2*(x%4)))&3;
        if(value){
          cover(pixels[(top+y)*480+96+x],white,1+85*value);
          inked=true;
        }
      }
      return inked;
    });
  }
  void notice(const Summary& data,SessionBook* sessions){
    auto accent=data.needsInput?gold:mint;
#ifndef __wasm__
    bool lightBg=day && !deviceui::dark(theme);
#else
    bool lightBg=day;
#endif
    if(!day)drawRim(pixels,themedRimColor(accent));
    if(data.needsInput){
      dot(240,84,39,lightBg?0xff35:0x39a0);
      for(int i=65;i<=87;++i) dot(240,i,5,accent);
      dot(240,102,5,accent);
    }else{
      dot(240,84,39,lightBg?0xd776:0x09e6);
      for(int i=0;i<=16;++i) dot(217+i,83+i,5,mint);
      for(int i=0;i<=31;++i) dot(233+i,99-i,5,mint);
    }
    unsigned total=data.done();
    int heading=data.needsInput?9:16;
    if(data.needsInput && total==1) label(heading,240,151,accent);
    else{
      int end=240+(23*digits(total)-width(heading)-7)/2;
      label(heading,end+7+width(heading)/2,151,accent);
      do { label(49+total%10,end-11,151,accent); total/=10; end-=23; } while(total);
    }
    int count=0;
    for(auto s:data.sources) if(s.finished) ++count;
    int gap=count==5?44:count==4?50:56;
    bool titled=data.noticeId && sessions && title(*sessions,data.noticeId,294);
    int y=titled?228:286-gap*(count-1)/2;
    for(int i=0;i<5;++i) if(data.sources[i].finished){
      int left=count==1 ? (480-iconSize-12-width(name(i)))/2 : day?44:106;
      icon(i,left+iconSize/2,y);
      label(name(i),left+iconSize+12+width(name(i))/2,y,white);
      if(count>1) number(data.sources[i].finished,day?432:374,y,accent,day);
      y+=gap;
    }
    footer(data.unread);
  }
public:
  explicit Face(uint16_t* buf):pixels(buf){}
#ifndef __wasm__
  Face(uint16_t* buf,deviceui::Theme t):pixels(buf),day(deviceui::light(t)),theme(t){
    if(day){
      auto& c=daylightUI::Canvas(pixels,theme).colors();
      separator=c.rule;
      white=c.text;mint=c.good;dim=c.sub;gold=c.base?daylightUI::orange:0xfe49;blue=c.cool;
    }
  }
  void overview(const Summary& data){
    deviceui::Face ui(pixels,theme);
    ui.pageHeader("AI 会话",daylightUI::Scene::session);
    char count[28];
    snprintf(count,sizeof(count),"%u 条未读",unsigned(data.unread));
    ui.caption(count,435,45,data.unread?mint:dim,140,true);
    SourceRows rows(data,deviceui::sourceEnd(theme));
    int top=rows.top;
    for(int i=0;i<5;i++){
      int end=rows.bottom[i],cy=(top+end)/2;
      auto& s=data.sources[i];
      int y=cy-(rows.quota[i]?13:0);
      icon(i,60,cy);
      constexpr const char* apps[]={"Codex","Antigravity","Orca","WorkBuddy","DeepSeek"};
      ui.caption(apps[i],96,y,white,171);
      if(s.running && s.waiting){
        number(s.running,327,y-11,mint,true);label(46,366,y-11,mint);
        number(s.waiting,327,y+11,gold,true);label(47,366,y+11,gold);
      }else if(s.running||s.waiting){
        snprintf(count,sizeof(count),"%u 个%s",unsigned(s.running+s.waiting),s.waiting?"待确认":"运行中");
        ui.caption(count,406,y,s.waiting?gold:mint,145,true);
      }else label(s.state,405-width(s.state)/2,y,stateColor(s.state));
      if(rows.quota[i])quota(data.remaining+2*i,i,cy+(s.running&&s.waiting?21:16));
      arrow(pixels,435,cy,true,dim);
      if(i<4)for(int x=96;x<444;x++)pixels[end*480+x]=separator;
      top=end;
    }
  }
  void detail(const Summary& data,const SessionCard& card,SessionBook& sessions){
    enum { Heading=59, Activity, Empty, Upgrade, Required, Slash, SameSource, Dash };
    if(day){
      daylightUI::Canvas canvas(pixels,theme);
      canvas.background(daylightUI::Scene::detail);
      canvas.divider(82);
    }else memset(pixels,0,480*480*sizeof(uint16_t));
    const auto color=stateColor(card.state);
    if(!day)drawRim(pixels);
    if(!card.count){
      if(card.source<5){
        int id=name(card.source);
        int left=day?44:240-(52+width(id))/2;
        icon(card.source,left+20,day?45:96);
        label(id,left+52+width(id)/2,day?45:96,white);
      }else label(13,day?44+width(13)/2:240,day?45:96,white);
      label(card.supported?Empty:Upgrade,240,223,card.supported?dim:gold);
      if(!card.supported) label(Required,240,270,dim);
      return;
    }
    int app=name(card.source);
    int provider=card.provider?name(card.provider-1):0;
    // A second line keeps both names clear of the rim and the mountain artwork.
    int left=day?44:240-(52+width(app))/2;
    int header=day?45:provider?65:76;
    int offset=provider?24:0;
    icon(card.source,left+20,header);
    label(app,left+52+width(app)/2,header,white);
    if(provider)label(provider,240,108,dim);
    bool titled=card.titles && title(sessions,card.number,112+offset);
    if(!titled){
      unsigned id=card.number;
      int right=240+(width(Heading)+23*digits(id))/2;
      label(Heading,240-23*digits(id)/2,140+offset,white);
      do {label(49+id%10,right-11,140+offset,white);right-=23;id/=10;} while(id);
    }
    int center=card.unread?202:250;
    int stateY=194+offset;
    dot(center-width(card.state)/2-14,stateY,6,color);
    label(card.state,center,stateY,color);
    if(card.unread) label(14,center+width(card.state)/2+45,stateY,gold);
    for(int x=day?36:92;x<=(day?443:388);x++) pixels[(229+offset/2)*480+x]=separator;
    label(Activity,day?44+width(Activity)/2:134,267,dim);
    rongan::LocalTime time(card.seconds);
    if(time.month){
      auto pair=[&](int n,int x){
        label(19+n/10,x,267,white);label(19+n%10,x+17,267,white);
      };
      pair(time.month,211);label(Slash,245,267,dim);pair(time.day,261);
      pair(time.hour,310);dot(343,262,2,dim);dot(343,272,2,dim);pair(time.minute,359);
    }else label(Dash,365,267,dim);
    const auto& source=data.sources[card.source];
    label(SameSource,day?44+width(SameSource)/2:122,315,dim);
    number(source.running,204,315,mint,true);label(46,241,315,mint);
    number(source.waiting,323,315,gold,true);label(47,360,315,gold);
    if(card.count>1){
      for(int x=144;x<=336;x+=192){
        dot(x,372,22,day?separator:0x10e5);
        arrow(pixels,x,372,x>240,mint,9);
      }
    }
    int mid=240+6*(digits(card.count)-digits(card.index));
    number(card.index,mid-13,372,white,true);
    label(Slash,mid,372,dim);
    number(card.count,mid+13+12*digits(card.count),372,dim,true);
  }
#endif
  void draw(const Summary& data,bool alert,SessionBook* sessions=nullptr){
#ifndef __wasm__
    if(day && !(alert && data.done())){overview(data);return;}
#endif
#ifndef __wasm__
    if(day)daylightUI::Canvas(pixels,theme).background(daylightUI::Scene::wave);
    else
#endif
      memset(pixels,0,480*480*sizeof(uint16_t));
    if(alert && data.done()){ notice(data,sessions); return; }
    drawRim(pixels);
    label(13,240,51,white);
    SourceRows rows(data);
    const auto& extra=rows.quota;
    int top=SourceRows::top;
    for(int i=0;i<5;++i){
      const auto& s=data.sources[i];
      int bottom=rows.bottom[i];
      int center=(top+bottom)/2;
      int y=center-(extra[i]?13:0);
      int state=s.waiting?9:s.running?8:s.state;
      uint16_t color=stateColor(state);
      icon(i,96,center);
      dot(112,center+15,8,0);
      dot(112,center+15,5,color);
      label(name(i),126+width(name(i))/2,y,white);
      if(s.waiting && s.running){
        int mid=y-(extra[i]?1:0);
        number(s.running,337,mid-11,mint,true); label(46,373,mid-11,mint);
        number(s.waiting,337,mid+11,gold,true); label(47,373,mid+11,gold);
      } else {
        if(s.running || s.waiting) number(s.running+s.waiting,320,y,color,s.running+s.waiting>=100);
        label(state,405-width(state)/2,y,color);
      }
      if(extra[i]) quota(data.remaining+2*i,i,center+(s.running && s.waiting?21:16));
      if(i<4) for(int x=126;x<=403;x++) pixels[bottom*480+x]=0x1946;
      top=bottom;
    }
    footer(data.unread);
  }
};
}
