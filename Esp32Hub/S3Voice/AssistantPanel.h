#pragma once
#include "PanelRim.h"
#include "SpeechBuffer.h"
#include "SettingsPanel.h"
#include <mutex>
#include <cstdlib>

namespace desk {
// Type 9. Four caption strips plus a status strip, rendered with DeskHub's CJK fonts.
// Keep the large buffers out of the task stacks and out of internal SRAM.
class AssistantPanel {
  std::mutex guard;
  uint8_t* image=nullptr;
  using Allocator=void*(*)(size_t);
  Allocator allocate=nullptr;
  bool reserve(size_t bytes){
    if(!image && allocate) image=static_cast<uint8_t*>(allocate(bytes));
    return image!=nullptr;
  }
  static constexpr size_t strip=288*56/4;
  static constexpr size_t capacity=speech::capacity;
  size_t released=0;
  size_t occupied() const {return used<capacity?used:capacity;}
  unsigned next=0;
  bool local=false;
  const char* label=nullptr;
  // First strip holds bounded local text instead of desktop bitmaps.
  static constexpr int lineSize=512;
  bool leaving=false, captions=false, repaint=true;
public:
  // Stage split captions in PSRAM so even a meter repaint sees a complete pair.
  static constexpr size_t storage=strip*6+capacity;
  enum State { Off, Ready, Waiting, Playing, Played } state=Off;
  bool changed=false;
  size_t used=0;
  void attach(uint8_t* memory){image=memory;}
  void onDemand(Allocator allocator){allocate=allocator;}
  bool available() const {return allocate || image;}
  bool allocated() const {return image!=nullptr;}
  bool playable() const {return state==Playing || (state==Waiting && used>=6400);}
  bool creditDue(size_t played){
    if(state!=Waiting || played>used || played<released+speech::credit) return false;
    released+=speech::credit;
    return true;
  }
  bool active() const {return state!=Off;}
  const uint8_t* audio() const {return image+5*strip;}
  void reset(){
    std::lock_guard<std::mutex> lock(guard);
    if(image){
      if(local && allocate) memset(image,0,2*lineSize);
      else{memset(image,0,5*strip+occupied());memset(image+5*strip+capacity,0,strip);}
      if(allocate){free(image);image=nullptr;}
    }
    local=captions=false; repaint=true;
    state=Off; next=0; used=released=0; leaving=false; changed=true;
  }
  bool display(const char* status,const char* question=nullptr,const char* answer=nullptr){
    std::lock_guard<std::mutex> lock(guard);
    if(!local){
      if(!reserve(2*lineSize)) return false;
      memset(image,0,2*lineSize);
    }
    local=true;
    label=status;
    state=Ready;
    if(question){
      captions=true;
      snprintf(reinterpret_cast<char*>(image),lineSize,"%s",question);
      snprintf(reinterpret_cast<char*>(image)+lineSize,lineSize,"%s",answer?answer:"");
    }
    repaint=true;
    return true;
  }
  void cancel(){reset();leaving=true;}
  bool feed(const uint8_t* data,size_t length){
    if(!available() || !length || local) return false;
    unsigned op=*data++; --length;
    if(!op && !length){reset();return true;}
    if(leaving) return true; // Discard packets in flight until DeskHub confirms exit.
    if(op==7){
      if(state!=Waiting || next!=7 || !length || length>3200 || length%2) return false;
      if(!speech::append(image+5*strip,used,released,data,length)) return false;
      used+=length;
      return true;
    }
    if(op==10) op=1;
    if(length!=strip || op<1 || op>8) return false;
    std::lock_guard<std::mutex> lock(guard);
    if(op==1){
      if(state==Off){
        if(!reserve(storage)) return false;
        memset(image,0,strip*5);
      }
      if(used) memset(image+5*strip,0,occupied());
      used=released=0; next=0; state=Ready;
    }else if(op==6 && state==Ready){
      captions=true;
      state=Waiting; next=2;
    }else if(op>=2 && op<=5 && state==Waiting && (next==op || (op==4 && next==7))){
      auto* pending=image+5*strip+capacity;
      if(op==2 || op==4) memcpy(pending,data,strip);
      else{
        auto* pair=image+(op-3)*strip;
        memcpy(pair,pending,strip);
        memcpy(pair+strip,data,strip);
        if(op==3) memset(image+2*strip,0,2*strip);
        changed=repaint=true;
      }
      next=op==5?7:op+1;
      return true;
    }else if(op==8 && state==Waiting && used && next==7){
      state=Playing;
    }else return false;
    memcpy(image+4*strip,data,strip);
    changed=repaint=true;
    return true;
  }

  struct Rows {int first,count;};
  Rows draw(uint16_t* pixels,uint32_t peak=0,bool automatic=false,bool sameView=false,
            const voice::ListeningWave& wave={},deviceui::Theme theme=deviceui::Theme::Night){
    std::lock_guard<std::mutex> lock(guard);
    bool meterOnly=sameView && !repaint && image;
    const bool listening=automatic && !captions;
    Rows rows=meterOnly?(listening?Rows{124,194}:Rows{22,62}):Rows{0,480};
    bool light=deviceui::light(theme);
    if(light && listening && image){
      deviceui::Face(pixels,theme).listening(wave,meterOnly,local?label:"正在听");
      repaint=false;
      return meterOnly?Rows{100,166}:Rows{0,480};
    }
    daylightUI::Canvas art(pixels,theme);
    auto& colors=art.colors();
    if(light){
      if(meterOnly && art.background(daylightUI::Scene::session,16,62)){
        // Only restore the meter strip, leaving the question and answer untouched.
        rows={16,62};
      }else{
        meterOnly=false;
        rows={0,480};
        deviceui::Face(pixels,theme).pageHeader("AI 语音",daylightUI::Scene::session);
      }
    }
    else memset(pixels+rows.first*480,0,rows.count*480*2);
    if(!image) return rows;
    repaint=false;
    uint16_t mint=light?colors.good:0x67f9,blue=light?colors.action:0x65bf;
    if(!light)drawRim(pixels);
    if(listening){
      deviceui::Face(pixels,theme).listening(wave,meterOnly,local?label:"正在听");
      return rows;
    }
    // A small equalizer above the question, followed by the answer and action hint.
    for(int i=0;i<13;i++){
      constexpr int bars[]={3,6,10,5,14,9,18,9,14,5,10,6,3};
      int h=bars[i]+(peak>3000?3000:peak)*bars[i]/4500;
      for(int y=-h;y<=h;y++)
        for(int x=-2;x<=2;x++) pixels[((light?46:52)+y)*480+(light?376:240)+10*(i-6)+x]=i<6?mint:blue;
    }
    if(meterOnly){
      if(light) deviceui::Face(pixels,theme).caption("AI 语音",44,45,colors.text,184);
      return rows;
    }
    if(light)art.divider(213);
    else for(int x=78;x<402;x++) pixels[213*480+x]=0x11a7;
    if(local){
      auto* q=reinterpret_cast<char*>(image);
      deviceui::Face(pixels,theme).dialogue(q,q+lineSize,label);
      return rows;
    }
    for(int i=0;i<5;i++){
      int top=i<2?91+i*56:i<4?224+(i-2)*56:350;
      auto color=i<2?mint:i<4?(light?colors.text:uint16_t(0xffff)):blue;
      auto* src=image+i*strip;
      for(int y=0;y<56;y++) for(int x=0;x<288;x++){
        unsigned alpha=(src[y*72+x/4]>>(6-2*(x%4)))&3;
        if(alpha) pixels[(top+y)*480+x+96]=light?waves::mix(pixels[(top+y)*480+x+96],color,alpha*85+1):waves::shade(color,alpha*85+1);
      }
    }
    return rows;
  }
};
}
