#pragma once
#include <stdint.h>
#include <stddef.h>
#include <string.h>
#include <time.h>

namespace rongan {
constexpr int64_t epochStart=1704067200; // 2024-01-01 UTC
constexpr int64_t zone=8*3600;
constexpr int64_t maxAge=3600;
// Weather refresh depends on Wi-Fi and local time only. A failed fetch can
// retry immediately when the network returns without discarding a valid sample.
struct Refresh {
  uint32_t last=0,interval=0;
  bool failed=false;
  bool due(uint32_t now,bool online,int64_t utc){
    if(!online){
      if(failed) interval=0;
      return false;
    }
    return utc>=epochStart && now-last>=interval;
  }
  void complete(uint32_t now,bool ok){
    last=now;
    interval=ok?900000u:failed && interval? (interval<120000u?interval*2:120000u):15000u;
    failed=!ok;
  }
};
inline int64_t dayNumber(int64_t utc){ return (utc+zone)/86400; }

struct LocalTime {
  int year=0, month=0, day=0, weekday=0, hour=0, minute=0, second=0;
  explicit LocalTime(int64_t utc){
    if(utc<epochStart) return;
    time_t local=time_t(utc+zone);
    tm parts{};
#ifdef _WIN32
    if(gmtime_s(&parts,&local)!=0) return;
#else
    if(!gmtime_r(&local,&parts)) return;
#endif
    year=parts.tm_year+1900;
    month=parts.tm_mon+1; day=parts.tm_mday; weekday=parts.tm_wday;
    hour=parts.tm_hour; minute=parts.tm_min; second=parts.tm_sec;
  }
};

enum class Sky : uint8_t { Clear, Partly, Overcast, Fog, Drizzle, Rain, Snow, Storm, Unknown };

// WMO code (Open-Meteo fallback)
inline Sky condition(int code){
  switch(code){
    case 0: case 1: return Sky::Clear;
    case 2: return Sky::Partly;
    case 3: return Sky::Overcast;
    case 45: case 48: return Sky::Fog;
    case 51: case 53: case 55: case 56: case 57: return Sky::Drizzle;
    case 61: case 63: case 65: case 66: case 67: case 80: case 81: case 82: return Sky::Rain;
    case 71: case 73: case 75: case 77: case 85: case 86: return Sky::Snow;
    case 95: case 96: case 97: case 99: return Sky::Storm;
    default: return Sky::Unknown;
  }
}

// China Meteorological Administration / Tencent wis.qq.com weather_code
inline Sky tencentCondition(int code){
  switch(code){
    case 0: return Sky::Clear;
    case 1: return Sky::Partly;
    case 2: return Sky::Overcast;
    case 3: case 7: case 21: return Sky::Drizzle;
    case 4: case 5: return Sky::Storm;
    case 6: case 8: case 9: case 10: case 11: case 12: case 19:
    case 22: case 23: case 24: case 25: case 301: return Sky::Rain;
    case 13: case 14: case 15: case 16: case 17: case 26: case 27: case 28: case 302: return Sky::Snow;
    case 18: case 20: case 29: case 30: case 31: case 32: case 49:
    case 53: case 54: case 55: case 56: case 57: case 58: return Sky::Fog;
    default: return Sky::Unknown;
  }
}

inline const char* skyLabel(Sky s){
  switch(s){
    case Sky::Clear: return "晴";
    case Sky::Partly: return "多云";
    case Sky::Overcast: return "阴";
    case Sky::Fog: return "雾霾";
    case Sky::Drizzle: return "小雨";
    case Sky::Rain: return "雨";
    case Sky::Snow: return "雪";
    case Sky::Storm: return "雷雨";
    default: return "未知";
  }
}

inline const char* aqiLabel(uint8_t level){
  switch(level){
    case 1: return "优";
    case 2: return "良";
    case 3: return "轻度";
    case 4: return "中度";
    case 5: return "重度";
    case 6: return "严重";
    default: return "";
  }
}

inline uint8_t aqiLevelFromValue(uint16_t aqi){
  if(!aqi) return 0;
  if(aqi<=50) return 1;
  if(aqi<=100) return 2;
  if(aqi<=150) return 3;
  if(aqi<=200) return 4;
  if(aqi<=300) return 5;
  return 6;
}

constexpr int forecastDays=5;
// One extra day covers a local midnight between successful downloads.
constexpr int storedDays=forecastDays+1;
constexpr int hourlySlots=6;

struct Daily {
  int8_t low=0, high=0;
  Sky sky=Sky::Unknown;
  uint16_t aqi=0;
  uint8_t aqiLevel=0;
};

struct HourlySlot {
  uint8_t hour=0;
  int8_t temp=0;
  Sky sky=Sky::Unknown;
  bool daylight=true;
  char wind[16]{};
};

struct WeatherAlarm {
  bool active=false;
  uint8_t level=0; // 1=蓝, 2=黄, 3=橙, 4=红
  uint8_t count=0;
  char title[48]{};    // e.g. "寒潮蓝色预警"
  char timeText[12]{}; // e.g. "10:00"
  char tip[96]{};      // concise defense guidance
};

struct WeatherLocation {
  char province[32]{};
  char city[32]{};
  char county[32]{};
  char display[40]{};

  bool isAuto() const { return !province[0] && !city[0] && !county[0]; }

  bool equals(const WeatherLocation& o) const {
    return strcmp(province,o.province)==0 && strcmp(city,o.city)==0 && strcmp(county,o.county)==0;
  }

  static void copyClean(char* dst, size_t cap, const char* src){
    if(!dst || !cap) return;
    dst[0]=0;
    if(!src) return;
    while(*src==' ' || *src=='\t' || *src=='\r' || *src=='\n') ++src;
    size_t n=0;
    while(src[n] && n+1<cap){
      unsigned char c=uint8_t(src[n]);
      if(c<32) break;
      dst[n]=src[n];
      ++n;
    }
    while(n>0 && (dst[n-1]==' ' || dst[n-1]=='\t')) --n;
    dst[n]=0;
  }

  static bool endsWith(const char* s, const char* suffix){
    size_t ls=strlen(s), lq=strlen(suffix);
    return ls>lq && memcmp(s+ls-lq,suffix,lq)==0;
  }

  static void stripSuffix(char* s, const char* suffix){
    size_t ls=strlen(s), lq=strlen(suffix);
    if(ls>lq && memcmp(s+ls-lq,suffix,lq)==0) s[ls-lq]=0;
  }

  static size_t utf8CharCount(const char* s){
    size_t n=0;
    while(*s){
      if((uint8_t(*s)&0xc0)!=0x80) ++n;
      ++s;
    }
    return n;
  }

  // Strip administrative suffixes for Tencent wis.qq.com query compatibility
  // while keeping concise Chinese display label.
  void normalize(){
    char p[32]{}, c[32]{}, k[32]{};
    copyClean(p,sizeof(p),province);
    copyClean(c,sizeof(c),city);
    copyClean(k,sizeof(k),county);

    static constexpr const char* provSuffixes[]={
      "壮族自治区","维吾尔自治区","回族自治区","自治区","特别行政区","省","市"
    };
    for(const char* suf:provSuffixes) stripSuffix(p,suf);
    stripSuffix(c,"市");
    stripSuffix(c,"地区");
    stripSuffix(c,"自治州");

    // Municipalities: if city is empty and province is 北京/上海/天津/重庆, mirror city
    if(!c[0] && p[0]) copyClean(c,sizeof(c),p);

    copyClean(province,sizeof(province),p);
    copyClean(city,sizeof(city),c);
    copyClean(county,sizeof(county),k);

    buildDisplay();
  }

  static bool startsWith(const char* s, const char* prefix){
    size_t lp=strlen(prefix);
    return lp>0 && strncmp(s,prefix,lp)==0;
  }

  void buildDisplay(){
    display[0]=0;
    if(county[0]){
      // District ("...区"): show City + District (e.g. "苏州姑苏区", "成都成华区")
      if(endsWith(county,"区") && city[0] && strcmp(city,county)!=0 && !startsWith(county,city)){
        snprintf(display,sizeof(display),"%s%s",city,county);
        return;
      }
      // County / county-level city / banner (e.g. "昆山市", "义乌市"): show county name directly
      copyClean(display,sizeof(display),county);
      return;
    }
    if(city[0]){ copyClean(display,sizeof(display),city); return; }
    if(province[0]){ copyClean(display,sizeof(display),province); return; }
  }

  // Frame 12 payload: [version=1][province\0city\0county\0]
  size_t encodePacket(uint8_t* out, size_t cap) const {
    size_t lp=strlen(province), lc=strlen(city), lk=strlen(county);
    size_t need=1+lp+1+lc+1+lk+1;
    if(!out || cap<need) return 0;
    size_t pos=0;
    out[pos++]=1;
    memcpy(out+pos,province,lp+1); pos+=lp+1;
    memcpy(out+pos,city,lc+1); pos+=lc+1;
    memcpy(out+pos,county,lk+1); pos+=lk+1;
    return pos;
  }

  bool decodePacket(const uint8_t* data, size_t len){
    if(!data || len<4 || data[0]!=1 || data[len-1]!=0) return false;
    const char* cur=reinterpret_cast<const char*>(data+1);
    const char* end=reinterpret_cast<const char*>(data+len);
    const char* parts[3]{};
    for(int i=0;i<3;++i){
      if(cur>=end) return false;
      parts[i]=cur;
      const void* nul=memchr(cur,0,size_t(end-cur));
      if(!nul) return false;
      cur=static_cast<const char*>(nul)+1;
    }
    if(cur!=end) return false;
    copyClean(province,sizeof(province),parts[0]);
    copyClean(city,sizeof(city),parts[1]);
    copyClean(county,sizeof(county),parts[2]);
    normalize();
    return true;
  }
};

struct Weather {
  int64_t measured=0;
  int temperature=0, low=0, high=0, humidity=0, windTenths=0;
  Sky sky=Sky::Unknown;
  bool daylight=false, failed=false;
  Daily upcoming[storedDays]{};

  // Extended Tencent weather fields (zero-initialized for Open-Meteo fallback)
  char cityName[40]{};
  char windLabel[20]{};
  uint16_t aqi=0;
  uint8_t aqiLevel=0;
  uint16_t sunriseMin=0, sunsetMin=0;
  uint8_t hourlyCount=0;
  HourlySlot hourly[hourlySlots]{};
  WeatherAlarm alarm{};
  bool fromTencent=false;

  bool valid(int64_t now) const {
    return measured>=epochStart && now>=measured-300 && now-measured<maxAge;
  }
  Daily forecast(int64_t now,int daysAhead) const {
    if(!valid(now) || daysAhead<1 || daysAhead>forecastDays) return {};
    int index=int(dayNumber(now)-dayNumber(measured))+daysAhead-1;
    return index>=0 && index<storedDays ? upcoming[index] : Daily{};
  }
};
}
