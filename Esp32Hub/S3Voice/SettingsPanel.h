#pragma once
#include "SettingsModel.h"
#include "ListeningWave.h"
#include "TouchGesture.h"
#include "Battery.h"
#include "SettingsArt.h"
#include "PanelRim.h"
#include "DayArt.h"

namespace deviceui {
class Face {
  uint16_t* p;
  enum Icon { Gear,Sun,Bell,Moon,Pc,Wifi,Sliders,Rotate,Mic,Back,Next,Hero };
  Theme theme=Theme::Night;
  uint16_t mint=0x67f9,blue=0x75bf,lilac=0xc43f,amber=0xfda9,
    white=0xffff,dim=0x9d76,tile=0x08a3,selected=0x11c7,warn=0xfb6b,
    cardBorder=0x1989,ruleColor=0x1968,toggleOff=0x21a9;
  void palette(Theme t){
    theme=t;
    if(!light(t)) return;
    if(t==Theme::Night){
      const auto& c=daylightUI::nightPage;
      mint=c.good;blue=c.action;lilac=c.secondary;amber=daylightUI::rgb(0xfbbf24);
      white=c.text;dim=c.sub;tile=daylightUI::rgb(0x13141b);
      selected=daylightUI::rgb(0x1c1e28);warn=daylightUI::rgb(0xf87171);
      cardBorder=daylightUI::rgb(0x242736);ruleColor=daylightUI::rgb(0x232634);
      toggleOff=daylightUI::rgb(0x2c3040);
      return;
    }
    const auto& c=t==Theme::Mountain?daylightUI::mountainPage:daylightUI::whitePage;
    mint=c.good;blue=c.action;lilac=c.secondary;amber=daylightUI::orange;
    white=c.text;dim=c.sub;
    tile=t==Theme::Mountain?daylightUI::rgb(0xf1faf7):0xffff;
    selected=t==Theme::Mountain?daylightUI::rgb(0xd7efe9):daylightUI::rgb(0xebf2fc);
    warn=0xc946;
    cardBorder=t==Theme::Mountain?daylightUI::rgb(0xbed8d1):daylightUI::rgb(0xdce6f4);
    ruleColor=t==Theme::Mountain?daylightUI::rgb(0xcbe0da):daylightUI::rgb(0xe4ecf7);
    toggleOff=t==Theme::Mountain?daylightUI::rgb(0xb6cfc9):daylightUI::rgb(0xcbd5e1);
  }
  void clear(daylightUI::Scene scene=daylightUI::Scene::detail){
    if(light(theme)) daylightUI::Canvas(p,theme).background(scene);
    else {memset(p,0,480*480*2);desk::drawRim(p);}
  }
  void rect(int x,int y,int w,int h,int r,uint16_t color){
    if(r*2>w) r=w/2;
    if(r*2>h) r=h/2;
    for(int j=0;j<h;j++){
      int py=y+j;
      if(unsigned(py)>=480) continue;
      int d=j<r?r-j:j>=h-r?j-h+r+1:0;
      int pad=0;
      while((r-pad)*(r-pad)+d*d>r*r) ++pad;
      for(int i=pad;i<w-pad;i++){
        int px=x+i;
        if(unsigned(px)<480) p[py*480+px]=color;
      }
    }
  }
  void cardBox(int x,int y,int w,int h,int r,uint16_t fill,uint16_t border,int bw=1){
    rect(x,y,w,h,r,border);
    if(w>2*bw && h>2*bw) rect(x+bw,y+bw,w-2*bw,h-2*bw,(std::max)(0,r-bw),fill);
  }
  void iconBadge(Icon id,int cx,int cy,uint16_t color,int sz=32){
    uint16_t tint=waves::mix(tile,color,dark(theme)?58:40);
    rect(cx-sz/2,cy-sz/2,sz,sz,10,tint);
    icon(id,cx,cy,color);
  }
  void togglePill(int rightX,int cy,bool on,uint16_t activeColor){
    int w=46,h=26,x=rightX-w,y=cy-h/2;
    rect(x,y,w,h,13,on?activeColor:toggleOff);
    int kx=on?(x+w-23):(x+3);
    rect(kx,y+3,20,20,10,0xffff);
  }
  template<size_t N> static int find(const uint16_t (&keys)[N],unsigned c){
    int lo=0,hi=int(N);
    while(lo<hi){
      int mid=(lo+hi)/2;
      if(keys[mid]<c) lo=mid+1;
      else hi=mid;
    }
    return lo<int(N) && keys[lo]==c?lo:-1;
  }
  static unsigned read(const char*& t){
    unsigned c=uint8_t(*t++);
    if(c=='\n'||c=='\r'||c=='\t') return ' ';
    if(c<128) return c>=32?c:'?';
    int count=c>=240?3:c>=224?2:c>=192?1:0;
    if(!count) return '?';
    c&=0x7f>>(count+1);
    while(count--){
      if((uint8_t(*t)&0xc0)!=0x80) return '?';
      c=c*64+(uint8_t(*t++)&63);
    }
    if(c==0x3000) return ' ';
    if(c>=0xff01 && c<=0xff5e && find(letters,c)<0) return c-0xfee0;
    return c<128 || c>65535?'?':c;
  }
  static int glyphId(unsigned c){
    int id=find(letters,c);
    if(id>=0) return id;
    int i=find(han,c);
    return i<0?find(letters,'?'):-1-i;
  }
  static int glyphAdvance(int id){
    return id<0?23:int(boxes[id][1])-1;
  }
  void stamp(int id,int x,int cy,uint16_t color,int scale=1){
    bool glyph=id<int(sizeof(letters)/2);
    int w=boxes[id][1],h=glyph?30:w;
    auto src=ink+boxes[id][0];
    for(int j=0;j<h;j++) for(int i=0;i<w;i++){
      int k=j*w+i;
      int a=(k%2?src[k/2]&15:src[k/2]>>4);
      if(!a) continue;
      for(int v=0;v<scale;v++)for(int u=0;u<scale;u++){
        auto& pixel=p[(cy+(j-h/2)*scale+v)*480+x+i*scale+u];
        pixel=waves::mix(pixel,color,a*17+1);
      }
    }
  }
  // Rasterize the capsule, cradle and stand at the actual display resolution.
  // Signed distances give one pixel of edge coverage at either icon size.
  void microphone(int cx,int cy,uint16_t color,bool large){
    daylightUI::Canvas art(p,theme);
    const int half=large?42:14;
    const float scale=large?1.f:3.f;
    for(int j=-half;j<half;j++)for(int i=-half;i<half;i++){
      float x=fabsf(i+.5f)*scale,y=(j+.5f)*scale;
      float shell=fabsf(sqrtf(x*x+sqDistance(y,-23,-4))-14);
      float cradle=y>=-4?fabsf(sqrtf(x*x+(y+4)*(y+4))-26)
                        :sqrtf((x-26)*(x-26)+sqDistance(y,-10,-4));
      float stem=sqrtf(x*x+sqDistance(y,22,36));
      float foot=sqrtf(sqDistance(x,0,13)+(y-36)*(y-36));
      float distance=(std::min)({shell,cradle,stem,foot});
      art.paint(cx+i,cy+j,color,.5f+(3.f-distance)/scale);
    }
  }
  static float sqDistance(float v,float lo,float hi){
    float d=v-std::clamp(v,lo,hi);
    return d*d;
  }
  void icon(Icon id,int x,int y,uint16_t color){
    if(id==Mic){microphone(x,y,color,false);return;}
    stamp(int(sizeof(letters)/2)+int(id),x-(id==Hero?42:14),y,color);
  }
  void microphoneBadge(int cy,uint16_t color){
    daylightUI::Canvas art(p,theme);
    art.disc(239.5f,cy-.5f,67,light(theme)||color==mint?tile:waves::shade(color,27));
    art.disc(239.5f,cy-.5f,54,light(theme)||color==mint?selected:waves::shade(color,53));
    microphone(240,cy,color,true);
  }
  int measure(const char* s,int limit=330,int scale=1){
    int width=0,n=0;
    while(*s && n<40){
      int advance=glyphAdvance(glyphId(read(s)))*scale;
      if(width+advance>limit) break;
      width+=advance;
      ++n;
    }
    return width;
  }
  // Return the left edge so an icon can follow a right-aligned label.
  int text(const char* s,int cx,int cy,uint16_t color=0,int limit=330,int scale=1,int align=0){
    if(!color)color=white;
    int ids[40],steps[40],n=0,width=0;
    while(*s && n<40){
      int id=glyphId(read(s));
      int advance=glyphAdvance(id)*scale;
      if(width+advance>limit) break;
      ids[n]=id;steps[n++]=advance;width+=advance;
    }
    int x=align<0?cx:align>0?cx-width:cx-width/2;
    for(int j=0;j<n;j++){
      if(ids[j]>=0) stamp(ids[j],x,cy,color,scale);
      else{
        // 24×24 at 2 bits per pixel. Both font atlases share a baseline at cy+8.
        static_assert(sizeof(ssidInk)==sizeof(han)/sizeof(han[0])*144);
        auto src=ssidInk+(-1-ids[j])*144;
        for(int row=0;row<24;row++) for(int col=0;col<24;col++){
          int k=row*24+col;
          unsigned a=(src[k/4]>>(6-2*(k%4)))&3;
          if(!a) continue;
          for(int v=0;v<scale;v++) for(int u=0;u<scale;u++){
            auto& pixel=p[(cy+(row-13)*scale+v)*480+x+col*scale+u];
            pixel=waves::mix(pixel,color,a*85+1);
          }
        }
      }
      x+=steps[j];
    }
    return x-width;
  }
  void button(const char* s,int x,int y,int w,uint16_t color=0,bool on=false,int h=48){
    if(!color)color=mint;
    rect(x-w/2,y-h/2,w,h,14,on?selected:tile);
    text(s,x,y,color,w-8);
  }
  void title(const char* name,uint16_t color=0,bool compact=false){
    if(!light(theme)){caption(name,162,nightBackY,color?color:white,174);return;}
    caption(name,82,DayLayout::heading,color?color:white,compact?252:224);
    if(!compact)daylightUI::Canvas(p,theme).divider(DayLayout::rule);
  }
  void cell(const char* name,int column,int columns,int x,int y,int w,uint16_t color,bool on=false,int h=48){
    if(light(theme)){
      x=DayLayout::center(column,columns);
      w=DayLayout::pitch(columns)-10;
    }
    button(name,x,y,w,color,on,h);
  }
  void actions(const char* left,const char* right,int nightY,int nightW,uint16_t color,bool active=true){
    int y=light(theme)?413:nightY;
    if(left) cell(left,0,2,164,y,nightW,dim);
    cell(right,1,2,316,y,nightW,color,active);
  }
  void row(Icon id,int y,const char* name,const char* value,uint16_t color,bool arrow=true,int toggleState=-1){
    if(light(theme)){
      cardBox(36,y-25,408,50,16,tile,cardBorder);
      iconBadge(id,66,y,color,32);
      caption(name,96,y,white,166);
      if(toggleState>=0) togglePill(426,y,toggleState!=0,color);
      else{
        caption(value,arrow?404:428,y,color,155,true);
        if(arrow)desk::arrow(p,426,y,true,dim);
      }
      return;
    }
    cardBox(74,y-23,332,46,16,tile,cardBorder);
    iconBadge(id,102,y,color,30);
    caption(name,126,y,white,128);
    if(toggleState>=0) togglePill(390,y,toggleState!=0,color);
    else{
      caption(value,arrow?368:390,y,color,116,true);
      if(arrow) icon(Next,386,y,dim);
    }
  }
  void keypadPage(const State& s){
    bool host=s.menu==Menu::Host;
    bool clock=s.editingTime();
    if(clock){
      title(s.menu==Menu::StartTime?"开始时间":"结束时间",0,true);
      char value[]="__:__";
      for(int i=0;i<4 && s.digits[i];i++) value[i+(i>=2)]=s.digits[i];
      text(s.error?"请输入 00:00 - 23:59":value,240,96,s.error?warn:mint,305);
    }else{
      title(host?"电脑地址":"电脑端口",0,true);
      text(s.error?"输入无效":*s.entry()?s.entry():"_",240,96,s.error?warn:mint,305);
    }
    for(int i=0;i<12;i++){
      char t[]={keypad[i],0};
      cell(i==11?"退格":i==9 && !host?(clock?"清除":""):t,i%3,3,144+i%3*96,152+i/3*56,88,i>=9 && i!=10?dim:white);
    }
    actions(host || clock?"取消":nullptr,clock?"确认":host?"下一步":"保存重启",382,119,mint);
  }
  void schedulePage(const State& s){
    const auto& plan=s.draft;
    title("定时息屏");
    row(Moon,119,"每天重复",plan.enabled?"开启":"关闭",mint,false,plan.enabled?1:0);
    for(int i=0;i<2;i++){
      unsigned t=i?plan.end:plan.start;
      char value[16];
      snprintf(value,sizeof(value),"%02u:%02u",t/60,t%60);
      row(i?Sun:Moon,185+i*67,i?"结束时间":"开始时间",value,i?amber:blue);
    }
    if(!plan.valid()) text("起止时间不能相同",240,312,warn);
    else if(s.error) text("保存失败",240,312,warn);
    else if(!s.clockReady) text("等待校时后生效",240,312,amber);
    else text(plan.start>plan.end?"北京时间  次日结束":"北京时间  当日结束",240,312,dim);
    actions("取消","保存",380,115,plan.valid()?mint:dim,plan.valid());
  }
  void passwordField(const PasswordLine& input){
    int height=light(theme)?44:36;
    rect(light(theme)?36:80,98-height/2,light(theme)?408:320,height,14,tile);
    const char* start=input.text+strlen(input.text);
    int width=0;
    while(start>input.text){
      int id=find(letters,uint8_t(start[-1]));
      int step=int(boxes[id][1])-1;
      if(width+step>(light(theme)?366:280)) break;
      width+=step;
      --start;
    }
    int x=light(theme)?52:96;
    if(start!=input.text){
      for(int j=0;j<3;j++) rect(x-8+5*j,98,3,3,1,dim);
      x+=10;
    }
    for(;*start;start++){
      int id=find(letters,uint8_t(*start));
      stamp(id,x,98,white);
      x+=int(boxes[id][1])-1;
    }
    rect(x+2,86,2,24,1,mint);
  }
  void keyboard(const State& s,const PasswordLine& input){
    const auto& net=s.nets[s.chosen];
    const char* name=s.failedJoin?"连接失败  请重试":s.error?"密码需要 8 - 63 位":net.name;
    if(light(theme))title(*name?name:"Wi-Fi",s.failedJoin || s.error?warn:white,true);
    else text(*name?name:"Wi-Fi",258,nightBackY,s.failedJoin || s.error?warn:white,182);
    if(net.open) text("开放网络  无需密码",240,202,amber);
    else{
      passwordField(input);
      if(!s.length) text("密码",240,98,dim);
      for(int i=0;i<3;i++){
        KeyRow row(s.layer,i);
        for(int j=0;j<row.count;j++){
          char k[]={row.chars[j],0};
          int x=row.left+j*row.pitch+row.pitch/2;
          rect(x-row.pitch/2+2,row.cy-24,row.pitch-4,48,10,tile);
          text(k,x,row.cy);
        }
      }
      cell(s.layer==0?"ABC":"abc",0,4,106,322,82,blue);
      cell(s.layer==2?"#+=":"123",1,4,195,322,82,blue);
      cell("空格",2,4,284,322,82,dim);
      cell("退格",3,4,373,322,82,amber);
    }
    actions(nullptr,"连接",380,115,mint);
  }
  void networks(const State& s){
    title("附近网络");
    if(s.scanning || !s.count) text(s.scanning?"正在扫描":s.error?"扫描失败":"未找到网络",240,186,dim);
    else for(int i=0;i<4 && i+s.first<s.count;i++){
      int y=111+52*i;
      if(light(theme)){
        icon(Wifi,57,y,s.nets[i].open?amber:mint);
        caption(s.nets[i].name,91,y,white,313);
        desk::arrow(p,431,y,true,dim);
        daylightUI::Canvas(p,theme).divider(y+26,91);
        continue;
      }
      rect(75,y-23,330,46,14,tile);
      icon(Wifi,100,y,s.nets[i].open?amber:mint);
      text(s.nets[i].name,239,y,white,241);
      icon(Next,382,y,dim);
    }
    char page[28];
    snprintf(page,sizeof(page),"%d / %d",s.count?s.first/4+1:0,(s.count+3)/4);
    text(page,240,317,dim);
    text("上页",135,317,s.first?mint:dim);text("下页",345,317,s.first+4<s.count?mint:dim);
    cell("刷新",0,2,166,369,116,blue);
    cell("手机配网",1,2,314,369,126,mint);
  }
public:
  explicit Face(uint16_t* pixels,Theme t=Theme::Night):p(pixels){palette(t);}
  int caption(const char* s,int x,int cy,uint16_t color,int limit,bool right=false){
    return text(s,x,cy,color,limit,1,right?1:-1);
  }
  void backArrow(){
    daylightUI::Canvas art(p,theme);
    int bx=light(theme)?54:nightBackX;
    int by=light(theme)?DayLayout::heading:nightBackY;
    art.disc(bx,by,18,cardBorder);
    art.disc(bx,by,17,tile);
    desk::arrow(p,bx-2,by,false,light(theme)?blue:mint,8);
  }
  void pageHeader(const char* title,daylightUI::Scene scene,bool previous=false){
    daylightUI::Canvas canvas(p,theme);
    canvas.background(scene);
    if(previous)backArrow();
    caption(title,previous?82:40,DayLayout::heading,white,184);
    canvas.divider(DayLayout::rule);
  }
  void themeButton(const char* labelText="主题"){
    int x=themeButtonX(theme),y=themeButtonY(theme);
    int width=light(theme)?84:72;
    int height=light(theme)?34:32;
    cardBox(x-width/2,y-height/2,width,height,height/2,selected,waves::mix(cardBorder,blue,96));
    text(labelText,x,y,blue,width-10);
  }
  void themes(const State& s){
    title("界面主题");
    int pad=themeGridPad(theme), top=themeGridTop(theme), gap=themeGridGap(theme);
    int cw=themeGridCardW(theme), ch=themeGridCardH(theme);
    for(int i=0;i<4;i++){
      auto choice=Theme(i);
      int col=i%2, rowIdx=i/2;
      int x=pad+col*(cw+gap), y=top+rowIdx*(ch+gap);
      bool active=s.theme==choice;
      cardBox(x,y,cw,ch,20,tile,active?blue:cardBorder,active?2:1);

      int px=x+14, py=y+14, pw=cw-28, ph=ch-54;
      uint16_t previewBg=i==1?daylightUI::paper:i==2?0xffff:0x0000;
      cardBox(px,py,pw,ph,12,previewBg,cardBorder);
      if(i==1){
        daylightUI::Canvas art(p,choice);
        art.disc(px+pw-20,py+18,6,daylightUI::orange);
        for(int j=0;j<pw-12;j++){
          int h=(std::max)(0,22-abs(j-pw/3));
          h=(std::max)(h,16-abs(j-pw*2/3));
          rect(px+6+j,py+ph-8-h,1,h,0,daylightUI::teal);
        }
      }else if(i==3){
        daylightUI::Canvas art(p,choice);
        int mcx=px+pw/2, mcy=py+ph/2;
        int mr=(std::min)(pw,ph)*38/100;
        art.disc(mcx,mcy,mr,desk::rimColor);
        art.disc(mcx,mcy,mr-3,0x0000);
        rect(mcx-16,mcy-7,32,6,3,0x67f9);
        rect(mcx-10,mcy+4,20,4,2,0x65bf);
      }else{
        uint16_t primary=i==0?daylightUI::nightPage.action:daylightUI::blue;
        uint16_t secondary=i==0?daylightUI::nightPage.good:daylightUI::slate;
        rect(px+12,py+14,pw*55/100,9,4,primary);
        rect(px+12,py+30,pw*38/100,6,3,secondary);
        rect(px+12,py+ph-16,pw-24,4,2,waves::mix(previewBg,secondary,90));
      }
      caption(themeName(choice),x+16,y+ch-20,active?blue:white,cw-48);
      if(active){
        daylightUI::Canvas art(p,theme);
        art.disc(x+cw-22,y+ch-20,10,blue);
        art.disc(x+cw-22,y+ch-20,4,0xffff);
      }
    }
    if(s.error)text("保存失败",240,432,warn);
  }
  void independent(){text("AI 语音",240,406,mint);}
  void dictationButton(bool recording=false,unsigned seconds=0){
    using B=desk::DictationButton;
    const bool day=light(theme);
    const bool darkBg=dark(theme);
    const int cy=B::top+B::height/2;
    const uint16_t fg=recording?0xffff:(darkBg?0x0863:0xffff);
    const uint16_t recBg=day?(darkBg?daylightUI::rgb(0xdc2626):warn):waves::coral;
    rect(B::left,B::top,B::width,B::height,B::radius,recording?recBg:mint);
    if(recording){
      char timer[20];
      snprintf(timer,sizeof(timer),"%02u:%02u",seconds/60,seconds%60);
      rect(144,cy-9,18,18,4,fg);
      text("结束输入",217,cy,fg,106);
      text(timer,304,cy,fg,77);
    }else{
      icon(Mic,184,cy,fg);
      text("开始输入",258,cy,fg,114);
    }
  }
  void standby(){
    using B=desk::StartButton;
    bool day=light(theme);
    if(day)pageHeader("AI 语音",daylightUI::Scene::cover);
    else{clear();text("AI 语音",240,90,white);}
    microphoneBadge(day?183:196,mint);
    rect(B::left,B::top(day),B::width,B::height,B::radius,mint);
    text("开始对话",240,B::top(day)+B::height/2,dark(theme)?0x0863:0xffff,210);
  }
  void interrupted(){
    clear(daylightUI::Scene::wave);
    microphoneBadge(159,amber);
    text("语音输入已中断",240,274,white);
    text("请松开按键后重试",240,330,amber);
  }
  void listening(const voice::ListeningWave& wave,bool meterOnly=false,const char* status="正在听"){
    if(light(theme)){
      daylightUI::Canvas art(p,theme);
      if(!meterOnly || !art.background(daylightUI::Scene::voice,100,166)){
        pageHeader("AI 语音",daylightUI::Scene::voice);
        icon(Mic,420,45,blue);
        text(status,240,365,blue,370);
        text("下滑退出对话",240,420,dim);
      }
      for(int i=0;i<21;i++){
        int j=abs(i-10);
        int half=6+(54+(10-j)*2)*wave.level[j]/255;
        if(i%2)half=half*3/4;
        int x=50+i*19;
        auto color=daylightUI::blend(mint,art.colors().scenic?white:blue,i/20.f);
        rect(x-5,183-half,11,half*2,5,color);
      }
      return;
    }
    if(!meterOnly) text("AI 语音",240,90,white);
    // Successive samples fan out from the centre, staggered left and right.
    constexpr int age[]={10,8,6,4,2,0,1,3,5,7,9};
    constexpr int height[]={26,46,68,54,85,96,71,88,60,43,25};
    for(int i=0;i<11;i++){
      int idle=8+height[i]/10;
      int half=idle+(height[i]-idle)*wave.level[age[i]]/255;
      rect(70+i*32,221-half,20,half*2,10,i<6?mint:blue);
    }
    if(!meterOnly) text(status,240,356,mint);
  }
  void dialogue(const char* q,const char* a,const char* state){
    auto lines=[&](const char* src,int y,int count,uint16_t color){
      for(int i=0;i<count && *src;i++){
        char line[160]{};
        int width=0,n=0;
        while(*src && n<150){
          auto start=src;
          int advance=glyphAdvance(glyphId(read(src)));
          if(width+advance>(light(theme)?369:315)){src=start;break;}
          width+=advance;
          while(start<src) line[n++]=*start++;
        }
        if(i+1==count && *src) memcpy(line+n,"...",4);
        if(light(theme)) caption(line,40,y+29*i,color,400);
        else text(line,240,y+29*i,color,350);
      }
    };
    lines(q,110,3,mint);
    lines(a,241,5,white);
    text(state,240,light(theme)?420:405,blue,light(theme)?400:302);
  }
  void launch(unsigned code){
    clear(daylightUI::Scene::wave);
    icon(Mic,240,100,mint);
    text("AI 语音",240,156,white);
    const char* message=code==6?"请在 DeskHub 同步 AI 配置":code==7?"请连接 Wi-Fi":
      code==8?"正在校时，请稍后重试":code==10?"麦克风启动失败":"请稍后重试";
    text(message,240,232,amber);
  }
  void draw(const State& s,desk::Battery battery={},const PasswordLine& input={}){
    if(theme!=s.theme)*this=Face(p,s.theme);
    auto m=s.menu;
    if(m==Menu::Main && light(theme))pageHeader("设备设置",daylightUI::Scene::settings,true);
    else{
      clear(m==Menu::Cover?daylightUI::Scene::cover:daylightUI::Scene::detail);
      if(m!=Menu::Cover)backArrow();
    }
    if(m==Menu::Themes){themes(s);return;}
    char a[24],b[24];
    snprintf(a,sizeof(a),"%u%%",unsigned(s.opts.brightness));
    snprintf(b,sizeof(b),"%u%%",unsigned(s.opts.volume));
    constexpr const char* times[]={"常亮","15 秒","30 秒","1 分钟","2 分钟","5 分钟","10 分钟"};
    if(m==Menu::Pair){
      title("AI 助手配对");
      if(s.pairing[0]){
        text("在 DeskHub 输入配对码",240,138,dim,350);
        char line[10]{};
        memcpy(line,s.pairing,4);line[4]=' ';memcpy(line+5,s.pairing+4,4);
        text(line,240,223,mint,418,3);
        text("3 分钟内有效",240,303,dim);
      }else text("正在配对",240,223,mint);
      cell("取消配对",0,1,240,light(theme)?413:380,150,amber);
      return;
    }
    if(m==Menu::Confirm){
      title("保存 AI 配置");
      text(s.incomingKind==1?"保存站点方案":"保存自定义方案",240,135,mint);
      text("允许电脑切换已存方案",240,169,dim);
      text("密钥将保存在设备",240,201,amber);
      text("设备存储未加密",240,238,amber);
      text("仅确认自己发起的配对",240,295,dim);
      actions("取消","确认",380,116,mint);
      return;
    }
    if(m==Menu::Cover){
      bool day=light(theme);
      int pad=day?36:74, w=480-2*pad;
      const char* headTitle=s.error?"保存失败":s.saved?"已保存":"设备设置";
      int headY=day?DayLayout::heading:nightBackY;
      caption(headTitle,day?pad:118,headY,s.error?warn:s.saved?mint:white,180);
      if(s.themeControl) themeButton(themeName(theme));

      // Control Center Dual Quick Tiles: Brightness & Volume
      int tileY=day?92:104, tileH=day?148:126, gap=day?14:12;
      int tileW=(w-gap)/2;
      auto drawTile=[&](int tx,Icon ic,uint16_t accent,const char* labelText,const char* valText,int pct){
        cardBox(tx,tileY,tileW,tileH,22,tile,cardBorder);
        int badgeSz=day?38:32;
        int topCy=tileY+(day?34:28);
        iconBadge(ic,tx+(day?34:28),topCy,accent,badgeSz);
        caption(valText,tx+tileW-16,topCy,white,tileW-60,true);
        caption(labelText,tx+18,tileY+(day?88:74),dim,tileW-36);
        int barW=tileW-32, barY=tileY+tileH-(day?24:20);
        rect(tx+16,barY,barW,10,5,ruleColor);
        int fw=pct*barW/100;
        if(fw>=10) rect(tx+16,barY,fw,10,5,accent);
      };
      drawTile(pad,Sun,amber,"屏幕亮度",a,s.opts.brightness);
      drawTile(pad+tileW+gap,Bell,lilac,"提示音量",s.opts.volume?b:"静音",s.opts.volume);

      // 3-Column Device Status Card (Wi-Fi | DeskHub | Battery)
      int stY=tileY+tileH+(day?14:12), stH=day?84:72;
      cardBox(pad,stY,w,stH,20,tile,cardBorder);
      char batText[16];
      if(battery.valid()) snprintf(batText,sizeof(batText),"%u%%",battery.percent());
      else snprintf(batText,sizeof(batText),"%s",battery.raw==desk::Battery::absent?"未接":"未知");
      struct StItem { const char* k; const char* v; uint16_t c; };
      StItem items[3]={
        {"Wi-Fi",s.wifi?"已连":"未连",s.wifi?mint:dim},
        {"电脑",s.pc?"在线":"离线",s.pc?blue:dim},
        {"电量",batText,battery.valid()?mint:dim}
      };
      daylightUI::Canvas art(p,theme);
      for(int i=0;i<3;i++){
        int cx=pad+w*(2*i+1)/6;
        if(i>0){
          int dx=pad+w*i/3;
          for(int yy=stY+16;yy<stY+stH-16;yy++) p[yy*480+dx]=ruleColor;
        }
        int tw=measure(items[i].k,w/3-18);
        int sx=cx-(tw+14)/2;
        art.disc(sx+4,stY+stH/2-13,4.2f,items[i].c);
        caption(items[i].k,sx+14,stY+stH/2-13,dim,w/3-18);
        text(items[i].v,cx,stY+stH/2+16,white,w/3-10);
      }

      // Bottom "全部设置 ›" Pill
      int btnY=stY+stH+(day?16:12), btnH=day?54:46;
      cardBox(pad,btnY,w,btnH,btnH/2,selected,waves::mix(cardBorder,blue,110));
      text("全部设置",234,btnY+btnH/2,blue,180);
      desk::arrow(p,294,btnY+btnH/2,true,blue,7);
      return;
    }
    constexpr const char* styles[]={"九柱","流光","点阵","回声","声线"};
    if(m==Menu::Wave){
      title("声纹样式");
      for(int i=0;i<waves::Count;++i){
        int y=113+i*60;
        bool active=i==s.wave;
        rect(light(theme)?36:80,y-24,light(theme)?408:320,48,14,active?selected:tile);
        text(styles[i],240,y,active?mint:white);
        if(active){
          rect(349,y-8,16,16,8,mint);
          rect(354,y-3,6,6,3,selected);
        }
      }
    }else if(m==Menu::Schedule){schedulePage(s);return;}
    if(m==Menu::Host || m==Menu::Port || s.editingTime()){keypadPage(s);return;}
    if(m==Menu::Password){keyboard(s,input);return;}
    if(m==Menu::Main){
      if(!light(theme)) caption("设备设置",162,nightBackY,white,130);
      if(s.themeControl) themeButton("主题");
      int pad=menuPad(theme), w=480-2*pad, rh=menuRowH(theme);
      int g1=menuGroup1Y(theme), g2=menuGroup2Y(theme);
      const Icon icons[]={Sun,Bell,Moon,Pc,Wifi,Sliders};
      const char* names[]={"屏幕亮度","提示音量","自动息屏","连接电脑","Wi-Fi","更多设置"};
      const char* values[]={a,s.opts.volume?b:"静音",s.schedule.enabled?"已定时":times[s.opts.timeout],
        !s.pcEnabled?"已关闭":s.pc?"已连接":"未连接",s.wifi?"已连接":"未连接",""};
      daylightUI::Canvas canvas(p,theme);
      const auto& c=canvas.colors();
      const uint16_t colors[]={amber,lilac,c.scenic?c.cool:blue,mint,c.cool,dim};

      cardBox(pad,g1,w,rh*3,20,tile,cardBorder);
      cardBox(pad,g2,w,rh*3,20,tile,cardBorder);
      for(int i=0;i<6;i++){
        int y=menuCenter(theme,i);
        iconBadge(icons[i],pad+30,y,colors[i],light(theme)?32:28);
        caption(names[i],pad+58,y,white,155);
        uint16_t vc=(i==2 && s.schedule.enabled)?blue:(i==3 && s.pc && s.pcEnabled)||(i==4 && s.wifi)?mint:dim;
        caption(values[i],pad+w-32,y,vc,124,true);
        desk::arrow(p,pad+w-18,y,true,dim,6);
        if(i%3<2){
          int dy=(i<3?g1:g2)+(i%3+1)*rh;
          for(int xx=pad+58;xx<pad+w-14;xx++) p[dy*480+xx]=ruleColor;
        }
      }
      return;
    }else if(m==Menu::Desktop){
      title("连接电脑");
      row(Pc,133,"自动连接",s.pcEnabled?"开启":"关闭",mint,false,s.pcEnabled?1:0);
      text(!s.pcEnabled?"已停止连接":s.pc?"已连接":!s.wifi?"等待 Wi-Fi":s.host[0]?"等待电脑":"未设置电脑地址",240,207,s.pc?mint:dim);
      char address[28]{};
      if(s.host[0]) snprintf(address,sizeof(address),"%s:%s",s.host,s.port);
      text(s.host[0]?address:"仅使用 Wi-Fi 也可查看天气",240,251,dim,385);
      cell("修改电脑地址",0,1,240,326,252,blue);
    }else if(m==Menu::More){
      title("更多设置");
      row(Rotate,120,"自动旋转",s.opts.rotate?"开启":"关闭",mint,false,s.opts.rotate?1:0);
      row(Bell,180,"提醒亮屏",s.opts.wake?"开启":"关闭",blue,false,s.opts.wake?1:0);
      constexpr const char* gain[]={"18 dB","24 dB","30 dB","34.5 dB"};
      row(Mic,240,"麦克风增益",gain[(s.gain-6)/2],lilac,false);
      row(Sliders,300,"声纹样式",styles[s.wave],mint);
      row(Mic,360,"AI 助手",s.profileKind==1?"站点":s.profileKind==2?"自定义":"未配置",blue);
    }else if(m==Menu::Assistant){
      title(s.error?"保存失败":"AI 助手",s.error?warn:white);
      if(s.profileKind){
        text("当前方案",240,114,dim);
        text(s.profileKind==1?"CloudHub 站点":"自定义直连",240,163,s.profileKind==1?mint:blue);
        text(s.profileHost,240,206,white,390);
        if(s.dualProfile) cell(s.profileKind==1?"切换到自定义":"切换到站点",0,1,240,273,246,mint);
        else text("另一方案需先同步",240,273,dim);
      }else text("请在 DeskHub 同步配置",240,206,dim);
      if(s.provisioned) cell(s.erase?"再次点击确认清除":s.dualProfile?"清除两套配置":"清除助手配置",0,1,240,351,246,s.erase?warn:amber);
    }else if(m==Menu::Light || m==Menu::Sound){
      bool isLight=m==Menu::Light;
      auto color=isLight?amber:lilac;
      int value=isLight?s.opts.brightness:s.opts.volume;
      title(isLight?"屏幕亮度":"提示音量");
      iconBadge(isLight?Sun:Bell,240,124,color,52);
      text(isLight?a:b,240,192,white,260,2);
      int start=levelStart(theme);
      int track=480-2*start;
      int trH=44;
      cardBox(start,levelY-trH/2,track,trH,trH/2,tile,cardBorder);
      int fill=(std::max)(trH,value*track/100);
      if(value>0){
        rect(start,levelY-trH/2,fill,trH,trH/2,color);
        rect(start+fill-15,levelY-11,5,22,2,0xffff);
      }
      int by=360;
      cell("-",0,3,145,by,88,white,false,52);
      cell(isLight?"适中":"试听",1,3,240,by,88,s.previewing?mint:color,s.previewing,52);
      cell("+",2,3,335,by,88,white,false,52);
      if(!isLight && !value) text("静音  点试听预览 30%",240,410,dim);
    }else if(m==Menu::Timeout){
      title("自动息屏");
      for(int i=0;i<7;i++){
        bool on=i==s.opts.timeout;
        cell(times[i],i%2,2,i%2?320:160,127+i/2*66,145,on?mint:dim,on,54);
      }
      cell("定时息屏",1,2,320,325,145,blue,s.schedule.enabled,54);
      if(s.schedule.enabled){
        auto& plan=s.schedule;
        char summary[48];
        snprintf(summary,sizeof(summary),"%02u:%02u - %s%02u:%02u",unsigned(plan.start/60),
                 unsigned(plan.start%60),plan.start>plan.end?"次日 ":"",unsigned(plan.end/60),unsigned(plan.end%60));
        text(s.clockReady?summary:"等待校时后生效",240,375,s.clockReady?mint:amber);
      }else text("触摸唤醒",240,375,dim);
    }else if(m==Menu::Networks) networks(s);
    else if(m==Menu::Joining){
      title("Wi-Fi");
      icon(Wifi,240,128,mint);
      text(s.nets[s.chosen].name,240,197);
      text("正在连接",240,257,mint);
      cell("取消",0,1,240,light(theme)?413:381,142,dim);return;
    }else if(m==Menu::Phone){
      title("手机配网");
      icon(Wifi,240,144,mint);
      text("重启并开启配网热点",240,212);
      text("未保存可返回原网络",240,254,dim);
      cell("重启配网",0,1,240,327,200,mint,true);
    }
    if(s.error && m!=Menu::Networks) text("设置失败",240,423,warn);
    else if(s.saved) text("已保存",240,423,mint);
  }
};
}
