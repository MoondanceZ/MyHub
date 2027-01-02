#include <cassert>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>
#include "../S3Voice/WeatherJson.h"
#include "../S3Voice/ClockPanel.h"

int main(int argc,char** argv){
  using namespace rongan;
  constexpr int64_t stamp=1797574500;
  const char* json=R"({"utc_offset_seconds":28800,"current":{"time":1797574500,"temperature_2m":-2.7,"relative_humidity_2m":0,"is_day":1,"weather_code":2,"wind_speed_10m":0},"daily":{"time":[1797523200],"temperature_2m_max":[9.8],"temperature_2m_min":[-8.6]}})";
  Refresh refresh;
  assert(!refresh.due(5,false,stamp) && !refresh.due(5,true,0));
  assert(refresh.due(6,true,stamp));
  uint32_t ms=0xffffff00;
  for(auto delay:{15000u,30000u,60000u,120000u,120000u}){
    refresh.complete(ms,false);
    assert(!refresh.due(ms+delay-1,true,stamp) && refresh.due(ms+delay,true,stamp));
    ms+=delay;
  }
  refresh.complete(ms,false);
  assert(!refresh.due(ms+1,false,stamp) && refresh.due(ms+2,true,stamp));
  refresh.complete(ms,true);
  assert(!refresh.due(ms+899999,true,stamp) && refresh.due(ms+900000,true,stamp));
  puts("PASS standalone weather refresh after Wi-Fi and time sync, failure retries and reconnect");
  Weather w;
  assert(parse(json,stamp,w));
  assert(w.temperature==-3 && w.low==-9 && w.high==10 && w.windTenths==0 && w.humidity==0);
  assert(!parse("{}",stamp,w) && !parse("bad",stamp,w));
  assert(!parse(json,stamp+3600,w) && !parse(json,stamp-301,w));
  assert(!w.failed && w.valid(stamp+3599) && !w.valid(stamp+3600));
  std::string broken=json;
  broken.replace(broken.find("-2.7"),4,"null");
  assert(!parse(broken.c_str(),stamp,w) && w.temperature==-3);
  LocalTime midnight(1797523200), eve(1797523199);
  assert(midnight.month==12 && midnight.day==18 && midnight.weekday==5 && midnight.hour==0);
  assert(eve.day==17 && eve.hour==23 && eve.minute==59 && eve.second==59);
  assert(condition(0)==Sky::Clear && condition(48)==Sky::Fog && condition(65)==Sky::Rain &&
         condition(85)==Sky::Snow && condition(95)==Sky::Storm && condition(999)==Sky::Unknown);
  std::vector<uint16_t> buf(480*480+2,0x1234);
  ClockFace face(buf.data()+1);
  auto draw=[&](int64_t when,const Weather& weather,const char* name,bool forecast=false){
    if(forecast) face.drawForecast(when,weather);
    else face.draw(when,weather);
    assert(buf.front()==0x1234 && buf.back()==0x1234);
    if(!name) return;
    std::ofstream out(std::string("build/clock-")+name+".rgb",std::ios::binary);
    out.write((char*)(buf.data()+1),480*480*2);
    assert(out.good());
  };
  for(int pct:{0,9,10,11,20,21,73,99,100,254,255}){
    for(int flags:{0,128}){
      desk::Battery battery{uint8_t(pct|flags)};
      face.draw(stamp,w,battery);
      assert(buf.front()==0x1234 && buf.back()==0x1234);
      if(flags==128 && (pct==73 || pct==100)){
        std::ofstream f("build/clock-charge-"+std::to_string(pct)+".rgb",std::ios::binary);
        f.write((char*)(buf.data()+1),480*480*2);
      }
      if(!battery.valid()){
        auto previous=buf;
        face.draw(stamp,w);
        assert(previous==buf);
      }
      face.draw(0,Weather{},battery);
      assert(buf.front()==0x1234 && buf.back()==0x1234);
    }
  }
  puts("PASS battery display bounds, clock sync and unknown or missing gauge");
  draw(0,Weather{},"sync");
  draw(stamp+356,w,"day");
  draw(stamp+3600,w,"expired");
  draw(stamp,Weather{},"forecast-wait",true);
  draw(stamp,w,"forecast-empty",true);
  const char* week=R"({"utc_offset_seconds":28800,"current":{"time":1797609300,"temperature_2m":8,"relative_humidity_2m":50,"is_day":0,"weather_code":2,"wind_speed_10m":1},"daily":{"time":[1797523200,1797609600,1797696000,1797782400,1797868800,1797955200,1798041600],"weather_code":[0,2,3,63,75,95,0],"temperature_2m_max":[16,12,9,6,-1,11,18],"temperature_2m_min":[4,7,3,-2,-12,7,6]}})";
  Weather days;
  constexpr int64_t late=1797609300;
  assert(parse(week,late,days));
  assert(days.forecast(late,1).sky==Sky::Partly && days.forecast(late,5).sky==Sky::Storm);
  assert(days.forecast(late,4).low==-12 && days.forecast(late,4).high==-1);
  draw(late,days,"forecast",true);
  days.failed=true;
  assert(days.forecast(late+300,1).sky==Sky::Overcast && days.forecast(late+300,5).sky==Sky::Clear);
  assert(days.forecast(late+3600,1).sky==Sky::Unknown && days.forecast(late,6).sky==Sky::Unknown);
  draw(late+300,days,"forecast-cache",true);
  draw(late+3600,days,"forecast-expired",true);
  std::string gaps=week;
  gaps.replace(gaps.find("12,9,6"),6,"null,9,6");
  gaps.replace(gaps.find("1797696000"),10,"1797696010");
  assert(parse(gaps.c_str(),late,days));
  assert(days.valid(late) && days.forecast(late,1).sky==Sky::Unknown &&
         days.forecast(late,2).sky==Sky::Unknown && days.forecast(late,3).sky==Sky::Rain);
  draw(late,days,"forecast-gaps",true);
  for(auto& d:days.upcoming)d={-90,-10,Sky::Storm};
  draw(late,days,"forecast-extreme",true);
  for(auto& d:days.upcoming)d={5,5,Sky::Fog};
  draw(late,days,nullptr,true);
  puts("PASS 5-day forecast, midnight rollover, partial data, expiry, negative and equal temperatures");
  w.measured=1797523199;w.daylight=false;w.failed=true;
  draw(1797523199,w,"night");draw(1797523200,w,"midnight");
  w.failed=false;w.low=w.temperature=-90;w.high=-10;w.windTenths=1250;w.humidity=100;
  for(int i=0;i<=8;i++){
    w.sky=Sky(i);
    for(int j=0;j<60;j++)draw(1797523140+j,w,i==7&&j==0?"maximum":nullptr);
  }
  if(argc==2){
    std::ifstream in(argv[1]);
    std::string live((std::istreambuf_iterator<char>(in)),{});
    int64_t now=time(nullptr);
    assert(parse(live.c_str(),now,w));
    draw(now,w,"live");
    draw(now,w,"forecast-live",true);
    printf("Weather: %d C, %d %% RH, %d tenths m/s, local %02d:%02d\n",w.temperature,w.humidity,w.windTenths,LocalTime(now).hour,LocalTime(now).minute);
  }
  puts("PASS UTC+8, midnight, null and expired data, cache, all weather symbols and seconds");

  // Verify Tencent wis.qq.com JSON (observe + forecast_1h + forecast_24h + alarm + air + rise), IP geolocation, and Frame 12 location codec
  {
    const char* ipJson=R"({"ret":0,"province":"四川省","city":"成都市","district":"成华区"})";
    WeatherLocation loc;
    assert(parseIpLocation(ipJson,loc));
    assert(strcmp(loc.province,"四川")==0 && strcmp(loc.city,"成都")==0 && strcmp(loc.county,"成华区")==0);
    assert(strcmp(loc.display,"成都成华区")==0);

    WeatherLocation countyLoc;
    assert(parseIpLocation(R"({"ret":0,"province":"江苏省","city":"苏州市","district":"昆山市"})",countyLoc));
    assert(strcmp(countyLoc.display,"昆山市")==0);
    WeatherLocation distLoc;
    assert(parseIpLocation(R"({"ret":0,"province":"江苏省","city":"苏州市","district":"姑苏区"})",distLoc));
    assert(strcmp(distLoc.display,"苏州姑苏区")==0);
    WeatherLocation cityOnlyLoc;
    assert(parseIpLocation(R"({"ret":0,"province":"江苏省","city":"苏州市","district":""})",cityOnlyLoc));
    assert(strcmp(cityOnlyLoc.display,"苏州")==0);

    uint8_t pkt[128]{};
    size_t plen=loc.encodePacket(pkt,sizeof(pkt));
    assert(plen>=4);
    WeatherLocation decoded;
    assert(decoded.decodePacket(pkt,plen) && decoded.equals(loc));

    WeatherLocation emptyLoc;
    size_t elen=emptyLoc.encodePacket(pkt,sizeof(pkt));
    assert(decoded.decodePacket(pkt,elen) && decoded.isAuto());

    const char* tencentJson=R"({"status":200,"message":"OK","data":{"observe":{"degree":"7","humidity":"68","weather_code":"01","wind_power":"1-3","wind_direction_name":"微风","update_time":"202612291010"},"air":{"aqi":132,"aqi_level":3,"aqi_name":"轻度污染"},"rise":{"0":{"sunrise":"07:59","sunset":"18:10","time":"20261229"}},"alarm":[{"type_code":"04","type_name":"寒潮","level_code":"01","level_name":"蓝色","update_time":"2026-12-29 10:00","detail":"降温明显"}],"forecast_1h":{"0":{"update_time":"20261229110000","degree":"10","weather_code":"01","wind_power":"1-3"},"1":{"update_time":"20261229120000","degree":"11","weather_code":"01","wind_power":"1-3"},"2":{"update_time":"20261229130000","degree":"11","weather_code":"01","wind_power":"1-3"},"3":{"update_time":"20261229140000","degree":"12","weather_code":"01","wind_power":"1-3"},"6":{"update_time":"20261229170000","degree":"11","weather_code":"01","wind_power":"1-3"},"9":{"update_time":"20261229200000","degree":"7","weather_code":"01","wind_power":"1-3"},"12":{"update_time":"20261229230000","degree":"6","weather_code":"00","wind_power":"1-3"},"15":{"update_time":"20261230020000","degree":"4","weather_code":"00","wind_power":"1-3"}},"forecast_24h":{"1":{"time":"2026-12-29","min_degree":"4","max_degree":"12","day_weather_code":"01","aqi":132,"aqi_level":3},"2":{"time":"2026-12-30","min_degree":"5","max_degree":"12","day_weather_code":"01","aqi":114,"aqi_level":3},"3":{"time":"2026-12-31","min_degree":"5","max_degree":"15","day_weather_code":"00","aqi":64,"aqi_level":2}}}})";
    constexpr int64_t tNow=1798513200; // 2026-12-29 11:00 UTC+8
    Weather tw;
    assert(parse(tencentJson,tNow,tw,"成都成华"));
    assert(tw.fromTencent && tw.temperature==7 && tw.humidity==68 && tw.low==4 && tw.high==12);
    assert(tw.aqi==132 && tw.aqiLevel==3 && tw.daylight);
    assert(tw.alarm.active && tw.alarm.level==1 && strstr(tw.alarm.title,"寒潮蓝色预警")!=nullptr);
    assert(tw.hourlyCount>=4 && tw.forecast(tNow,1).high==12 && tw.forecast(tNow,2).sky==Sky::Clear);

    // Draw all 3 pages on both DayClock (Night/White/Mountain) and ClockFace (Dial) without buffer overrun
    for(auto th:{deviceui::Theme::Night,deviceui::Theme::White,deviceui::Theme::Mountain}){
      daylightUI::DayClock dc(buf.data()+1,th);
      dc.draw(tNow,tw); assert(buf.front()==0x1234 && buf.back()==0x1234);
      dc.hourly(tNow,tw); assert(buf.front()==0x1234 && buf.back()==0x1234);
      dc.forecast(tNow,tw); assert(buf.front()==0x1234 && buf.back()==0x1234);
    }
    face.draw(tNow,tw); assert(buf.front()==0x1234 && buf.back()==0x1234);
    face.drawHourly(tNow,tw); assert(buf.front()==0x1234 && buf.back()==0x1234);
    face.drawForecast(tNow,tw); assert(buf.front()==0x1234 && buf.back()==0x1234);
    puts("PASS Tencent weather, alarm, hourly curve, IP geolocation, Frame 12 location codec, and 4-theme 3-page rendering");
  }
}
