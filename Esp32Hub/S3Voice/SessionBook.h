#pragma once
#include <stdint.h>
#include <stddef.h>
#include "AiSync.h"
#include "TouchGesture.h"
#include "PageSlide.h"
#include <string.h>
#ifndef __wasm__
#include <mutex>
#endif

namespace desk {
// Only the selected row is copied to the display task. The other records
// stay in wire format in the main task, independent of the frame assembler.
struct SessionCard {
  uint16_t index=0, count=0, number=0;
  uint8_t source=0, provider=0, state=0;
  bool unread=false, supported=false, titles=false;
  uint32_t seconds=0;
};

class SessionBook {
public:
  static constexpr unsigned capacity=512, stride=8;
  static constexpr unsigned titleWidth=288,titleHeight=56,titleBytes=titleWidth*titleHeight/4;
private:
  uint8_t rows[capacity*stride]{};
  uint16_t selected=0, count=0;
  // selected is a raw directory position. page and total refer to the tapped source.
  uint16_t page=0, total=0;
  uint8_t filter=5;
  bool supported=false;
  bool titles=false, request=false, waiting=false;
  uint32_t sent=0;
  uint16_t titleId=0, noticeId=0;
  uint16_t target() const {
    return noticeId?noticeId:(selected && count?number(selected-1):0);
  }
  uint8_t pixels[titleBytes]{};
#ifndef __wasm__
  std::mutex guard;
#endif
  void clearTitle(){
#ifndef __wasm__
    std::lock_guard<std::mutex> lock(guard);
#endif
    waiting=request=false;
    if(titleId) memset(pixels,0,sizeof(pixels));
    titleId=0;
  }
  uint16_t number(int i) const {
    const auto* p=rows+i*stride;
    return uint16_t(p[0])<<8 | p[1];
  }
public:
  bool changed=false;
  bool open() const { return page!=0; }
  void close(){ selected=page=total=0; filter=5; if(!noticeId) clearTitle(); }
  void reset(){ noticeId=0; close(); count=0; supported=changed=titles=false; }
  // A completion borrows the existing title buffer without navigating away
  // from the user's selected detail. Late replies must match the current ID.
  void focusNotice(uint16_t id){
    if(!titles) id=0;
    if(noticeId==id) return;
    noticeId=id;
    clearTitle();
    request=titles && target();
  }
  uint16_t requestedTitle(uint32_t now){
    if(!request || !titles || !target()) return 0;
    request=false;
    sent=now;
    waiting=true;
    return target();
  }
  bool pendingNotice() const { return noticeId && (request || waiting); }
  bool awaiting(uint32_t now) const { return waiting && now-sent<140; }
  void receiveTitle(uint16_t id,const uint8_t* data){
    if(!titles || !id || target()!=id) return;
#ifndef __wasm__
    std::lock_guard<std::mutex> lock(guard);
#endif
    memcpy(pixels,data,titleBytes);
    titleId=id;
    waiting=false;
    changed=true;
  }
  // The display task reads only this image, never the mutable list.
  template<class Draw> bool paintTitle(uint16_t id,Draw draw){
#ifndef __wasm__
    std::lock_guard<std::mutex> lock(guard);
#endif
    return id && titleId==id && draw(pixels);
  }
  void select(int source=5,int position=1,uint16_t keep=0){
    if(!noticeId && (!keep || !titles || titleId!=keep)) clearTitle();
    filter=source>=0 && source<5?uint8_t(source):5;
    selected=page=total=0;
    for(int i=0;i<count;++i){
      if(filter!=5 && (rows[i*stride+2]&15)!=filter) continue;
      ++total;
      if(keep ? number(i)==keep : total==position){
        selected=uint16_t(i+1);
        page=total;
      }
    }
    if(!selected){
      if(keep || total){close();return;}
      page=1; // Empty source or older DeskHub without a directory.
    }
    if(!noticeId) request=titles && selected;
  }
  // Keep identity across reordering and across independent desktop renders.
  uint32_t key() const {
    return open()?((uint32_t(filter+1)<<16)|(selected?number(selected-1):0)):0;
  }
  void restore(uint32_t value){
    if(value) select(int(value>>16)-1,1,uint16_t(value));
    else close();
  }
  // Horizontal swipes and arrow taps share the current source's circular list.
  Slide navigate(const Summary& data,Gesture action,int x=0,int y=0,int bottomEdge=SourceRows::end){
    if(!open()){
      if(action==Gesture::Tap) select(SourceRows(data,bottomEdge).source(y));
      else if(action==Gesture::Up) select(5,1);
      else return Slide::None;
      return Slide::Up;
    }
    if(action==Gesture::Tap && total>1 && y>=341 && y<401 && (x<186 || x>=294))
      action=x>=294?Gesture::Left:Gesture::Right;
    if(action==Gesture::Tap || action==Gesture::Down){
      close();
      return Slide::Down;
    }
    if(total<2 || (action!=Gesture::Left && action!=Gesture::Right)) return Slide::None;
    bool next=action==Gesture::Left;
    select(filter,1+(page-1+(next?1:total-1))%total);
    return next?Slide::Left:Slide::Right;
  }
  bool update(const uint8_t* payload,size_t size){
    if(!size || (payload[0]&127)!=1 || size>1+sizeof(rows) || (size-1)%stride) return false;
    for(size_t i=1;i<size;i+=stride){
      auto p=payload+i;
      unsigned id=unsigned(p[0])<<8 | p[1];
      if(!id || id>9999 || (p[2]&15)>=5 || (p[2]>>4)>2 || (p[3]&127)>9) return false;
    }
    auto keep=key();
    memcpy(rows,payload+1,size-1);
    count=uint16_t((size-1)/stride);
    supported=changed=true;
    titles=(payload[0]&128)!=0;
    if(!titles) focusNotice(0);
    if(keep) restore(keep);
    return true;
  }
  SessionCard card() const {
    SessionCard result;
    result.index=page;
    result.count=open()?total:count;
    result.source=filter;
    result.supported=supported;
    result.titles=titles;
    if(!selected || !count) return result;
    auto p=rows+(selected-1)*stride;
    result.number=number(selected-1);
    result.source=p[2]&15;
    result.provider=p[2]>>4;
    result.state=p[3]&127;
    result.unread=(p[3]&128)!=0;
    result.seconds=(uint32_t(p[4])<<24)|(uint32_t(p[5])<<16)|(uint32_t(p[6])<<8)|p[7];
    return result;
  }
};
}
