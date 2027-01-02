#pragma once
#include <WiFi.h>
#include <Preferences.h>
#include <atomic>
#include <mutex>
#include <esp_http_client.h>
#include <esp_crt_bundle.h>
#include "WeatherJson.h"

namespace rongan {
static QueueHandle_t mailbox=nullptr;
static std::atomic<bool> paused{false};
static std::atomic<bool> locationDirty{false};
static std::mutex locationGuard;
static WeatherLocation configuredLocation{};
static WeatherLocation ipCachedLocation{};
static uint32_t ipCachedAt=0;

inline void setPaused(bool value){paused.store(value);}

inline void loadLocationFromNvs(){
  Preferences prefs;
  if(!prefs.begin("s3voice",true)) return;
  uint8_t buf[128]{};
  size_t len=prefs.getBytesLength("wloc1");
  if(len>=4 && len<=sizeof(buf) && prefs.getBytes("wloc1",buf,len)==len){
    WeatherLocation loc;
    if(loc.decodePacket(buf,len)){
      std::lock_guard<std::mutex> lock(locationGuard);
      configuredLocation=loc;
    }
  }
  prefs.end();
}

inline bool setLocation(const WeatherLocation& next){
  WeatherLocation clean=next;
  clean.normalize();
  uint8_t buf[128]{};
  size_t len=clean.encodePacket(buf,sizeof(buf));
  if(!len) return false;
  Preferences prefs;
  if(!prefs.begin("s3voice",false)) return false;
  bool saved=prefs.putBytes("wloc1",buf,len)==len;
  prefs.end();
  if(!saved) return false;
  {
    std::lock_guard<std::mutex> lock(locationGuard);
    configuredLocation=clean;
    if(clean.isAuto()) ipCachedAt=0;
  }
  locationDirty.store(true);
  return true;
}

inline WeatherLocation currentLocation(){
  std::lock_guard<std::mutex> lock(locationGuard);
  return configuredLocation.isAuto()?ipCachedLocation:configuredLocation;
}

static bool httpGetToBuffer(const char* url, char* body, size_t capacity){
  esp_http_client_config_t cfg{};
  cfg.url=url;
  cfg.timeout_ms=8000;
  cfg.buffer_size=2048;
  cfg.buffer_size_tx=1024;
  cfg.crt_bundle_attach=esp_crt_bundle_attach;
  cfg.disable_auto_redirect=true;
  cfg.user_agent="Mozilla/5.0 (Windows NT 10.0; Win64; x64) DeskHub/1.0";
  auto client=esp_http_client_init(&cfg);
  if(!client) return false;
  size_t length=0;
  bool ok=false;
  if(esp_http_client_open(client,0)==ESP_OK){
    if(esp_http_client_fetch_headers(client)>=0 && esp_http_client_get_status_code(client)==200){
      while(length+1<capacity){
        int n=esp_http_client_read(client,body+length,int(capacity-1-length));
        if(n<=0) break;
        length+=size_t(n);
      }
      body[length]=0;
      ok=length>0 && esp_http_client_is_complete_data_received(client);
    }
    esp_http_client_close(client);
  }
  esp_http_client_cleanup(client);
  return ok;
}

static bool resolveEffectiveLocation(WeatherLocation& out, char* scratch, size_t cap){
  WeatherLocation cfg;
  {
    std::lock_guard<std::mutex> lock(locationGuard);
    cfg=configuredLocation;
  }
  if(!cfg.isAuto()){
    out=cfg;
    return true;
  }
  uint32_t nowMs=millis();
  {
    std::lock_guard<std::mutex> lock(locationGuard);
    if(!ipCachedLocation.isAuto() && ipCachedAt && nowMs-ipCachedAt<21600000u){
      out=ipCachedLocation;
      return true;
    }
  }
  if(httpGetToBuffer(ipCityUrl,scratch,cap)){
    WeatherLocation loc;
    if(parseIpLocation(scratch,loc)){
      {
        std::lock_guard<std::mutex> lock(locationGuard);
        ipCachedLocation=loc;
        ipCachedAt=nowMs?nowMs:1;
      }
      out=loc;
      return true;
    }
  }
  // If IP API transiently fails, reuse previous IP cache if available
  std::lock_guard<std::mutex> lock(locationGuard);
  if(!ipCachedLocation.isAuto()){
    out=ipCachedLocation;
    return true;
  }
  return false;
}

static bool download(Weather& result){
  constexpr size_t bufCap=28672;
  static char* body=nullptr;
  if(!body){
    body=static_cast<char*>(ps_malloc(bufCap));
    if(!body) body=static_cast<char*>(malloc(bufCap));
    if(!body) return false;
  }

  WeatherLocation loc;
  if(resolveEffectiveLocation(loc,body,bufCap)){
    char url[512]{};
    if(buildTencentUrl(loc,url,sizeof(url)) && httpGetToBuffer(url,body,bufCap)){
      if(parseTencent(body,time(nullptr),result,loc.display)) return true;
    }
  }

  // Automatic Open-Meteo fallback so the display never stays blank on Tencent outage
  if(httpGetToBuffer(forecastUrl,body,bufCap)){
    return parseOpenMeteo(body,time(nullptr),result,loc.display[0]?loc.display:nullptr);
  }
  return false;
}

// The microphone and display tasks never wait for DNS, SNTP or HTTPS.
inline void worker(void*){
  Weather last;
  bool wasConnected=false;
  while(!WiFi.isConnected()) vTaskDelay(pdMS_TO_TICKS(250));
  configTime(0,0,"ntp.aliyun.com","ntp.tencent.com","pool.ntp.org");
  Refresh refresh;
  uint8_t bootQuickRetries=0;
  for(;;){
    bool online=WiFi.isConnected();
    if(online && !wasConnected){
      std::lock_guard<std::mutex> lock(locationGuard);
      ipCachedAt=0; // refresh IP location after Wi-Fi reconnect
    }
    wasConnected=online;
    int64_t nowUtc=time(nullptr);
    bool clockReady=nowUtc>=epochStart;
    // Keep locationDirty pending until Wi-Fi is online and SNTP has synchronized time,
    // otherwise parseTencent/parseOpenMeteo reject nowUtc < epochStart and stall 15s.
    bool forced=(online && !paused.load() && clockReady) ? locationDirty.exchange(false) : false;
    if(forced) refresh.interval=0;
    if(online && !paused.load() && clockReady && (forced || refresh.due(millis(),online,nowUtc))){
      bool ok=download(last);
      if(!ok && last.measured==0 && bootQuickRetries<2){
        ++bootQuickRetries;
        vTaskDelay(pdMS_TO_TICKS(1500));
        continue;
      }
      if(ok) bootQuickRetries=0;
      last.failed=!ok;
      xQueueOverwrite(mailbox,&last);
      refresh.complete(millis(),ok);
    }
    uint32_t waitMs=paused.load()?5000u:(!clockReady || (online && last.measured==0 && !last.failed))?250u:1000u;
    vTaskDelay(pdMS_TO_TICKS(waitMs));
  }
}
inline void start(){
  loadLocationFromNvs();
  mailbox=xQueueCreate(1,sizeof(Weather));
  if(!mailbox || xTaskCreatePinnedToCore(worker,"weather",12288,nullptr,1,nullptr,0)!=pdPASS){
    configTime(0,0,"ntp.aliyun.com","ntp.tencent.com","pool.ntp.org");
    Serial.println("Weather task unavailable");
    if(mailbox){vQueueDelete(mailbox);mailbox=nullptr;}
  }
}
inline Weather snapshot(){
  Weather w;
  bool hasMailbox=mailbox!=nullptr;
  if(hasMailbox) xQueuePeek(mailbox,&w,0);
  if(!w.cityName[0]){
    WeatherLocation loc=currentLocation();
    if(loc.display[0]) WeatherLocation::copyClean(w.cityName,sizeof(w.cityName),loc.display);
  }
  // During initial boot grace window while Wi-Fi & SNTP connect, keep failed=false
  // so the screen shows "正在更新天气" instead of flashing "天气暂不可用".
  constexpr uint32_t bootGraceMs=15000;
  if(!WiFi.isConnected()){
    if(w.measured>0 || millis()>=bootGraceMs) w.failed=true;
  }else if(!hasMailbox && millis()>=bootGraceMs){
    w.failed=true;
  }
  return w;
}
}
