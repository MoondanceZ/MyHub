#pragma once
#include "AiSync.h"
#include "Theme.h"
#include "SessionBook.h"
#include "TouchGesture.h"
#ifndef __wasm__
#include "SettingsSync.h"
#endif

namespace desk {
// Type 4: version, six 16-bit tenths, four 32-bit quantities, big endian.
// All-one fields mean unavailable. Zero is a valid measurement.
struct Metrics {
  static constexpr uint16_t missing=0xffff;
  static constexpr uint32_t absent=0xffffffff;
  uint16_t load[3]={missing,missing,missing};
  uint16_t cpuTemp=missing, gpuTemp=missing, watts=missing;
  uint32_t used=absent, total=absent, down=absent, up=absent;
};

enum class Hardware : uint8_t { Overview, Cpu, Memory, Gpu, Network, Count };
// Display order differs from the DeskHub wire format and the icon/font atlases.
constexpr int metricIndex(Hardware part){
  return part==Hardware::Memory?2:part==Hardware::Gpu?1:int(part)-1;
}
constexpr int hardwareRowStep=74;
constexpr int hardwareRowY(int row){return 110+hardwareRowStep*row;}
// The first three rows are centred 12 px below the label. Split their
// touch targets halfway between centres. Both speed readings open Network.
constexpr Hardware hardwareAt(int y){
  for(int row=0;row<3;row++){
    if(y<hardwareRowY(row)+12+hardwareRowStep/2) return Hardware(row+1);
  }
  return Hardware::Network;
}
// Hardware details form a bounded strip inside the monitor panel.
constexpr int metricY(int i){return 121+i*91;}
constexpr Hardware navigateHardware(Hardware part,Gesture action,int y=0,deviceui::Theme theme=deviceui::Theme::Night){
  if(part==Hardware::Overview){
    if(action==Gesture::Tap && deviceui::light(theme)){
      return y<174?Hardware::Cpu:y<265?Hardware::Gpu:y<362?Hardware::Memory:Hardware::Network;
    }
    if(action==Gesture::Tap) return hardwareAt(y);
    return action==Gesture::Up?Hardware::Cpu:part;
  }
  if(action==Gesture::Tap || action==Gesture::Down)
    return Hardware::Overview;
  if(action==Gesture::Left && part!=Hardware::Network) return Hardware(int(part)+1);
  if(action==Gesture::Right && part!=Hardware::Cpu) return Hardware(int(part)-1);
  return part;
}

// Only the selected graph is copied across the display queue. A missing
// sample is a gap, not a zero-load measurement.
struct Trend {
  static constexpr int seconds=60;
  Hardware part=Hardware::Overview;
  uint32_t values[2][seconds]{};
  uint32_t peak(int series) const {
    uint32_t result=Metrics::absent;
    for(auto v:values[series])
      if(v!=Metrics::absent && (result==Metrics::absent || v>result)) result=v;
    return result;
  }
  uint32_t average() const {
    uint64_t sum=0;
    unsigned n=0;
    for(auto v:values[0]) if(v!=Metrics::absent){sum+=v;++n;}
    return n?uint32_t((sum+n/2)/n):Metrics::absent;
  }
};

struct Monitor {
  Metrics sample;
  uint32_t received=0;
  bool supported=false, fresh=false;
  Hardware part=Hardware::Overview;
  struct Entry {
    uint16_t cpu, gpu, memory, gpuTemp;
    uint32_t down, up;
  };
  Entry history[Trend::seconds]{};
  uint32_t bucket=0;
  int cursor=0, count=0;
  void update(const Metrics& next,uint32_t now){
    // Round to the nearest second from a fixed origin, so packet jitter
    // and duplicate updates don't stretch or compress the graph.
    if(!fresh || now-received>=5000){
      bucket=now-500;
      count=1;
    }else{
      while(now-bucket>=1000){
        bucket+=1000;
        cursor=(cursor+1)%Trend::seconds;
        if(count<Trend::seconds) ++count;
        memset(&history[cursor],0xff,sizeof(Entry));
      }
    }
    history[cursor]={next.load[0],next.load[1],next.load[2],next.gpuTemp,next.down,next.up};
    sample=next;
    received=now;
    supported=fresh=true;
  }
  bool expire(uint32_t now){
    if(!fresh || now-received<5000) return false;
    sample=Metrics{};
    count=0;
    fresh=false;
    return true;
  }
  void snapshot(Trend& out) const {
    out.part=part;
    if(part==Hardware::Overview) return;
    memset(out.values,0xff,sizeof(out.values));
    for(int i=0;i<count;i++){
      const auto& m=history[(cursor+Trend::seconds-i)%Trend::seconds];
      int slot=Trend::seconds-1-i;
      if(part==Hardware::Network){
        out.values[0][slot]=m.down;
        out.values[1][slot]=m.up;
      }else{
        auto load=part==Hardware::Cpu?m.cpu:part==Hardware::Gpu?m.gpu:m.memory;
        if(load<=1000) out.values[0][slot]=load;
        if(part==Hardware::Gpu && m.gpuTemp!=Metrics::missing) out.values[1][slot]=m.gpuTemp;
      }
    }
  }
};

// Only the standalone board negotiates multiplexing. Old senders can still
// return a v1 or v2 AI frame. Never allocate from a peer-controlled length.
class PanelReceiver {
  uint8_t frame[6+SessionBook::capacity*SessionBook::stride]{};
  static_assert(8+SessionBook::titleBytes<=sizeof(frame),"Title must fit in a panel frame");
  size_t used=0;
  static uint16_t word(const uint8_t* p){return (uint16_t(p[0])<<8)|p[1];}
  static uint32_t wide(const uint8_t* p){return (uint32_t(word(p))<<16)|word(p+2);}
public:
  Receiver ai;
  Metrics metrics;
  bool changed=false;
  bool requested=false;
  size_t pairSize=0;
  uint8_t pairPacket[65]{};
  size_t weatherSize=0;
  uint8_t weatherPacket[128]{};
#ifndef __wasm__
  uint8_t request[deviceui::SettingsSync::size]{};
#endif
  void reset(){ pairSize=0; weatherSize=0; requested=false; used=0; changed=false; ai={}; metrics={}; }
  bool feed(const uint8_t* bytes,size_t count,SessionBook* sessions=nullptr,
            bool (*speech)(const uint8_t*,size_t)=nullptr){
    for(size_t i=0;i<count;i++){
      uint8_t b=bytes[i];
      if(used==0 && b!=3 && b!=4 && b!=5 && b!=6 && b!=7 && b!=8 && b!=9 && b!=12) return false;
      if(used>0 && used<3 && b!=0) return false;
      frame[used++]=b;
      if(used<5) continue;
      size_t length=word(frame+3);
      if(used==5){
        if(frame[0]==12 && (length<4 || length>sizeof(weatherPacket))) return false;
        if(frame[0]==9 && (!speech || !length || length>sizeof(frame)-5)) return false;
        if(frame[0]==8 && (pairSize || (length!=1 && length!=sizeof(pairPacket)))) return false;
        if(frame[0]==7){
#ifdef __wasm__
          return false;
#else
          if(requested || length!=sizeof(request)) return false;
#endif
        }
        if(frame[0]==3 && length!=14 && length!=22 && length!=26 && length!=28) return false;
        if(frame[0]==4 && length!=29) return false;
        if(frame[0]==5 && (!sessions || length>sizeof(frame)-5 || length%SessionBook::stride!=1)) return false;
        if(frame[0]==6 && (!sessions || length!=3+SessionBook::titleBytes)) return false;
      }
      if(used!=5+length) continue;
      if(frame[0]==12){
        memcpy(weatherPacket,frame+5,length);
        weatherSize=length;
      }else if(frame[0]==9){
        if(!speech(frame+5,length)) return false;
      }else if(frame[0]==8){
        // 14/15 select an already provisioned site/custom profile with a MAC.
        if(length==1 ? frame[5]!=3 && frame[5]!=6 : frame[5]!=7 && frame[5]!=14 && frame[5]!=15) return false;
        memcpy(pairPacket,frame+5,length);
        pairSize=length;
      }else if(frame[0]==7){
#ifndef __wasm__
        memcpy(request,frame+5,sizeof(request));
        requested=true;
#endif
      }else if(frame[0]==3){
        if(!ai.feed(frame,used)) return false;
      }else if(frame[0]==5){
        if(!sessions || !sessions->update(frame+5,length)) return false;
      }else if(frame[0]==6){
        if(!sessions || frame[5]!=1) return false;
        sessions->receiveTitle(word(frame+6),frame+8);
      }else{
        if(frame[5]!=1) return false;
        Metrics m;
        for(int j=0;j<3;j++){
          uint16_t value=word(frame+6+2*j);
          if(value<=1000) m.load[j]=value;
        }
        m.cpuTemp=word(frame+12); m.gpuTemp=word(frame+14); m.watts=word(frame+16);
        m.used=wide(frame+18); m.total=wide(frame+22);
        m.down=wide(frame+26); m.up=wide(frame+30);
        metrics=m;
        changed=true;
      }
      used=0;
    }
    return true;
  }
};

enum class Page { Clock, Ai, System, Voice, Settings };
constexpr Page home(bool graphics){
  return graphics?Page::Clock:Page::Ai;
}
// A saved selection can be temporarily unavailable during reconnection.
inline Page visiblePage(Page page,bool monitor,bool graphics,bool ai){
  if((page==Page::Clock || page==Page::Settings) && graphics) return page;
  if(!ai || page==Page::Voice) return Page::Voice;
  return page==Page::System && monitor && graphics ? Page::System : Page::Ai;
}
inline Page adjacent(Page page,bool forward,bool monitor,bool graphics=true,bool ai=true){
  Page pages[5];
  int count=0;
  if(graphics) pages[count++]=Page::Clock;
  if(ai) pages[count++]=Page::Ai;
  if(ai && monitor && graphics) pages[count++]=Page::System;
  pages[count++]=Page::Voice;
  if(graphics) pages[count++]=Page::Settings;
  for(int i=0;i<count;i++)
    if(pages[i]==page) return pages[(i+(forward?1:count-1))%count];
  return pages[0];
}
}
