#pragma once
#include <cJSON.h>
#include "DirectProfile.h"
#include "SpeechBuffer.h"

namespace direct {
constexpr char mimoUrl[]="https://api.xiaomimimo.com/v1/chat/completions";
constexpr char asrPrefix[]=R"({"model":"mimo-v2.5-asr","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"data:audio/wav;base64,)";
constexpr char asrSuffix[]=R"("}}]}],"asr_options":{"language":"auto"},"stream":false})";

struct Json {
  cJSON* root;
  explicit Json(const char* body=nullptr):root(body?cJSON_ParseWithOpts(body,nullptr,true):cJSON_CreateObject()){}
  ~Json(){cJSON_Delete(root);}
  static cJSON* get(cJSON* obj,const char* key){return cJSON_GetObjectItemCaseSensitive(obj,key);}
  cJSON* choice(){
    if(!root || get(root,"error")) return nullptr;
    auto* arr=get(root,"choices");
    return (arr && cJSON_GetArraySize(arr)>0)?cJSON_GetArrayItem(arr,0):nullptr;
  }
  static bool copyClean(const char* value,char* out,size_t capacity){
    if(!value) return false;
    while(*value && uint8_t(*value)<=32) ++value;
    auto n=strlen(value);
    while(n && uint8_t(value[n-1])<=32) --n;
    if(!n || n>=capacity) return false;
    for(size_t i=0;i<n;i++) out[i]=uint8_t(value[i])<32?' ':value[i];
    out[n]=0;
    return true;
  }
  bool text(char* out,size_t capacity){
    auto* value=cJSON_GetStringValue(get(get(choice(),"message"),"content"));
    if(!value && root && !get(root,"error")) value=cJSON_GetStringValue(get(root,"text"));
    return copyClean(value,out,capacity);
  }
  static bool message(cJSON* messages,const char* role,const char* text){
    auto item=cJSON_CreateObject();
    if(!item || !cJSON_AddItemToArray(messages,item)){cJSON_Delete(item);return false;}
    return cJSON_AddStringToObject(item,"role",role) && cJSON_AddStringToObject(item,"content",text);
  }
};

inline bool mimoChat(const Profile& p){
  if(p.useResponses()) return false;
  auto starts=[](const char* s,const char* prefix){
    if(!s) return false;
    for(;*prefix;++prefix,++s){
      char c=*s;
      if(c>='A' && c<='Z') c+=32;
      if(c!=*prefix) return false;
    }
    return true;
  };
  auto* name=p.model?strrchr(p.model,'/'):nullptr;
  return starts(name?name+1:p.model,"mimo-") || starts(p.endpoint,"https://api.xiaomimimo.com/");
}

// Start at a natural pause. Keep decimals and short greetings together.
inline size_t firstPhrase(const char* s){
  unsigned chars=0;
  for(size_t i=0;s[i];){
    size_t start=i++;
    while((uint8_t(s[i])&0xc0)==0x80) ++i;
    if(++chars>80) return 0;
    if(chars<6) continue;
    if(strchr("!?\n;",s[start]) || (s[start]==',' && s[i]==' ') ||
       !strncmp(s+start,"。",3) || !strncmp(s+start,"！",3) || !strncmp(s+start,"？",3) ||
       !strncmp(s+start,"，",3) || !strncmp(s+start,"；",3) ||
       (s[start]=='.' && s[i]==' ')) return i;
  }
  return 0;
}

inline size_t segment(const char* s){
  size_t i=0,pause=0;
  for(unsigned chars=0;s[i] && chars<80;++chars){
    size_t start=i++;
    while((uint8_t(s[i])&0xc0)==0x80) ++i;
    if(chars>=39 && (strchr(" !?\n;",s[start]) || !strncmp(s+start,"。",3) ||
       !strncmp(s+start,"，",3) || !strncmp(s+start,"？",3) ||
       !strncmp(s+start,"！",3) || !strncmp(s+start,"；",3))) pause=i;
  }
  return s[i] && pause?pause:i;
}

// Convert complete triples in place. Keep up to two input samples for the next packet.
inline size_t convertPacket(uint8_t* pcm,size_t bytes,size_t& carry){
  bytes+=carry;
  size_t written=resample(reinterpret_cast<int16_t*>(pcm),bytes/2);
  carry=bytes%6;
  memmove(pcm+written,pcm+bytes-carry,carry);
  return written;
}

struct Turn {char question[3073],answer[12289];};
struct History {
  Turn turns[11]; // Ten completed pairs and one pending question.
  unsigned total=0;
  Turn& pending(){return turns[total%11];}
  bool request(const Profile& p,char* dest,int capacity,bool tts,const char* phrase=nullptr){
    Json json;
    if(!json.root) return false;
    if(tts){
      const char* text=phrase?phrase:pending().answer;
      if(p.isOpenAiTts()){
        if(!cJSON_AddStringToObject(json.root,"model",p.ttsModel) ||
           !cJSON_AddStringToObject(json.root,"input",text) ||
           !cJSON_AddStringToObject(json.root,"voice",p.voice) ||
           !cJSON_AddStringToObject(json.root,"response_format","pcm")) return false;
        return cJSON_PrintPreallocated(json.root,dest,capacity,false);
      }
      if(!cJSON_AddStringToObject(json.root,"model",p.ttsModel) ||
         !cJSON_AddBoolToObject(json.root,"stream",true)) return false;
      auto* messages=cJSON_AddArrayToObject(json.root,"messages");
      auto* audio=cJSON_AddObjectToObject(json.root,"audio");
      if(!messages || !audio || !cJSON_AddStringToObject(audio,"voice",p.voice) ||
         !cJSON_AddStringToObject(audio,"format","pcm16") ||
         !Json::message(messages,"assistant",text)) return false;
      return cJSON_PrintPreallocated(json.root,dest,capacity,false);
    }

    if(p.useResponses()){
      if(!cJSON_AddStringToObject(json.root,"model",p.model) ||
         !cJSON_AddBoolToObject(json.root,"stream",true) ||
         !cJSON_AddStringToObject(json.root,"instructions",p.role)) return false;
      auto* input=cJSON_AddArrayToObject(json.root,"input");
      if(!input) return false;
      for(unsigned i=total>10?total-10:0;i<total;i++){
        auto& t=turns[i%11];
        if(!Json::message(input,"user",t.question) || !Json::message(input,"assistant",t.answer)) return false;
      }
      if(!Json::message(input,"user",pending().question)) return false;
      return cJSON_PrintPreallocated(json.root,dest,capacity,false);
    }

    if(!cJSON_AddStringToObject(json.root,"model",p.model) ||
       !cJSON_AddBoolToObject(json.root,"stream",true)) return false;
    if(mimoChat(p)){
      auto thinking=cJSON_AddObjectToObject(json.root,"thinking");
      if(!thinking || !cJSON_AddStringToObject(thinking,"type","disabled")) return false;
    }
    auto* messages=cJSON_AddArrayToObject(json.root,"messages");
    if(!messages || !Json::message(messages,"system",p.role)) return false;
    for(unsigned i=total>10?total-10:0;i<total;i++){
      auto& t=turns[i%11];
      if(!Json::message(messages,"user",t.question) || !Json::message(messages,"assistant",t.answer)) return false;
    }
    if(!Json::message(messages,"user",pending().question)) return false;
    return cJSON_PrintPreallocated(json.root,dest,capacity,false);
  }
};

struct Events {
  bool finished=false,textMode=false,responsesMode=false;
  size_t used=0;
  template<class Decode> bool line(char* s,Decode decode){
    if(!strncmp(s,"data:",5)) s+=5;
    else if(!textMode || *s!='{') return true;
    while(*s==' ') ++s;
    if(!*s) return true;
    if(!strcmp(s,"[DONE]")){finished=true;return true;}
    Json chunk(s);
    if(!chunk.root || Json::get(chunk.root,"error")) return false;
    if(responsesMode){
      auto* evType=cJSON_GetStringValue(Json::get(chunk.root,"type"));
      if(!evType) return true;
      if(!strcmp(evType,"response.completed")){finished=true;return true;}
      if(!strcmp(evType,"error")) return false;
      if(!strcmp(evType,"response.output_text.delta")){
        auto* delta=cJSON_GetStringValue(Json::get(chunk.root,"delta"));
        return !delta || !*delta || decode(delta);
      }
      return true;
    }
    auto item=chunk.choice();
    if(!item) return true; // Ignore trailing usage-only chunks with empty choices[]
    auto reason=cJSON_GetStringValue(Json::get(item,"finish_reason"));
    if(reason && !strcmp(reason,"stop")) finished=true;
    if(textMode){
      auto part=Json::get(item,"delta");
      if(!part){part=Json::get(item,"message");if(part) finished=true;}
      auto content=cJSON_GetStringValue(Json::get(part,"content"));
      return !content || !*content || decode(content);
    }
    auto audio=Json::get(Json::get(item,"delta"),"audio");
    auto data=cJSON_GetStringValue(Json::get(audio,"data"));
    return !data || !*data || decode(data);
  }
  template<class Decode> bool feed(char* buffer,size_t capacity,const char* bytes,size_t count,Decode decode){
    for(size_t i=0;i<count;i++){
      if(bytes[i]=='\r') continue;
      if(bytes[i]=='\n'){
        buffer[used]=0;
        if(!line(buffer,decode)) return false;
        used=0;
      }else{
        if(used+1>=capacity || !bytes[i]) return false;
        buffer[used++]=bytes[i];
      }
    }
    return true;
  }
};

// Streaming binary frame parser for CloudHub POST /api/device/voice-turn:
// [1B type][4B big-endian length][payload]
// Types: 1=Status, 2=ASR, 3=AnswerText, 4=PCM16kAudio, 5=ControlJson, 6=Error, 7=Done
struct HubStream {
  uint8_t hdr[5]={};
  size_t hdrHave=0,bodyLeft=0,bodyHave=0;
  uint8_t type=0;
  bool done=false,failed=false;
  void reset(){hdrHave=bodyLeft=bodyHave=0;type=0;done=failed=false;}

  template<class OnFrame,class OnAudio>
  bool feed(const uint8_t* data,size_t len,char* textBuf,size_t textCap,OnFrame onFrame,OnAudio onAudio){
    size_t i=0;
    while(i<len){
      if(hdrHave<5){
        size_t take=5-hdrHave;
        if(take>len-i) take=len-i;
        memcpy(hdr+hdrHave,data+i,take);
        hdrHave+=take; i+=take;
        if(hdrHave==5){
          type=hdr[0];
          bodyLeft=(size_t(hdr[1])<<24)|(size_t(hdr[2])<<16)|(size_t(hdr[3])<<8)|size_t(hdr[4]);
          bodyHave=0;
          if(type!=4 && bodyLeft>=textCap) return false;
          if(bodyLeft==0){
            if(type==7) done=true;
            else if(!onFrame(type,"",0)) return false;
            hdrHave=0;
          }
        }
      }else{
        size_t take=bodyLeft<(len-i)?bodyLeft:(len-i);
        if(type==4){
          if(!onAudio(data+i,take)) return false;
        }else{
          memcpy(textBuf+bodyHave,data+i,take);
          bodyHave+=take;
        }
        i+=take;
        bodyLeft-=take;
        if(bodyLeft==0){
          if(type!=4){
            textBuf[bodyHave]=0;
            if(type==6){failed=true;return false;}
            if(type==7) done=true;
            else if(!onFrame(type,textBuf,bodyHave)) return false;
          }
          hdrHave=0;
        }
      }
    }
    return true;
  }
};
}
