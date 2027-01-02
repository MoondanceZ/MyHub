#pragma once
#include <stdint.h>
#include <string.h>
#include <stdio.h>

namespace direct {
constexpr size_t profileLimit=8192;
constexpr char defaultMimoBase[]="https://api.xiaomimimo.com/v1";

enum class ProfileKind : uint8_t { Custom = 0, Hub = 1 };

inline bool validHttpsUrl(const char* url){
  return url && !strncmp(url,"https://",8) && url[8] && url[8]!='/' && !strpbrk(url,"?#@\\");
}

inline void extractHost(const char* url,char* dst,size_t cap){
  if(!dst || !cap) return;
  dst[0]=0;
  if(!url || strncmp(url,"https://",8)) return;
  const char* p=url+8;
  size_t n=0;
  while(p[n] && p[n]!='/' && p[n]!='?' && p[n]!='#' && n+1<cap){
    if(uint8_t(p[n])<=32 || uint8_t(p[n])>=127 || p[n]=='"' || p[n]=='\\') break;
    dst[n]=p[n];
    ++n;
  }
  dst[n]=0;
}

inline bool joinRoute(char* dst,size_t cap,const char* base,const char* route){
  if(!dst || !cap || !base || !route) return false;
  size_t blen=strlen(base);
  while(blen && base[blen-1]=='/') --blen;
  while(*route=='/') ++route;
  int n=snprintf(dst,cap,"%.*s/%s",int(blen),base,route);
  return n>0 && size_t(n)<cap;
}

struct Profile {
  ProfileKind kind=ProfileKind::Custom;
  // Chat (or Hub site URL/token when kind==Hub)
  const char *chatMode="chat_completions";
  const char *endpoint=nullptr,*token=nullptr,*model=nullptr;
  // Independent ASR
  const char *asrProto="mimo",*asrUrl=defaultMimoBase,*asrKey=nullptr,*asrModel="mimo-v2.5-asr";
  // Independent TTS
  const char *ttsProto="mimo",*ttsUrl=defaultMimoBase,*ttsKey=nullptr,*ttsModel="mimo-v2.5-tts";
  // Legacy alias & shared fields
  const char *mimo=nullptr,*voice=nullptr,*role=nullptr;

  bool isHub() const { return kind==ProfileKind::Hub; }
  bool useResponses() const { return chatMode && !strcmp(chatMode,"responses"); }
  bool isOpenAiAsr() const { return asrProto && !strcmp(asrProto,"openai_whisper"); }
  bool isOpenAiTts() const { return ttsProto && !strcmp(ttsProto,"openai_speech"); }

  static bool readFields(const uint8_t* bytes,size_t size,const char** out,const size_t* limits,const bool* noSpace,unsigned count){
    for(unsigned i=0;i<count;i++){
      auto* end=static_cast<const uint8_t*>(memchr(bytes,0,size));
      if(!end || end==bytes || size_t(end-bytes)>limits[i]) return false;
      if(noSpace[i]){
        for(auto* p=bytes;p<end;p++) if(*p<=32 || *p>=127) return false;
      }else if(limits[i]<profileLimit){
        for(auto* p=bytes;p<end;p++) if(*p<32 || *p==127) return false;
      }
      out[i]=reinterpret_cast<const char*>(bytes);
      size-=end+1-bytes;
      bytes=end+1;
    }
    return size==0;
  }

  bool parse(const uint8_t* bytes,size_t size){
    *this={};
    if(!bytes || size<4 || size>profileLimit) return false;

    // v2 envelope: [0x02][kind: 1=Hub, 2=Custom3Stage][NUL-separated UTF-8 fields...]
    if(bytes[0]==2){
      uint8_t k=bytes[1];
      const uint8_t* body=bytes+2;
      size_t rem=size-2;
      if(k==1){
        const char* vals[2]={};
        constexpr size_t lim[2]={512,1024};
        constexpr bool ns[2]={true,true};
        if(!readFields(body,rem,vals,lim,ns,2) || !validHttpsUrl(vals[0])) return false;
        kind=ProfileKind::Hub;
        endpoint=vals[0];
        token=vals[1];
        return true;
      }
      if(k==2){
        const char* vals[14]={};
        constexpr size_t lim[14]={32,512,1024,512, 32,512,1024,256, 32,512,1024,256, 64,profileLimit};
        constexpr bool ns[14]={true,true,true,false, true,true,true,false, true,true,true,false, false,false};
        if(!readFields(body,rem,vals,lim,ns,14)) return false;
        if(!validHttpsUrl(vals[1]) || !validHttpsUrl(vals[5]) || !validHttpsUrl(vals[9])) return false;
        if(strcmp(vals[0],"chat_completions") && strcmp(vals[0],"responses")) return false;
        if(strcmp(vals[4],"mimo") && strcmp(vals[4],"openai_whisper")) return false;
        if(strcmp(vals[8],"mimo") && strcmp(vals[8],"openai_speech")) return false;
        kind=ProfileKind::Custom;
        chatMode=vals[0]; endpoint=vals[1]; token=vals[2]; model=vals[3];
        asrProto=vals[4]; asrUrl=vals[5]; asrKey=vals[6]; asrModel=vals[7];
        ttsProto=vals[8]; ttsUrl=vals[9]; ttsKey=vals[10]; ttsModel=vals[11];
        voice=vals[12]; role=vals[13];
        mimo=ttsKey;
        return true;
      }
      return false;
    }

    // Legacy v1 format: 6 NUL-separated fields
    const char* vals[6]={};
    constexpr size_t limits[6]={512,1024,512,1024,32,profileLimit};
    constexpr bool noSpace[6]={true,true,false,true,false,false};
    if(!readFields(bytes,size,vals,limits,noSpace,6) || !validHttpsUrl(vals[0])) return false;
    kind=ProfileKind::Custom;
    endpoint=vals[0]; token=vals[1]; model=vals[2]; mimo=vals[3]; voice=vals[4]; role=vals[5];
    asrKey=mimo; ttsKey=mimo;
    return true;
  }
};

inline void header(uint8_t* dst,uint32_t bytes){
  static constexpr uint8_t wav[]={
    'R','I','F','F',0,0,0,0,'W','A','V','E','f','m','t',' ',16,0,0,0,
    1,0,1,0,128,62,0,0,0,125,0,0,2,0,16,0,'d','a','t','a',0,0,0,0};
  memcpy(dst,wav,44);
  for(unsigned i=0;i<4;i++){
    dst[4+i]=uint8_t((bytes+36)>>(i*8));
    dst[40+i]=uint8_t(bytes>>(i*8));
  }
}

// MiMo/OpenAI PCM16, 24 kHz mono -> codec PCM16, 16 kHz mono.
inline size_t resample(int16_t* samples,size_t count){
  size_t out=0;
  for(size_t i=0;i+2<count;i+=3){
    int a=samples[i],b=samples[i+1],c=samples[i+2];
    samples[out++]=int16_t((a*2+b)/3);
    samples[out++]=int16_t((b+c*2)/3);
  }
  return out*2;
}
}
