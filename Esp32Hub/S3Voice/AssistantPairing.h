#pragma once
#include <mbedtls/gcm.h>
#include <mbedtls/platform_util.h>
#include <mbedtls/md.h>
#include <mbedtls/sha256.h>
extern "C" {
#include <mbedtls/constant_time.h>
}
#include <esp_random.h>
#include "DeviceSettings.h"
#include "PairExchange.h"
#include "AppMic.h"

// Only an eight-digit comparison code is displayed on the device.
// One authenticated envelope per key, then a separate physical approval.
namespace paired {
using namespace deviceui;
static bool waiting=false;
static uint32_t since=0;
static Exchange exchange;
static bool ready=false;
static uint8_t key[16],switchKey[32],challenge[32];
inline bool mac(const uint8_t* key,size_t size,const uint8_t* data,size_t n,uint8_t* result){
  auto* md=mbedtls_md_info_from_type(MBEDTLS_MD_SHA256);
  return md && !mbedtls_md_hmac(md,key,size,data,n,result);
}
static bool challengeReady=false;
static voice::AppMic appMic;
static uint8_t micKey[32];
static bool micReady=false;
inline void clearMic(){
  appMic={};
  micReady=false;
  mbedtls_platform_zeroize(micKey,sizeof(micKey));
}
// Type 9, op 16/17/18, big-endian sequence, HMAC-SHA256. Derive a
// separate control key for this connection from the confirmed pairing.
inline bool micCommand(const uint8_t* data,size_t length){
  if(length!=37 || data[0]<16 || data[0]>18) return false;
  uint8_t tag[32];
  if(!micReady || !mac(micKey,sizeof(micKey),data,5,tag) ||
     mbedtls_ct_memcmp(tag,data+5,sizeof(tag))) return true;
  uint32_t seq=0;
  for(int i=1;i<=4;i++) seq=(seq<<8)|data[i];
  appMic.command(data[0],seq,millis());
  return true;
}
inline void hex(char* dst,const uint8_t* data,size_t n){
  for(size_t i=0;i<n;i++) snprintf(dst+i*2,3,"%02X",data[i]);
}
template<class Stream>
bool reportProfile(Stream& stream){
  auto& s=screen::controls.ui;
  char id[33]{},nonce[65]{};
  challengeReady=false;
  clearMic();
  if(s.profileKind){
    Preferences p;
    direct::Selection selected;
    uint8_t hash[32];
    if(p.begin("s3voice",true) && p.isKey("aiSelect") && selected.read(p) &&
       !mbedtls_sha256(selected.key,sizeof(selected.key),hash,0)){
      hex(id,hash,16);
      esp_fill_random(challenge,sizeof(challenge));
      hex(nonce,challenge,sizeof(challenge));
      challengeReady=s.dualProfile && selected.dual;
      uint8_t context[33]={32}; // distinct from profile switch ops 14/15
      memcpy(context+1,challenge,32);
      micReady=mac(selected.key,sizeof(selected.key),context,sizeof(context),micKey);
    }
  }
  return stream.reportProfile(s.profileKind,s.profileHost,s.dualProfile,id,nonce);
}
inline bool authorized(const uint8_t* packet){
  if(!challengeReady) return false;
  challengeReady=false;
  Preferences p;
  direct::Selection selected;
  uint8_t tag[32];
  return !memcmp(challenge,packet+1,32) && p.begin("s3voice",true) && selected.read(p) && selected.dual &&
    mac(selected.key,32,packet,33,tag) && !mbedtls_ct_memcmp(tag,packet+33,32);
}
static auto& local=screen::controls;
static direct::Credentials* profile=nullptr;
static uint8_t* envelope=nullptr;
static size_t received=0;
inline void clearKey(){
  ready=false;
  exchange.reset();
  mbedtls_platform_zeroize(key,sizeof(key));
  mbedtls_platform_zeroize(local.ui.pairing,sizeof(local.ui.pairing));
}
inline void cancel(){
  if(!waiting) return;
  waiting=false;
  local.ui.incomingKind=0;
  mbedtls_platform_zeroize(switchKey,sizeof(switchKey));
  delete profile; profile=nullptr;
  free(envelope); envelope=nullptr; received=0;
  clearKey();
  local.open(Menu::Cover);
  screen::forcePaint=true;
}
template<class Stream>
bool receive(desk::PanelReceiver& rx,Stream& stream,bool occupied){
  auto& s=local.ui;
  if(rx.pairSize==1 && rx.pairPacket[0]==3){ cancel();return stream.pairStatus(4); }
  if(rx.pairSize==65 && (rx.pairPacket[0]==14 || rx.pairPacket[0]==15)){
    bool valid=authorized(rx.pairPacket);
    if(valid && !s.profileDirty && !occupied && !waiting && !stream.active() && !screen::assistant.active() &&
       !screen::voicePrompt && !screen::interrupted && s.menu==Menu::Cover && !styleTouch::gesture.touching() &&
       s.profileKind!=rx.pairPacket[0]-13) direct::switchProfile(s);
    s.profileDirty=true; // A fresh snapshot also acknowledges rejected or busy requests.
    return true;
  }
  if(occupied || stream.active() || screen::assistant.active() || screen::voicePrompt || screen::interrupted || !styleTouch::enabled || !screen::panel.available() ||
     styleTouch::gesture.touching()) return stream.pairStatus(6);
  if(rx.pairSize==1 && rx.pairPacket[0]==6 && !waiting && s.menu==Menu::Cover){
    clearKey();
    uint8_t commit[33]={12};
    if(!exchange.begin(commit+1)) return stream.pairStatus(5);
    waiting=true;
    since=millis();
    local.open(Menu::Pair);
    local.timer.activity(since);
    screen::page=desk::Page::Settings;
    screen::forcePaint=true;
    return stream.pairReply(commit,33);
  }
  if(rx.pairSize==65 && rx.pairPacket[0]==7 && waiting && s.menu==Menu::Pair){
    uint8_t reveal[65];
    if(ready || millis()-since>=10000 || !exchange.finish(rx.pairPacket+1,reveal,key,s.pairing)){
      cancel();
      return stream.pairStatus(5);
    }
    ready=true;
    since=millis();
    screen::forcePaint=true;
    return stream.pairReply(reveal,65);
  }
  return stream.pairStatus(6);
}

// Type 9 op 13. One GCM envelope, split only to fit the existing TCP frames.
// No part of it is applied before authentication and the physical confirmation.
template<class Stream>
bool profilePacket(const uint8_t* data,size_t len,Stream& stream){
  if(!waiting || !ready || local.ui.menu!=Menu::Pair) return stream.pairStatus(6);
  constexpr size_t limit=direct::profileLimit+29;
  auto fail=[&](){cancel();return stream.pairStatus(5);};
  if(len<=2 || data[1]>1 || millis()-since>=180000 || len-2>limit-received) return fail();
  if(!envelope) envelope=static_cast<uint8_t*>(ps_malloc(limit));
  if(!envelope) return fail();
  memcpy(envelope+received,data+2,len-2);
  received+=len-2;
  if(!data[1]) return true;
  if(received<=29 || envelope[0]!=13) return fail();
  profile=new(std::nothrow) direct::Credentials;
  if(!profile) return fail();
  profile->size=received-29;
  mbedtls_gcm_context ctx;
  mbedtls_gcm_init(&ctx);
  bool ok=!mbedtls_gcm_setkey(&ctx,MBEDTLS_CIPHER_ID_AES,key,128) &&
    !mbedtls_gcm_auth_decrypt(&ctx,profile->size,envelope+1,12,envelope,1,envelope+13,16,envelope+29,profile->bytes);
  mbedtls_gcm_free(&ctx);
  constexpr char label[]="DeskHub.Switch.v1";
  ok=ok && mac(key,sizeof(key),reinterpret_cast<const uint8_t*>(label),sizeof(label)-1,switchKey);
  clearKey();
  if(!ok || !profile->view.parse(profile->bytes,profile->size)) return fail();
  local.ui.incomingKind=profile->view.isHub()?1:2;
  local.open(Menu::Confirm);
  since=millis();
  screen::forcePaint=true;
  return stream.pairStatus(9);
}

template<class Stream>
bool poll(Stream& stream){
  auto action=screen::pendingAction;
  auto menu=local.ui.menu;
  if(action==Action::Reject || (menu!=Menu::Pair && menu!=Menu::Confirm) ||
     millis()-since>=(menu==Menu::Pair?(ready?180000u:10000u):60000u)){
    screen::pendingAction=Action::None;
    cancel();
    return stream.pairStatus(4);
  }
  if(action==Action::Approve && menu==Menu::Confirm){
    screen::pendingAction=Action::None;
    if(millis()-since<600) return true;
    bool ok=profile && profile->save(local.ui,switchKey);
    if(!ok) direct::initialize(local.ui);
    if(ok) direct::applyProfileState(local.ui,&profile->view);
    cancel();
    local.ui.error=!ok;
    local.ui.saved=ok;
    return stream.pairStatus(ok?10:11);
  }
  return true;
}
}
