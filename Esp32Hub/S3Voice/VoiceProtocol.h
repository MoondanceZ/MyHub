#pragma once
#include <stdint.h>
#include <stddef.h>
#include <string.h>
#ifndef __wasm__
#include <stdio.h>
#endif

namespace voice {
constexpr unsigned rate = 16000;
constexpr size_t samplesPerFrame = rate / 25;  // 40 ms, mono

// Accept only the exact length-prefixed greeting emitted by AudioReceiverServer.
// Do not start a microphone session on a random service at an old DHCP address.
class Greeting {
 public:
  bool feed(uint8_t b) {
    if (failed || pos >= sizeof(expected)-1 || expected[pos] != b) {
      failed = true;
      return false;
    }
    ++pos;
    return true;
  }
  bool accepted() const { return !failed && pos == sizeof(expected)-1; }
 private:
  static constexpr uint8_t expected[] = "\x01\x00\x00\x00\x1b{\"type\":\"session-accepted\"}";
  size_t pos = 0;
  bool failed = false;
};

// On every new connection require an observed, stable release before arming.
class Key {
 public:
  enum Edge { None, Press, Release };
  Edge poll(bool down, uint32_t now, uint32_t releaseMs=18) {
    if (!sampled || down != raw) {
      sampled = true;
      raw = down;
      since = now;
    }
    if (now - since < (!down && held ? releaseMs : 18u)) return None;
    if (!down) armed = true;
    if (!armed || down == held) return None;
    held = down;
    return down ? Press : Release;
  }
  bool ready() const { return armed; }
 private:
  uint32_t since = 0;
  bool sampled = false, raw = false, armed = false, held = false;
};

// A failed TCP frame can already have cleared Stream::active(). Remember the
// dictation state separately, never restart it after reconnecting.
struct Dictation {
  static constexpr uint32_t releaseMs=55;
  bool recording=false, byTouch=false;
  uint32_t failedAt=0, lastDown=0;
  // A touch toggles capture. A physical press during hands-free capture
  // stops it, and its release cannot start a second stream.
  Key::Edge input(Key::Edge edge,bool tap){
    if(!recording){
      if(edge!=Key::Press && !tap) return Key::None;
      recording=true;
      byTouch=edge!=Key::Press;
      return Key::Press;
    }
    bool finish=byTouch?(tap || edge==Key::Press):edge==Key::Release;
    return finish?Key::Release:Key::None;
  }
  void stopped(){ recording=byTouch=false; }
  bool interrupt(uint32_t now){
    if(!recording) return false;
    stopped();
    failedAt=lastDown=now;
    return true;
  }
  bool cleared(bool down,uint32_t now){
    if(down) lastDown=now;
    return now-failedAt>=1300 && now-lastDown>=releaseMs;
  }
};

// Sink::writeSome returns a positive count, or zero on failure/timeout.
// A failed frame poisons the TCP stream: callers must close it, never resume.
template<class Sink> class Stream {
 public:
  explicit Stream(Sink& sink) : out(sink) {}
  // Older hosts ignore v2. New hosts keep only the first subscription.
  bool subscribe() {
    return !live && control("{\"type\":\"deskhub-ai-v2\"}") &&
           control("{\"type\":\"deskhub-ai-v1\"}");
  }
  // Opt in only on standalone hardware. Older DeskHub versions ignore
  // this request and handle the subsequent AI-only subscription.
  bool subscribeMonitor() {
    return !live && control("{\"type\":\"deskhub-monitor-v5\"}") &&
           control("{\"type\":\"deskhub-monitor-v4\"}") &&
           control("{\"type\":\"deskhub-monitor-v3\"}") &&
           control("{\"type\":\"deskhub-monitor-v2\"}") &&
           control("{\"type\":\"deskhub-monitor-v1\"}") && subscribe();
  }
  bool active() const { return live; }
#ifndef __wasm__
  bool reportProfile(uint8_t kind,const char* host,bool dual,const char* id,const char* nonce){
    if(live) return false;
    const char* mode=kind==1?"hub":kind==2?"custom":"none";
    char clean[48]{};
    if(host){
      size_t n=0;
      for(;host[n] && n+1<sizeof(clean);++n){
        char c=host[n];
        if(uint8_t(c)<=32 || uint8_t(c)>=127 || c=='"' || c=='\\') break;
        clean[n]=c;
      }
      clean[n]=0;
    }
    char json[320];
    snprintf(json,sizeof(json),"{\"type\":\"deskhub-profile-v1\",\"mode\":\"%s\",\"host\":\"%s\","
      "\"micV1\":true,\"switchV1\":true,\"dual\":%s,\"keyId\":\"%.32s\",\"nonce\":\"%.64s\"}",
      mode,clean,dual?"true":"false",id,nonce);
    return control(json);
  }
  bool themeStatus(uint8_t value){
    if(live || value>3) return false;
    char json[72];
    snprintf(json,sizeof(json),"{\"type\":\"deskhub-theme-v1\",\"theme\":%u,\"writable\":true}",unsigned(value));
    return control(json);
  }
  bool weatherCapability(){
    if(live) return false;
    return control("{\"type\":\"deskhub-weather-v1\",\"citySync\":true}");
  }
  bool batteryStatus(uint8_t value){
    uint8_t buffer[7]={0,0,0,0,0,1,value};
    return sendFrame(11,2,buffer);
  }
  bool pairReply(const uint8_t* payload,size_t length){
    if(length!=33 && length!=65) return false;
    uint8_t buffer[70];
    memcpy(buffer+5,payload,length);
    return sendFrame(8,length,buffer);
  }
  bool pairStatus(uint8_t value){
    uint8_t buffer[6];
    buffer[5]=value;
    return sendFrame(8,1,buffer);
  }
  bool settings(const uint8_t* report,size_t length) {
    // A busy reply must not overwrite an unfinished audio block.
    uint8_t buffer[32];
    if(length>sizeof(buffer)-5) return false;
    memcpy(buffer+5,report,length);
    return sendFrame(7,length,buffer);
  }
  bool requestTitle(uint16_t id) {
    if(live || !id || id>9999) return false;
    char json[52];
    snprintf(json,sizeof(json),"{\"type\":\"deskhub-title-v1\",\"id\":%u}",unsigned(id));
    return control(json);
  }
#endif
  void abort() {
    live = false;
    used = 0;
    memset(packet, 0, sizeof(packet));
  }
#ifndef __wasm__
  bool startAppMic(uint32_t id){
    if(live || !id) return false;
    char json[80];
    snprintf(json,sizeof(json),"{\"type\":\"deskhub-mic-start\",\"id\":%lu}",(unsigned long)id);
    used=0;
    live=control(json);
    return live;
  }
#endif
  bool start() {
    if (live) return false;
    used = 0;
    live = control("{\"type\":\"asr-start\"}");
    return live;
  }
  bool audio(const int16_t* stereo, size_t frames, uint32_t& peak, bool lowLatency=false) {
    return encode<true>(stereo,frames,peak) && (!lowLatency || flush());
  }
  bool mono(const int16_t* mic, size_t frames, uint32_t& peak) {
    return encode<false>(mic,frames,peak);
  }
 private:
  template<bool mixStereo>
  bool encode(const int16_t* pcm, size_t frames, uint32_t& peak) {
    if (!live) return false;
    for (size_t i = 0; i < frames; ++i) {
      const int sample = mixStereo ? (int(pcm[2*i]) + int(pcm[2*i+1])) / 2 : pcm[i];
      const uint32_t amplitude = sample < 0 ? -sample : sample;
      if (amplitude > peak) peak = amplitude;
      packet[5 + used++] = uint8_t(sample);
      packet[5 + used++] = uint8_t(uint16_t(sample) >> 8);
      if (used == samplesPerFrame * 2 && !flush()) return false;
    }
    return true;
  }
 public:
  bool stop() {
    if (!live) return false;
    bool ok = flush() && control("{\"type\":\"asr-stop\"}");
    abort();
    return ok;
  }
 private:
  Sink& out;
  uint8_t packet[5 + samplesPerFrame * 2]{};
  size_t used = 0;
  bool live = false;
  bool control(const char* json) {
    size_t n = strlen(json);
    memcpy(packet + 5, json, n);
    return sendFrame(1, n);
  }
  bool flush() {
    if (!used) return true;
    bool ok = sendFrame(2, used);
    used = 0;
    return ok;
  }
  bool sendFrame(uint8_t type, size_t n) {return sendFrame(type,n,packet);}
  bool sendFrame(uint8_t type, size_t n,uint8_t* buffer) {
    buffer[0] = type;
    for (int i = 0; i < 4; ++i) buffer[4-i] = uint8_t(n >> (8*i));
    for (size_t sent = 0; sent < n+5; ) {
      size_t count = out.writeSome(buffer+sent, n+5-sent);
      if (!count || count > n+5-sent) {
        abort();
        return false;
      }
      sent += count;
    }
    return true;
  }
};
}
