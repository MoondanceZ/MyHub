#pragma once
#include <stdint.h>
#include <stddef.h>

namespace desk {
// Frame type 3, big-endian length 28 (v5 input request or v4 completion), 26 (v3), 22 (v2) or 14 (v1). No titles or chat text.
struct Source {
  uint8_t state, running, waiting, finished;
};
struct Summary {
  bool online = false;
  bool needsInput = false; // v5 uses the event counters for pending requests only.
  uint8_t unread = 0;
  uint16_t noticeId = 0;
  Source sources[5]{};
  // Codex 5h / weekly, Gemini 5h / weekly. 255 means unavailable.
  uint8_t remaining[4]={255,255,255,255};
  unsigned active() const {
    unsigned n=0;
    for(const auto& s:sources) n+=s.running+s.waiting;
    return n;
  }
  unsigned done() const {
    unsigned n=0;
    for(const auto& s:sources) n+=s.finished;
    return n;
  }
  // Multiple updates may arrive before the display task can take the next one.
  void merge(const Summary& next) {
    if(!next.online){ *this={}; return; }
    online=true; unread=next.unread;
    if(next.done()){
      if(needsInput!=next.needsInput) clearEvents();
      needsInput=next.needsInput;
      noticeId=done()?0:next.noticeId;
    }
    for(int i=0;i<4;++i) remaining[i]=next.remaining[i];
    for(int i=0;i<5;++i){
      unsigned total=sources[i].finished+next.sources[i].finished;
      if(needsInput && total>next.sources[i].waiting) total=next.sources[i].waiting;
      sources[i]=next.sources[i];
      sources[i].finished=uint8_t(total>255?255:total);
    }
    if(needsInput && !done()) clearEvents();
  }
  void clearEvents(){ needsInput=false; noticeId=0; for(auto& s:sources) s.finished=0; }
};

// The touch targets and the rendered rows share the same quota-dependent bounds.
struct SourceRows {
  static constexpr int top=82, end=390;
  bool quota[5]{};
  int bottom[5]{};
  explicit SourceRows(const Summary& data,int bottomEdge=end){
    int height=bottomEdge-top;
    for(int i=0;i<2;++i){
      quota[i]=data.remaining[2*i]<=100 || data.remaining[2*i+1]<=100;
      if(quota[i]) height-=26;
    }
    int offset=top;
    for(int i=0;i<5;++i){
      if(quota[i]) offset+=26;
      bottom[i]=offset+height*(i+1)/5;
    }
  }
  // Header and footer open all sessions.
  int source(int y) const {
    if(y>=top) for(int i=0;i<5;i++) if(y<bottom[i]) return i;
    return 5;
  }
};

class Receiver {
  uint8_t frame[33]{};
  size_t used=0;
public:
  Summary latest;
  bool changed=false;
  bool feed(const uint8_t* bytes,size_t n){
    constexpr uint8_t prefix[]={3,0,0,0};
    for(size_t i=0;i<n;++i){
      if(used<sizeof(prefix) && bytes[i]!=prefix[used]) return false;
      if(used==4 && bytes[i]!=14 && bytes[i]!=22 && bytes[i]!=26 && bytes[i]!=28) return false;
      if(used==5 && !(frame[4]==28 && bytes[i]==5) && bytes[i]!=(frame[4]==14?1:frame[4]==22?2:frame[4]==26?3:4)) return false;
      frame[used++]=bytes[i];
      if(used<5 || used!=size_t(5+frame[4])) continue;
      used=0;
      Summary s;
      s.online=true; s.unread=frame[6];
      for(int j=0;j<(frame[5]==1?3:5);++j){
        auto p=frame+7+4*j;
        if(p[0]>7) return false;
        s.sources[j]={p[0],p[1],p[2],p[3]};
      }
      if(frame[5]>=3) for(int j=0;j<4;j++)
        if(frame[27+j]<=100) s.remaining[j]=frame[27+j];
      if(frame[5]==5){
        s.needsInput=true;
        if(!s.done()) return false;
        for(auto& source:s.sources) if(source.finished>source.waiting) return false;
      }
      if(frame[5]>=4){
        s.noticeId=uint16_t(frame[31])<<8 | frame[32];
        if((!s.needsInput && !s.noticeId) || s.noticeId>9999 || (s.noticeId && s.done()!=1)) return false;
      }
      latest.merge(s);
      changed=true;
    }
    return true;
  }
  Summary take(){
    auto s=latest;
    latest.clearEvents();
    changed=false;
    return s;
  }
};

// Only count time when an alert is visible. Recording, edits and XiaoZhi
// conversations take priority. Reconnect sends a snapshot without past alerts.
struct Display {
  Summary status;
  bool showing=false;
  uint32_t since=0;
  bool tick(uint32_t now,bool available){
    if(!available){ showing=false; return false; }
    if(!status.done()) return false;
    if(!showing){ showing=true; since=now; }
    if(now-since>=8000){ dismiss(); return false; }
    return true;
  }
  void dismiss(){ status.clearEvents(); showing=false; }
  void update(const Summary& next){
    if(next.done() || !next.online) showing=false;
    status.merge(next);
  }
};
}
