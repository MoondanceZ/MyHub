#include <cassert>
#include <cstdio>
#include <string>
#include <vector>
#include "../S3Voice/DirectApi.h"

int main(){
  using namespace direct;
  static const uint8_t bytes[]="https://example.org/v1\0key1\0model\0key2\0冰糖\0角色";
  Profile p;
  assert(!p.parse(bytes,sizeof(bytes)-1));
  assert(!p.parse(bytes+1,sizeof(bytes)-1));
  assert(p.parse(bytes,sizeof(bytes)) && !strcmp(p.role,"角色"));
  static const uint8_t shared[]="https://api.xiaomimimo.com/v1\0same-key\0model\0same-key\0冰糖\0角色";
  Profile same;
  assert(same.parse(shared,sizeof(shared)) && !strcmp(same.token,"same-key") && !strcmp(same.token,same.mimo));
  static const uint8_t missing[]="https://example.org/v1\0key1\0model\0\0冰糖\0角色";
  assert(!Profile().parse(missing,sizeof(missing)));
  puts("PASS shared chat and speech key, distinct keys and missing speech key");
  static const uint8_t unsafe[]="http://example.org/v1\0key1\0model\0key2\0冰糖\0角色";
  assert(!Profile().parse(unsafe,sizeof(unsafe)));
  uint8_t wav[44]; header(wav,480000);
  assert(!memcmp(wav,"RIFF",4) && wav[24]==128 && wav[25]==62 && wav[40]==0 && wav[41]==83 && wav[42]==7);
  std::string asr=std::string(asrPrefix)+"AA=="+asrSuffix;
  assert(Json(asr.c_str()).root);
  int16_t data[]={-30000,-30000,-30000,30000,30000,30000,1234};
  assert(resample(data,7)==8 && data[0]==-30000 && data[1]==-30000 && data[2]==30000 && data[3]==30000);
  static History history{};
  for(unsigned i=0;i<13;i++){
    auto& turn=history.pending();
    snprintf(turn.question,sizeof(turn.question),"q%u",i);
    snprintf(turn.answer,sizeof(turn.answer),"a%u",i);
    history.total++;
  }
  auto& turn=history.pending();
  Json question(R"({"choices":[{"message":{"content":"  问\"题\n "}}]})");
  assert(question.text(turn.question,sizeof(turn.question)));
  assert(!Json(R"({"choices":[{"message":{"content":" "}}]})").text(turn.answer,sizeof(turn.answer)));
  assert(Json(R"({"choices":[{"message":{"content":"回答"}}]})").text(turn.answer,sizeof(turn.answer)));
  char body[2048];
  assert(history.request(p,body,sizeof(body),false));
  Json chat(body);
  auto messages=Json::get(chat.root,"messages");
  assert(cJSON_GetArraySize(messages)==22 && !strstr(body,"\"q2\"") && strstr(body,"\"q3\"") &&
    strstr(body,"问\\\"题") && strstr(body,"角色") && !strstr(body,"key1"));
  assert(history.request(p,body,sizeof(body),true) && strstr(body,"冰糖") && strstr(body,"回答") &&
    !strstr(body,"角色") && !strstr(body,"q3") && !strstr(body,"key2"));
  assert(history.request(same,body,sizeof(body),false) && strstr(body,"\"thinking\":{\"type\":\"disabled\"}") &&
    strstr(body,"\"stream\":true"));
  assert(history.request(p,body,sizeof(body),false) && !strstr(body,"thinking"));
  p.model="xiaomi/MiMo-v2.6-flash";
  assert(history.request(p,body,sizeof(body),false) && strstr(body,"disabled"));
  assert(history.request(p,body,sizeof(body),true,"半句") && !strstr(body,"thinking") && !strstr(body,"回答"));
  assert(firstPhrase("好的，今天是3.14号，阳光很好。")==strlen("好的，今天是3.14号，"));
  assert(!firstPhrase("好的，今天是3.14号"));
  std::string sentence;
  for(int i=0;i<56;i++) sentence+="字";
  sentence+="。";
  const size_t pause=sentence.size();
  for(int i=0;i<123;i++) sentence+="字";
  assert(segment(sentence.c_str())==pause && segment(sentence.c_str()+pause)==240);
  // Simulate a faster-than-real-time producer and a 10 ms I2S reader.
  static uint8_t ring[speech::capacity];
  uint8_t chunk[7372];
  constexpr size_t duration=135*speech::second+12;
  size_t written=0,played=0,full=0;
  while(played<duration){
    if(written<duration){
      size_t length=duration-written<sizeof(chunk)?duration-written:sizeof(chunk);
      for(size_t i=0;i<length;++i) chunk[i]=uint8_t((written+i)%251);
      if(speech::append(ring,written,played,chunk,length)) written+=length;
      else ++full;
    }
    size_t readable=speech::contiguous(played,written);
    assert(readable);
    if(readable>320) readable=320;
    for(size_t i=0;i<readable;++i) assert(ring[played%speech::capacity+i]==uint8_t((played+i)%251));
    played+=readable;
  }
  assert(full && played==written);
  puts("PASS 135 seconds, ring wrap, producer backpressure and final partial audio");
  Events words;
  words.textMode=true;
  std::string answer;
  const std::string chatStream=R"(data: {"choices":[{"delta":{"reasoning_content":"hidden"}}]}
data: {"choices":[{"delta":{"content":"你好"}}]}
data: {"choices":[{"delta":{"content":"世界"},"finish_reason":"stop"}]}
)";
  for(auto c:chatStream) assert(words.feed(body,sizeof(body),&c,1,[&](const char* v){answer+=v;return true;}));
  assert(words.finished && answer=="你好世界");
  int16_t pcm[6]={-30000,-30000};
  size_t carry=0;
  assert(convertPacket((uint8_t*)pcm,4,carry)==0 && carry==4);
  pcm[2]=-30000;pcm[3]=30000;
  assert(convertPacket((uint8_t*)pcm,4,carry)==4 && carry==2 && pcm[2]==30000);
  pcm[3]=pcm[4]=30000;
  assert(convertPacket((uint8_t*)(pcm+2),4,carry)==4 && !carry && pcm[3]==30000);
  puts("PASS disabled thinking, partial text, first phrase and fragmented resampling");
  Events events;
  int chunks=0;
  auto decode=[&](const char* s){++chunks;return !strcmp(s,"AAAA");};
  const std::string stream="data: {\"choices\":[{\"delta\":{\"audio\":{\"data\":\"AAAA\"}}}]}\r\n\ndata: [DONE]\n";
  for(auto byte:stream) assert(events.feed(body,sizeof(body),&byte,1,decode));
  assert(events.finished && chunks==1);
  assert(!events.line(const_cast<char*>("data: {\"error\":{}}"),decode));
  assert(!events.feed(body,4,"abcd",4,decode));

  // Verify v2 Hub profile parsing
  static const uint8_t hubBytes[]="\x02\x01https://203.0.113.18\0vh_token_abc123";
  Profile hubP;
  assert(hubP.parse(hubBytes,sizeof(hubBytes)) && hubP.isHub() &&
    !strcmp(hubP.endpoint,"https://203.0.113.18") && !strcmp(hubP.token,"vh_token_abc123"));

  // Verify v2 Custom 3-stage profile parsing + OpenAI Responses & Speech request building
  static const uint8_t customBytes[]=
    "\x02\x02responses\0https://api.openai.com/v1\0chat-k\0gpt-5\0"
    "openai_whisper\0https://api.openai.com/v1\0asr-k\0whisper-1\0"
    "openai_speech\0https://api.openai.com/v1\0tts-k\0tts-1\0coral\0系统角色";
  Profile customP;
  assert(customP.parse(customBytes,sizeof(customBytes)) && !customP.isHub() &&
    customP.useResponses() && customP.isOpenAiAsr() && customP.isOpenAiTts() &&
    !strcmp(customP.voice,"coral") && !strcmp(customP.role,"系统角色"));
  assert(history.request(customP,body,sizeof(body),false) && strstr(body,"\"instructions\"") && strstr(body,"\"input\""));
  assert(history.request(customP,body,sizeof(body),true,"你好") && strstr(body,"\"response_format\":\"pcm\"") && strstr(body,"\"coral\""));

  // Verify Responses API SSE parsing
  Events respEvents;
  respEvents.textMode=true; respEvents.responsesMode=true;
  std::string respText;
  const std::string respSse=
    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"你好\"}\n"
    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"桌面屏\"}\n"
    "data: {\"type\":\"response.completed\"}\n";
  for(auto c:respSse) assert(respEvents.feed(body,sizeof(body),&c,1,[&](const char* v){respText+=v;return true;}));
  assert(respEvents.finished && respText=="你好桌面屏");

  // Verify CloudHub binary stream frame parser across 1-byte fragmentation
  HubStream hs;
  std::vector<uint8_t> framed;
  auto pushFrame=[&](uint8_t t,const std::string& payload){
    framed.push_back(t);
    uint32_t l=uint32_t(payload.size());
    framed.push_back(uint8_t(l>>24)); framed.push_back(uint8_t(l>>16));
    framed.push_back(uint8_t(l>>8)); framed.push_back(uint8_t(l));
    framed.insert(framed.end(),payload.begin(),payload.end());
  };
  pushFrame(2,"现在几点");
  pushFrame(3,"下午四点");
  pushFrame(4,std::string(64,'\x55'));
  pushFrame(5,"{\"action\":\"set_volume\",\"value\":\"60\"}");
  pushFrame(7,"");
  std::string gotQ,gotA,gotCtrl;
  size_t gotAudio=0;
  char fbuf[256];
  for(auto b:framed){
    assert(hs.feed(&b,1,fbuf,sizeof(fbuf),
      [&](uint8_t t,const char* txt,size_t){
        if(t==2) gotQ=txt; else if(t==3) gotA=txt; else if(t==5) gotCtrl=txt;
        return true;
      },
      [&](const uint8_t*,size_t n){ gotAudio+=n; return true; }));
  }
  assert(hs.done && !hs.failed && gotQ=="现在几点" && gotA=="下午四点" && gotAudio==64 && gotCtrl.find("set_volume")!=std::string::npos);
  char hostBuf[40];
  extractHost("https://203.0.113.18:8095/api/device/voice-turn",hostBuf,sizeof(hostBuf));
  assert(!strcmp(hostBuf,"203.0.113.18:8095"));
  extractHost("https://api.example.com/v1",hostBuf,sizeof(hostBuf));
  assert(!strcmp(hostBuf,"api.example.com"));
  puts("PASS v2 hub/custom profiles, Responses API, OpenAI Speech, HubStream framing and host extraction");
  puts("PASS direct profile, WAV, 10-turn history, JSON escaping, fragmented SSE, PCM conversion and bounds");
}
