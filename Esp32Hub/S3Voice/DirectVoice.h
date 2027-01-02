#pragma once
#include "DirectApi.h"
#include "DirectStore.h"
#include <WiFi.h>
#include <esp_http_client.h>
#include <esp_crt_bundle.h>
#include <mbedtls/base64.h>
#include <atomic>
#include <new>
#include <mutex>
#include <lwip/sockets.h>

namespace direct {
enum class Phase { Listen, Recognize, Think, Synthesize, Play, AsrError, ChatError, TtsError, ResourceError };

// Main owns I2S. HTTPS workers publish immutable prefixes of text and PCM.
struct Session {
  Credentials credentials;
  History history;
  alignas(4) uint8_t audio[speech::capacity]; // Also holds the shorter microphone recording.
  alignas(4) uint8_t packet[495006]; // One decoded SSE line or raw PCM chunk plus resampler tail.
  char scratch[660000],chatLine[65537],speechLine[660000],ttsBody[81920],gateway[560];
  size_t used=0,split=0,carry=0;
  unsigned turn=0;
  uint32_t started=0,lastPaint=0;
  size_t painted=0;
  bool muted=false,playing=false,firstOk=false;
  std::atomic<size_t> available{0},played{0},answerReady{0};
  std::atomic<int> pendingVolume{-1},pendingBrightness{-1};
  Phase afterPlay=Phase::Listen;
  std::atomic<bool> speakingFirst{false};
  std::mutex socketGuard;
  int sockets[2]={-1,-1};
  HubStream hubStream;

  void cancel(){
    cancelled=true;
    std::lock_guard<std::mutex> lock(socketGuard);
    for(int fd:sockets) if(fd>=0) shutdown(fd,SHUT_RDWR);
  }
  std::atomic<Phase> phase{Phase::Listen};
  std::atomic<bool> cancelled{false},busy{false};
  bool start(){used=0;return true;}
  bool mono(const int16_t* block,size_t n,uint32_t&){
    if(used+2*n>480000) return false;
    memcpy(audio+44+used,block,n*2);
    used+=n*2;
    return true;
  }
  bool stop(){
    header(audio,used);
    return used!=0;
  }

  void mark(const char* stage){
    Serial.printf("AI %s +%lu ms\n",stage,(unsigned long)(millis()-started));
  }

  bool pushPcm16k(const uint8_t* pcm,size_t n){
    if(!n) return true;
    size_t at=available.load();
    while(!speech::append(audio,at,played.load(),pcm,n)){
      if(cancelled) return false;
      delay(10);
    }
    if(!at && n) mark("pcm");
    available=at+n;
    return true;
  }

  bool pushRaw24k(const uint8_t* raw,size_t len){
    size_t pos=0;
    while(pos<len){
      size_t space=sizeof(packet)-carry;
      size_t take=len-pos<space?len-pos:space;
      memcpy(packet+carry,raw+pos,take);
      pos+=take;
      size_t n=convertPacket(packet,take,carry);
      if(n && !pushPcm16k(packet,n)) return false;
      if(carry) memmove(packet,packet+n,carry);
    }
    return true;
  }

  bool decodeBase6424k(const char* b64){
    size_t bytes=0;
    if(mbedtls_base64_decode(packet+carry,sizeof(packet)-carry,&bytes,
        reinterpret_cast<const uint8_t*>(b64),strlen(b64)) || !bytes || bytes%2) return false;
    size_t n=convertPacket(packet,bytes,carry);
    if(n && !pushPcm16k(packet,n)) return false;
    if(carry) memmove(packet,packet+n,carry);
    return true;
  }

  void handleControlJson(const char* jsonText){
    Json j(jsonText);
    if(!j.root) return;
    auto* action=cJSON_GetStringValue(Json::get(j.root,"action"));
    auto* val=cJSON_GetStringValue(Json::get(j.root,"value"));
    if(!action || !val) return;
    int num=atoi(val);
    if(!strcmp(action,"set_volume")){
      if(num<0) num=0; if(num>100) num=100;
      pendingVolume=num;
    }else if(!strcmp(action,"set_brightness")){
      if(num<10) num=10; if(num>100) num=100;
      pendingBrightness=num;
    }
  }

  enum class Kind { Asr, Chat, Speech, Hub };
  struct Request {
    Session* owner;
    Kind kind;
    esp_http_client_handle_t client=nullptr;
    Events events;
    size_t total=0;
    bool valid=true;
    int slot() const {return kind==Kind::Chat?1:0;}
    void socket(int fd){
      std::lock_guard<std::mutex> lock(owner->socketGuard);
      owner->sockets[slot()]=fd;
    }
    static esp_err_t onEvent(esp_http_client_event_t* ev){
      auto& r=*static_cast<Request*>(ev->user_data);
      if(ev->event_id==HTTP_EVENT_ON_CONNECTED) r.socket(esp_http_client_get_socket(ev->client));
      if(ev->event_id==HTTP_EVENT_DISCONNECTED) r.socket(-1);
      if(ev->event_id==HTTP_EVENT_ON_DATA && r.valid){
        r.valid=!r.owner->cancelled && esp_http_client_get_status_code(ev->client)==200 &&
          r.feed(static_cast<const char*>(ev->data),ev->data_len);
      }
      return ESP_OK;
    }
    bool feed(const char* bytes,size_t n){
      auto& s=*owner;
      auto& p=s.credentials.view;
      if((total+=n)>16000000) return false;
      if(kind==Kind::Hub){
        return s.hubStream.feed(reinterpret_cast<const uint8_t*>(bytes),n,s.chatLine,sizeof(s.chatLine),
          [&](uint8_t type,const char* txt,size_t len){
            auto& t=s.history.turns[s.turn];
            if(type==1){
              if(!strcmp(txt,"thinking") && s.phase.load()==Phase::Recognize) s.phase=Phase::Think;
              return true;
            }
            if(type==2){
              if(len>=sizeof(t.question)) len=sizeof(t.question)-1;
              memcpy(t.question,txt,len); t.question[len]=0;
              s.mark("asr");
              s.phase=Phase::Think;
              return true;
            }
            if(type==3){
              if(len>=sizeof(t.answer)) len=sizeof(t.answer)-1;
              if(!s.answerReady.load() && len) s.mark("text");
              memcpy(t.answer,txt,len); t.answer[len]=0;
              s.answerReady=len;
              return true;
            }
            if(type==5){ s.handleControlJson(txt); return true; }
            return true;
          },
          [&](const uint8_t* pcm,size_t len){
            return s.pushPcm16k(pcm,len);
          });
      }
      if(kind==Kind::Asr){
        if(total>=sizeof(s.chatLine)) return false;
        memcpy(s.chatLine+total-n,bytes,n);
        s.chatLine[total]=0;
        return true;
      }
      if(kind==Kind::Chat){
        return events.feed(s.chatLine,sizeof(s.chatLine),bytes,n,[&](const char* text){return s.append(text);});
      }
      if(p.isOpenAiTts()){
        return s.pushRaw24k(reinterpret_cast<const uint8_t*>(bytes),n);
      }
      return events.feed(s.speechLine,sizeof(s.speechLine),bytes,n,[&](const char* data){return s.decodeBase6424k(data);});
    }
    bool open(const char* url,const char* bearer,const char* contentType,const char* deviceId=nullptr){
      close();
      esp_http_client_config_t cfg{};
      cfg.url=url;
      cfg.method=HTTP_METHOD_POST;
      cfg.crt_bundle_attach=esp_crt_bundle_attach;
      cfg.disable_auto_redirect=true;
      cfg.timeout_ms=kind==Kind::Hub?35000:20000;
      cfg.buffer_size=4096;
      cfg.buffer_size_tx=2048;
      cfg.user_data=this;
      cfg.event_handler=onEvent;
      client=esp_http_client_init(&cfg);
      if(!client) return false;
      char auth[1040];
      snprintf(auth,sizeof(auth),"Bearer %s",bearer);
      bool ok=esp_http_client_set_header(client,"Authorization",auth)==ESP_OK &&
        esp_http_client_set_header(client,"Content-Type",contentType)==ESP_OK;
      if(ok && deviceId && *deviceId)
        ok=esp_http_client_set_header(client,"X-Device-Id",deviceId)==ESP_OK;
      mbedtls_platform_zeroize(auth,sizeof(auth));
      if(!ok){close();return false;}
      return true;
    }
    bool post(const char* body,size_t len){
      if(owner->cancelled || !client) return false;
      events={};
      events.textMode=kind==Kind::Chat;
      events.responsesMode=kind==Kind::Chat && owner->credentials.view.useResponses();
      total=0;
      valid=true;
      if(esp_http_client_set_post_field(client,body,len)!=ESP_OK ||
         esp_http_client_perform(client)!=ESP_OK || !valid || owner->cancelled ||
         esp_http_client_get_status_code(client)!=200) return false;
      if(kind==Kind::Hub) return owner->hubStream.done && !owner->hubStream.failed;
      if(kind==Kind::Asr) return total>0;
      if(kind==Kind::Speech && owner->credentials.view.isOpenAiTts()) return total>0;
      return total>0 && feed("\n",1) && (events.finished || (kind==Kind::Chat && owner->answerReady.load()>0));
    }
    void close(){
      socket(-1);
      if(client) esp_http_client_cleanup(client);
      client=nullptr;
    }
  };

  Request speech{this,Kind::Asr};

  bool speak(){
    auto& p=credentials.view;
    size_t before=available.load();
    speech.kind=Kind::Speech;
    if(before-played.load()>8*speech::second){
      speech.close();
      while(before-played.load()>8*speech::second){
        if(cancelled) return false;
        delay(20);
      }
    }
    char ttsUrl[560];
    if(!joinRoute(ttsUrl,sizeof(ttsUrl),p.ttsUrl,p.isOpenAiTts()?"audio/speech":"chat/completions")) return false;
    if(!speech.client && !speech.open(ttsUrl,p.ttsKey,"application/json")) return false;
    bool ok=speech.post(ttsBody,strlen(ttsBody)) && available>before;
    if(!ok && !cancelled)
      Serial.printf("AI TTS incomplete HTTP %d, received %u, audio %u ms\n",
        speech.client?esp_http_client_get_status_code(speech.client):0,
        unsigned(speech.total),unsigned((available.load()-before)/32));
    return ok;
  }

  static void firstWorker(void* arg){
    auto& s=*static_cast<Session*>(arg);
    s.firstOk=s.speak();
    s.speakingFirst=false;
    vTaskDelete(nullptr);
  }

  bool append(const char* text){
    auto& answer=history.pending().answer;
    size_t at=answerReady.load(),n=strlen(text);
    if(at+n>=sizeof(answer)) return false;
    if(!at){
      while(*text && uint8_t(*text)<=32) ++text;
      if(!*text) return true;
      n=strlen(text);
      mark("text");
    }
    memcpy(answer+at,text,n+1);
    if(!muted && !split && at+n<=1024 && (split=firstPhrase(answer))){
      char phrase[1025];
      memcpy(phrase,answer,split);
      phrase[split]=0;
      bool ok=history.request(credentials.view,ttsBody,sizeof(ttsBody),true,phrase);
      answerReady=at+n;
      if(ok){
        speakingFirst=true;
        if(xTaskCreatePinnedToCore(firstWorker,"direct-tts",16384,this,1,nullptr,0)==pdPASS) return true;
        speakingFirst=false;
      }
      split=0;
    }
    answerReady=at+n;
    return true;
  }

  Phase runHub(){
    auto& p=credentials.view;
    auto& t=history.pending();
    t.question[0]=0; t.answer[0]=0;
    size_t wavLen=used+44;
    if(wavLen>sizeof(scratch)) return Phase::ResourceError;
    memcpy(scratch,audio,wavLen);
    hubStream.reset();
    char url[580];
    if(!joinRoute(url,sizeof(url),p.endpoint,muted?"api/device/voice-turn?tts=0":"api/device/voice-turn?tts=1"))
      return Phase::ResourceError;
    String mac=WiFi.macAddress();
    Request hub{this,Kind::Hub};
    bool ok=hub.open(url,p.token,"audio/wav",mac.c_str()) && hub.post(scratch,wavLen);
    int code=hub.client?esp_http_client_get_status_code(hub.client):0;
    hub.close();
    if(!ok){
      Serial.printf("CloudHub turn failed HTTP %d, audio %u ms\n",code,unsigned(available.load()/32));
      return !t.question[0]?Phase::AsrError:(answerReady.load()?Phase::TtsError:Phase::ChatError);
    }
    if(!t.question[0]) return Phase::AsrError;
    if(!answerReady.load()) return Phase::ChatError;
    ++history.total;
    return Phase::Play;
  }

  Phase run(){
    auto& p=credentials.view;
    if(p.isHub()) return runHub();

    auto& t=history.pending();
    char asrUrl[560];
    if(!joinRoute(asrUrl,sizeof(asrUrl),p.asrUrl,p.isOpenAiAsr()?"audio/transcriptions":"chat/completions"))
      return Phase::ResourceError;

    speech.kind=Kind::Asr;
    bool asrOk=false;
    if(p.isOpenAiAsr()){
      static constexpr char bnd[]="----S3VoiceBoundary";
      int headLen=snprintf(scratch,sizeof(scratch),
        "--%s\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\n%s\r\n"
        "--%s\r\nContent-Disposition: form-data; name=\"file\"; filename=\"audio.wav\"\r\nContent-Type: audio/wav\r\n\r\n",
        bnd,p.asrModel,bnd);
      size_t wavLen=used+44;
      char tail[48];
      int tailLen=snprintf(tail,sizeof(tail),"\r\n--%s--\r\n",bnd);
      if(headLen<=0 || size_t(headLen)+wavLen+tailLen>=sizeof(scratch)) return Phase::ResourceError;
      memcpy(scratch+headLen,audio,wavLen);
      memcpy(scratch+headLen+wavLen,tail,tailLen);
      char ctype[64];
      snprintf(ctype,sizeof(ctype),"multipart/form-data; boundary=%s",bnd);
      asrOk=speech.open(asrUrl,p.asrKey,ctype) && speech.post(scratch,size_t(headLen)+wavLen+tailLen);
    }else{
      int preLen=snprintf(scratch,sizeof(scratch),
        R"({"model":"%s","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"data:audio/wav;base64,)",
        p.asrModel);
      size_t b64Len=0;
      if(preLen<=0 || mbedtls_base64_encode(reinterpret_cast<uint8_t*>(scratch)+preLen,
         sizeof(scratch)-preLen-sizeof(asrSuffix),&b64Len,audio,used+44)) return Phase::ResourceError;
      memcpy(scratch+preLen+b64Len,asrSuffix,sizeof(asrSuffix));
      asrOk=speech.open(asrUrl,p.asrKey,"application/json") && speech.post(scratch,size_t(preLen)+b64Len+sizeof(asrSuffix)-1);
    }
    speech.close();
    if(!asrOk || !Json(chatLine).text(t.question,sizeof(t.question))) return Phase::AsrError;
    mark("asr");

    phase=Phase::Think;
    Request chat{this,Kind::Chat};
    char chatUrl[560];
    if(!joinRoute(chatUrl,sizeof(chatUrl),p.endpoint,p.useResponses()?"responses":"chat/completions"))
      return Phase::ResourceError;
    bool ok=history.request(p,scratch,sizeof(scratch),false) &&
            chat.open(chatUrl,p.token,"application/json") &&
            chat.post(scratch,strlen(scratch));
    chat.close();
    if(ok && !answerReady.load() && Json(chatLine).text(t.answer,sizeof(t.answer))) answerReady=strlen(t.answer);
    if(ok && answerReady) phase=Phase::Synthesize;
    while(speakingFirst) delay(5);
    if(!ok || cancelled || !answerReady) return Phase::ChatError;

    const char* rest=t.answer+split;
    while(*rest && uint8_t(*rest)<=32) ++rest;
    if(!split && !*rest) return Phase::ChatError;
    ok=!split || firstOk;
    while(ok && !muted && !cancelled && *rest){
      size_t length=segment(rest);
      char phrase[80*4+1];
      if(length>=sizeof(phrase)){ok=false;break;}
      memcpy(phrase,rest,length);
      phrase[length]=0;
      ok=history.request(p,ttsBody,sizeof(ttsBody),true,phrase) && speak();
      rest+=length;
      while(*rest && uint8_t(*rest)<=32) ++rest;
    }
    ++history.total;
    return ok?Phase::Play:Phase::TtsError;
  }

  static void worker(void* arg){
    auto* session=static_cast<Session*>(arg);
    auto result=session->run();
    session->speech.close();
    if(!session->cancelled && session->available && (result==Phase::TtsError || result==Phase::ChatError)){
      session->afterPlay=result;
      result=Phase::Play;
    }
    session->phase=result;
    session->busy=false;
    vTaskDelete(nullptr);
  }

  void submit(bool mute){
    muted=mute;
    started=millis();
    playing=false;
    afterPlay=Phase::Listen;
    available=played=answerReady=0;
    painted=split=carry=0;
    turn=history.total%11;
    phase=Phase::Recognize;
    busy=true;
    if(xTaskCreatePinnedToCore(worker,"direct-ai",16384,this,1,nullptr,0)!=pdPASS){
      busy=false;
      phase=Phase::ResourceError;
    }
  }
};

static Session* current=nullptr;
inline bool active(){return current && !current->cancelled;}

inline void collect(){
  if(current && current->cancelled && !current->busy){
    current->~Session();
    memset(static_cast<void*>(current),0,sizeof(Session));
    asm volatile("" : : "r"(current) : "memory");
    free(current);
    current=nullptr;
  }
}

inline unsigned begin(){
  if(current) return 9;
  if(!WiFi.isConnected()) return 7;
  if(time(nullptr)<rongan::epochStart) return 8;
  auto* memory=ps_malloc(sizeof(Session));
  if(!memory) return 9;
  current=new(memory) Session;
  if(!current->credentials.load()){
    current->cancelled=true;
    collect();
    return 6;
  }
  return 0;
}
}
