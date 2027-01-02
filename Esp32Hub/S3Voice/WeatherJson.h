#pragma once
#include "ClockData.h"
#include <cJSON.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

namespace rongan {
// Primary: Tencent wis.qq.com (with auto IP geolocation via r.inews.qq.com/api/ip2city).
// Fallback: Open-Meteo public forecast (used if Tencent endpoint is temporarily unreachable).
constexpr char ipCityUrl[]="https://r.inews.qq.com/api/ip2city";
constexpr char forecastUrl[]="https://api.open-meteo.com/v1/forecast?latitude=39.9042&longitude=116.4074&current=temperature_2m,relative_humidity_2m,is_day,weather_code,wind_speed_10m&daily=weather_code,temperature_2m_max,temperature_2m_min&forecast_days=7&timezone=Asia%2FShanghai&wind_speed_unit=ms&timeformat=unixtime";

namespace detail {

// Howard Hinnant days-from-civil algorithm: exact UTC day count since 1970-01-01
inline int64_t daysFromCivil(int y, unsigned m, unsigned d){
  y -= m <= 2;
  const int era = (y >= 0 ? y : y - 399) / 400;
  const unsigned yoe = unsigned(y - era * 400);
  const unsigned doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
  const unsigned doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
  return int64_t(era) * 146097 + int64_t(doe) - 719468;
}

inline bool parseYmd(const char* s, int& y, int& m, int& d){
  if(!s || strlen(s)<10 || s[4]!='-' || s[7]!='-') return false;
  y=atoi(s); m=atoi(s+5); d=atoi(s+8);
  return y>=2020 && y<=2100 && m>=1 && m<=12 && d>=1 && d<=31;
}

inline bool parseHm(const char* s, uint16_t& minutes){
  if(!s || strlen(s)<5 || s[2]!=':') return false;
  int h=atoi(s), m=atoi(s+3);
  if(h<0 || h>23 || m<0 || m>59) return false;
  minutes=uint16_t(h*60+m);
  return true;
}

inline bool readIntField(const cJSON* obj, const char* key, int& out){
  if(!obj) return false;
  const cJSON* item=cJSON_GetObjectItemCaseSensitive(obj,key);
  if(!item) return false;
  if(cJSON_IsNumber(item)){ out=int(lround(item->valuedouble)); return true; }
  if(cJSON_IsString(item) && item->valuestring && item->valuestring[0]){
    char* end=nullptr;
    double v=strtod(item->valuestring,&end);
    if(end && end!=item->valuestring){ out=int(lround(v)); return true; }
  }
  return false;
}

inline const char* readStrField(const cJSON* obj, const char* key){
  if(!obj) return "";
  const cJSON* item=cJSON_GetObjectItemCaseSensitive(obj,key);
  return (cJSON_IsString(item) && item->valuestring) ? item->valuestring : "";
}

inline void formatWindPower(const char* power, const char* dir, char* out, size_t cap){
  if(!out || !cap) return;
  out[0]=0;
  if(power && power[0]){
    if(strstr(power,"级")) snprintf(out,cap,"%s",power);
    else snprintf(out,cap,"%s级",power);
    return;
  }
  if(dir && dir[0]) snprintf(out,cap,"%s",dir);
  else snprintf(out,cap,"微风");
}

inline const char* alarmDefenseTip(const char* typeCode, const char* typeName){
  if(typeName && typeName[0]){
    if(strstr(typeName,"台风")) return "极端大风暴雨，务必留在室内避险";
    if(strstr(typeName,"暴雨")) return "强降雨持续，减少外出远离低洼";
    if(strstr(typeName,"暴雪")) return "降雪结冰，注意防寒与出行安全";
    if(strstr(typeName,"寒潮")) return "降温明显，注意防寒保暖与大风";
    if(strstr(typeName,"雷暴") || strstr(typeName,"雷电")) return "雷电频发，避免户外空旷处停留";
    if(strstr(typeName,"大风") || strstr(typeName,"风")) return "阵风较强，关好门窗避开高空物";
    if(strstr(typeName,"沙尘")) return "沙尘天气，外出做好呼吸道防护";
    if(strstr(typeName,"高温")) return "高温酷热，午后减少户外活动";
    if(strstr(typeName,"冰雹")) return "注意冰雹袭击，尽快进入室内";
    if(strstr(typeName,"霜冻")) return "夜间气温偏低，注意添衣防冻";
    if(strstr(typeName,"结冰")) return "路面湿滑结冰，出行谨慎慢行";
    if(strstr(typeName,"火险")) return "火险等级高，严禁野外用火";
    if(strstr(typeName,"大雾") || strstr(typeName,"雾")) return "能见度较低，驾车减速慢行";
    if(strstr(typeName,"霾")) return "空气质量较差，外出佩戴口罩";
    if(strstr(typeName,"雨")) return "注意防雨防涝，减少不必要外出";
    if(strstr(typeName,"雪")) return "注意降雪降温与道路湿滑结冰";
    if(strstr(typeName,"温")) return "气温变化显著，注意及时调整衣物";
  }
  if(typeCode && typeCode[0]){
    int tc=atoi(typeCode);
    switch(tc){
      case 1: return "极端大风暴雨，务必留在室内避险";
      case 2: return "强降雨持续，减少外出远离低洼";
      case 3: return "降雪结冰，注意防寒与出行安全";
      case 4: return "降温明显，注意防寒保暖与大风";
      case 5: return "阵风较强，关好门窗避开高空物";
      case 6: return "沙尘天气，外出做好呼吸道防护";
      case 7: return "高温酷热，午后减少户外活动";
      case 8: return "天气干燥，注意补水与防火安全";
      case 9: return "雷电频发，避免户外空旷处停留";
      case 10: return "注意冰雹袭击，尽快进入室内";
      case 11: return "夜间气温偏低，注意添衣防冻";
      case 12: return "能见度较低，驾车减速慢行";
      case 13: return "空气质量较差，外出佩戴口罩";
      case 14: return "路面湿滑结冰，出行谨慎慢行";
      case 15: return "火险等级高，严禁野外用火";
      case 16: return "雷暴大风来袭，注意躲避防护";
    }
  }
  return "请关注最新气象动态，注意出行安全";
}

inline uint8_t parseAlarmLevel(const char* levelCode, const char* levelName){
  if(levelCode && levelCode[0]){
    int lv=atoi(levelCode);
    if(lv>=1 && lv<=4) return uint8_t(lv);
  }
  if(levelName){
    if(strstr(levelName,"红")) return 4;
    if(strstr(levelName,"橙")) return 3;
    if(strstr(levelName,"黄")) return 2;
    if(strstr(levelName,"蓝")) return 1;
  }
  return 1;
}

inline size_t urlEncode(const char* src, char* dst, size_t cap){
  static constexpr char hex[]="0123456789ABCDEF";
  size_t pos=0;
  for(const unsigned char* p=reinterpret_cast<const unsigned char*>(src); p && *p; ++p){
    unsigned char c=*p;
    if((c>='A'&&c<='Z')||(c>='a'&&c<='z')||(c>='0'&&c<='9')||c=='-'||c=='_'||c=='.'||c=='~'){
      if(pos+1>=cap) break;
      dst[pos++]=char(c);
    }else{
      if(pos+3>=cap) break;
      dst[pos++]='%';
      dst[pos++]=hex[c>>4];
      dst[pos++]=hex[c&15];
    }
  }
  if(pos<cap) dst[pos]=0;
  return pos;
}

} // namespace detail

inline bool buildTencentUrl(const WeatherLocation& loc, char* out, size_t cap){
  if(!out || cap<128) return false;
  char ep[96]{}, ec[96]{}, ek[96]{};
  detail::urlEncode(loc.province,ep,sizeof(ep));
  detail::urlEncode(loc.city,ec,sizeof(ec));
  detail::urlEncode(loc.county,ek,sizeof(ek));
  int n=snprintf(out,cap,
    "https://wis.qq.com/weather/common?source=pc&weather_type=observe|forecast_1h|forecast_24h|alarm|air|rise&province=%s&city=%s&county=%s",
    ep,ec,ek);
  return n>0 && size_t(n)<cap;
}

inline bool parseIpLocation(const char* body, WeatherLocation& out){
  if(!body || !*body) return false;
  cJSON* root=cJSON_Parse(body);
  if(!root) return false;
  int ret=-1;
  detail::readIntField(root,"ret",ret);
  const char* prov=detail::readStrField(root,"province");
  const char* city=detail::readStrField(root,"city");
  const char* dist=detail::readStrField(root,"district");
  bool ok=(ret==0) && (prov[0] || city[0]);
  if(ok){
    WeatherLocation next;
    WeatherLocation::copyClean(next.province,sizeof(next.province),prov);
    WeatherLocation::copyClean(next.city,sizeof(next.city),city);
    WeatherLocation::copyClean(next.county,sizeof(next.county),dist);
    next.normalize();
    out=next;
  }
  cJSON_Delete(root);
  return ok;
}

inline bool parseOpenMeteo(const char* body,int64_t now,Weather& out,const char* fallbackCity=nullptr){
  cJSON* root=cJSON_ParseWithOpts(body,nullptr,true);
  if(!root) return false;
  const auto* current=cJSON_GetObjectItemCaseSensitive(root,"current");
  const auto* daily=cJSON_GetObjectItemCaseSensitive(root,"daily");
  auto field=[](const cJSON* obj,const char* key){
    return cJSON_GetNumberValue(cJSON_GetObjectItemCaseSensitive(obj,key));
  };
  auto value=[&](const char* key,int index){
    auto a=cJSON_GetObjectItemCaseSensitive(daily,key);
    return cJSON_IsArray(a)?cJSON_GetNumberValue(cJSON_GetArrayItem(a,index)):double(NAN);
  };
  double stamp=field(current,"time"), day=value("time",0), offset=field(root,"utc_offset_seconds");
  double temp=field(current,"temperature_2m"), humidity=field(current,"relative_humidity_2m");
  double speed=field(current,"wind_speed_10m"), code=field(current,"weather_code");
  double sun=field(current,"is_day"), low=value("temperature_2m_min",0), high=value("temperature_2m_max",0);
  Weather next;
  // Keep partial failures local to a row. Never shift a later date into a gap.
  for(int i=1;i<=storedDays;i++){
    double lo=value("temperature_2m_min",i), hi=value("temperature_2m_max",i);
    double weather=value("weather_code",i);
    if(value("time",i)==day+i*86400 && lo>=-90 && hi<=65 && lo<=hi &&
       weather>=0 && weather<=99 && weather==floor(weather)){
      next.upcoming[i-1]={int8_t(lround(lo)),int8_t(lround(hi)),condition(int(weather))};
    }
  }
  cJSON_Delete(root);
  // Positive checks reject missing, null and non-numeric values (NaN).
  if(!(offset==zone && stamp>=epochStart && stamp>now-maxAge && stamp<=now+300 &&
       day==dayNumber(int64_t(stamp))*86400-zone && temp>=-90 && temp<=65 &&
       low>=-90 && high<=65 && high>=low && humidity>=0 && humidity<=100 &&
       speed>=0 && speed<=125 && code>=0 && code<=99 && code==floor(code) &&
       (sun==0 || sun==1))) return false;
  next.measured=int64_t(stamp);
  next.temperature=int(lround(temp));
  next.low=int(lround(low));
  next.high=int(lround(high));
  next.humidity=int(lround(humidity));
  next.windTenths=int(lround(speed*10));
  next.sky=condition(int(code));
  next.daylight=sun==1;
  next.fromTencent=false;
  if(fallbackCity && fallbackCity[0])
    WeatherLocation::copyClean(next.cityName,sizeof(next.cityName),fallbackCity);
  else if(out.cityName[0])
    WeatherLocation::copyClean(next.cityName,sizeof(next.cityName),out.cityName);
  out=next;
  return true;
}

inline bool parseTencent(const char* body,int64_t now,Weather& out,const char* cityDisplay=nullptr){
  if(!body || !*body || now<epochStart) return false;
  cJSON* root=cJSON_Parse(body);
  if(!root) return false;

  int status=0;
  detail::readIntField(root,"status",status);
  const cJSON* data=cJSON_GetObjectItemCaseSensitive(root,"data");
  const cJSON* observe=data?cJSON_GetObjectItemCaseSensitive(data,"observe"):nullptr;
  if(status!=200 || !cJSON_IsObject(observe)){
    cJSON_Delete(root);
    return false;
  }

  int temp=0, hum=0, wcode=-1;
  bool okTemp=detail::readIntField(observe,"degree",temp);
  bool okHum=detail::readIntField(observe,"humidity",hum);
  bool okCode=detail::readIntField(observe,"weather_code",wcode);
  if(!okTemp || !okHum || !okCode || temp<-90 || temp>65 || hum<0 || hum>100){
    cJSON_Delete(root);
    return false;
  }

  Weather next;
  next.measured=now;
  next.temperature=temp;
  next.low=temp;
  next.high=temp;
  next.humidity=hum;
  next.sky=tencentCondition(wcode);
  next.fromTencent=true;

  const char* windPow=detail::readStrField(observe,"wind_power");
  const char* windDir=detail::readStrField(observe,"wind_direction_name");
  detail::formatWindPower(windPow,windDir,next.windLabel,sizeof(next.windLabel));
  // Estimate representative m/s tenths from Beaufort level for compatibility
  int bp=atoi(windPow);
  static constexpr int beaufortTenths[]={3,10,25,44,67,93,123,155,189,226,265,305,340};
  next.windTenths=beaufortTenths[bp<0?0:bp>12?12:bp];

  if(cityDisplay && cityDisplay[0])
    WeatherLocation::copyClean(next.cityName,sizeof(next.cityName),cityDisplay);
  else if(out.cityName[0])
    WeatherLocation::copyClean(next.cityName,sizeof(next.cityName),out.cityName);

  // Sunrise / Sunset for accurate daylight icon state
  LocalTime lt(now);
  uint16_t curMin=uint16_t(lt.hour*60+lt.minute);
  next.sunriseMin=6*60+30;
  next.sunsetMin=18*60+30;
  const cJSON* rise=cJSON_GetObjectItemCaseSensitive(data,"rise");
  if(cJSON_IsObject(rise)){
    const cJSON* r0=cJSON_GetObjectItemCaseSensitive(rise,"0");
    if(!r0) r0=rise->child;
    if(cJSON_IsObject(r0)){
      detail::parseHm(detail::readStrField(r0,"sunrise"),next.sunriseMin);
      detail::parseHm(detail::readStrField(r0,"sunset"),next.sunsetMin);
    }
  }
  next.daylight=(curMin>=next.sunriseMin && curMin<next.sunsetMin);

  // Air quality (AQI)
  const cJSON* air=cJSON_GetObjectItemCaseSensitive(data,"air");
  if(cJSON_IsObject(air)){
    int aqiVal=0, aqiLv=0;
    if(detail::readIntField(air,"aqi",aqiVal) && aqiVal>0 && aqiVal<=999){
      next.aqi=uint16_t(aqiVal);
      if(detail::readIntField(air,"aqi_level",aqiLv) && aqiLv>=1 && aqiLv<=6)
        next.aqiLevel=uint8_t(aqiLv);
      else
        next.aqiLevel=aqiLevelFromValue(next.aqi);
    }
  }

  // Weather Alarm (supports both JSON array and JSON object keyed "0","1"...)
  const cJSON* alarmNode=cJSON_GetObjectItemCaseSensitive(data,"alarm");
  if(cJSON_IsArray(alarmNode) || cJSON_IsObject(alarmNode)){
    uint8_t bestLevel=0, total=0;
    const cJSON* best=nullptr;
    for(const cJSON* item=alarmNode->child; item; item=item->next){
      if(!cJSON_IsObject(item)) continue;
      const char* tn=detail::readStrField(item,"type_name");
      const char* ln=detail::readStrField(item,"level_name");
      const char* lc=detail::readStrField(item,"level_code");
      if(!tn[0] && !ln[0]) continue;
      ++total;
      uint8_t lv=detail::parseAlarmLevel(lc,ln);
      if(!best || lv>bestLevel){ best=item; bestLevel=lv; }
    }
    if(best){
      next.alarm.active=true;
      next.alarm.level=bestLevel;
      next.alarm.count=total;
      const char* tn=detail::readStrField(best,"type_name");
      const char* ln=detail::readStrField(best,"level_name");
      const char* tc=detail::readStrField(best,"type_code");
      const char* ut=detail::readStrField(best,"update_time");
      if(tn[0] && ln[0]) snprintf(next.alarm.title,sizeof(next.alarm.title),"%s%s预警",tn,ln);
      else if(tn[0]) snprintf(next.alarm.title,sizeof(next.alarm.title),"%s预警",tn);
      else snprintf(next.alarm.title,sizeof(next.alarm.title),"气象预警");
      // Extract HH:MM from "2026-12-29 10:00" or "202612291000"
      const char* sp=strchr(ut,' ');
      if(sp && strlen(sp+1)>=5) snprintf(next.alarm.timeText,sizeof(next.alarm.timeText),"%.5s",sp+1);
      else if(strlen(ut)>=12) snprintf(next.alarm.timeText,sizeof(next.alarm.timeText),"%.2s:%.2s",ut+8,ut+10);
      snprintf(next.alarm.tip,sizeof(next.alarm.tip),"%s",detail::alarmDefenseTip(tc,tn));
    }
  }

  // Daily forecast (forecast_24h)
  const int64_t todayDay=dayNumber(now);
  bool gotTodayRange=false;
  const cJSON* f24=cJSON_GetObjectItemCaseSensitive(data,"forecast_24h");
  if(cJSON_IsObject(f24)){
    for(const cJSON* item=f24->child; item; item=item->next){
      if(!cJSON_IsObject(item)) continue;
      int y=0,m=0,d=0;
      if(!detail::parseYmd(detail::readStrField(item,"time"),y,m,d)) continue;
      int64_t diff=detail::daysFromCivil(y,unsigned(m),unsigned(d))-todayDay;
      int lo=0, hi=0, dc=-1, daqi=0, dalv=0;
      if(!detail::readIntField(item,"min_degree",lo) || !detail::readIntField(item,"max_degree",hi)) continue;
      if(lo<-90 || hi>65 || lo>hi) continue;
      detail::readIntField(item,"day_weather_code",dc);
      if(!detail::readIntField(item,"aqi",daqi)) detail::readIntField(item,"aqi_num",daqi);
      detail::readIntField(item,"aqi_level",dalv);
      if(diff==0){
        next.low=lo; next.high=hi; gotTodayRange=true;
        if(!next.aqi && daqi>0 && daqi<=999){
          next.aqi=uint16_t(daqi);
          next.aqiLevel=dalv>=1&&dalv<=6?uint8_t(dalv):aqiLevelFromValue(next.aqi);
        }
      }else if(diff>=1 && diff<=storedDays){
        Daily dd;
        dd.low=int8_t(lo);
        dd.high=int8_t(hi);
        dd.sky=tencentCondition(dc);
        if(daqi>0 && daqi<=999){
          dd.aqi=uint16_t(daqi);
          dd.aqiLevel=dalv>=1&&dalv<=6?uint8_t(dalv):aqiLevelFromValue(dd.aqi);
        }else if(dalv>=1 && dalv<=6){
          dd.aqiLevel=uint8_t(dalv);
        }
        next.upcoming[diff-1]=dd;
      }
    }
  }
  if(!gotTodayRange){
    next.low=temp;
    next.high=temp;
  }

  // Hourly forecast (forecast_1h): sample 6 slots at 3-hour cadence from current hour onward
  const cJSON* f1=cJSON_GetObjectItemCaseSensitive(data,"forecast_1h");
  if(cJSON_IsObject(f1)){
    struct RawHour { int64_t epochHour; uint8_t hour; int8_t temp; Sky sky; char wind[16]; };
    RawHour raw[48]{};
    int rawCount=0;
    for(const cJSON* item=f1->child; item && rawCount<48; item=item->next){
      if(!cJSON_IsObject(item)) continue;
      const char* ut=detail::readStrField(item,"update_time");
      if(strlen(ut)<10) continue;
      int y=(ut[0]-'0')*1000+(ut[1]-'0')*100+(ut[2]-'0')*10+(ut[3]-'0');
      int m=(ut[4]-'0')*10+(ut[5]-'0');
      int d=(ut[6]-'0')*10+(ut[7]-'0');
      int h=(ut[8]-'0')*10+(ut[9]-'0');
      if(y<2020 || m<1 || m>12 || d<1 || d>31 || h<0 || h>23) continue;
      int deg=0, hc=-1;
      if(!detail::readIntField(item,"degree",deg) || deg<-90 || deg>65) continue;
      detail::readIntField(item,"weather_code",hc);
      RawHour r{};
      r.epochHour=detail::daysFromCivil(y,unsigned(m),unsigned(d))*24+h;
      r.hour=uint8_t(h);
      r.temp=int8_t(deg);
      r.sky=tencentCondition(hc);
      const char* wp=detail::readStrField(item,"wind_power");
      const char* wd=detail::readStrField(item,"wind_direction");
      detail::formatWindPower(wp,wd,r.wind,sizeof(r.wind));
      raw[rawCount++]=r;
    }
    // Insertion sort by epochHour (tiny array <= 48)
    for(int i=1;i<rawCount;++i){
      RawHour key=raw[i];
      int j=i-1;
      while(j>=0 && raw[j].epochHour>key.epochHour){ raw[j+1]=raw[j]; --j; }
      raw[j+1]=key;
    }
    int64_t curEpochHour=todayDay*24+lt.hour;
    int startIdx=0;
    while(startIdx+1<rawCount && raw[startIdx].epochHour<curEpochHour) ++startIdx;
    // If current hour has already mostly elapsed (>30m), start from next hour for forward-looking relevance
    if(lt.minute>=30 && startIdx+1<rawCount && raw[startIdx].epochHour==curEpochHour) ++startIdx;

    int step=(rawCount-startIdx>=16)?3:(rawCount-startIdx>=11)?2:1;
    uint8_t count=0;
    for(int idx=startIdx; idx<rawCount && count<hourlySlots; idx+=step){
      const auto& r=raw[idx];
      HourlySlot slot{};
      slot.hour=r.hour;
      slot.temp=r.temp;
      slot.sky=r.sky;
      uint16_t sm=uint16_t(r.hour*60);
      slot.daylight=(sm>=next.sunriseMin && sm<next.sunsetMin);
      WeatherLocation::copyClean(slot.wind,sizeof(slot.wind),r.wind);
      next.hourly[count++]=slot;
    }
    next.hourlyCount=count;
  }

  cJSON_Delete(root);
  out=next;
  return true;
}

// Unified entry point: auto-detects Tencent wis.qq.com vs Open-Meteo JSON
inline bool parse(const char* body,int64_t now,Weather& out,const char* cityDisplay=nullptr){
  if(!body || !*body) return false;
  if(strstr(body,"\"observe\"") && strstr(body,"\"data\""))
    return parseTencent(body,now,out,cityDisplay);
  return parseOpenMeteo(body,now,out,cityDisplay);
}

}
