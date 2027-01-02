#pragma once
#include <Preferences.h>
#include <WiFi.h>
#include <WebServer.h>
#include <esp_random.h>
#include "Screen.h"
#include "BoardMotion.h"

struct Settings {
  char ssid[33]{};
  char password[65]{};
  char host[16]{};
  uint16_t port=8765;
  uint8_t gain=8; // 24 dB
};

namespace portal {
bool saveNetwork(const Settings& s){
  Preferences prefs;
  return prefs.begin("s3voice",false) && prefs.putBytes("settings1",&s,sizeof(s))==sizeof(s);
}
bool saveOptions(const deviceui::Options& options){
  Preferences prefs;
  return prefs.begin("s3voice",false) && prefs.putBytes("display1",&options,sizeof(options))==sizeof(options);
}
bool saveSchedule(const deviceui::SleepSchedule& schedule){
  Preferences prefs;
  return schedule.valid() && prefs.begin("s3voice",false) &&
         prefs.putBytes("sleep1",&schedule,sizeof(schedule))==sizeof(schedule);
}
bool request(){
  Preferences prefs;
  return prefs.begin("s3voice",false) && prefs.putBool("hotspot",true)==1;
}
bool consumeRequest(){
  Preferences prefs;
  return prefs.begin("s3voice",false) && prefs.getBool("hotspot",false) && prefs.remove("hotspot");
}
// Keep the original network record byte-for-byte compatible with existing boards.
bool saveStyle(waves::Style style) {
  Preferences prefs;
  return prefs.begin("s3voice",false) && prefs.putUChar("wave",uint8_t(style))==1;
}
bool load(Settings& s) {
  Preferences prefs;
  if (!prefs.begin("s3voice",true)) return false;
  screen::controls.ui.theme=deviceui::readTheme(prefs);
  screen::controls.ui.pcEnabled=prefs.getBool("pcAuto",true);
  screen::style=waves::valid(prefs.getUChar("wave",waves::defaultStyle));
  deviceui::Options options;
  if(prefs.getBytes("display1",&options,sizeof(options))==sizeof(options) && options.valid())
    screen::controls.ui.opts=options;
  deviceui::SleepSchedule schedule;
  if(prefs.getBytes("sleep1",&schedule,sizeof(schedule))==sizeof(schedule) && schedule.valid())
    screen::controls.ui.schedule=schedule;
  Settings saved;
  if(prefs.getBytes("settings1",&saved,sizeof(saved))!=sizeof(saved)) return false;
  if(saved.gain<6 || saved.gain>12 || saved.gain%2) saved.gain=8;
  s=saved;
  return s.ssid[0];
}
static const char form[] PROGMEM = R"PAGE(<!doctype html><html lang="zh-CN"><meta charset=utf-8>
<meta name=viewport content="width=device-width,initial-scale=1"><title>S3 语音输入</title>
<style>body{background:#10181e;color:#eefaff;font:16px/1.5 system-ui;margin:6vh auto;padding:0 24px;max-width:410px}
h1{font-size:26px}label{display:block;margin-top:16px}small{color:#9ebac7}input,select,button{display:block;box-sizing:border-box;width:100%;padding:12px;border-radius:10px;border:1px solid #38515c;background:#19272f;color:white;margin-top:5px;font:inherit}button{background:#63efd2;color:#08241f;font-weight:bold;margin:24px 0}</style>
<h1>S3 无线语音输入</h1><small>连接 2.4 GHz Wi-Fi 即可使用天气。需要同步电脑时，再填写 DeskHub 的地址和端口。</small>
<form method=post action=/save>
<label>声纹样式<select name=wave>
<option value=0>九柱</option><option value=1>流光</option><option value=2>点阵</option>
<option value=3>回声</option><option value=4>声线</option></select></label>
<small>左右滑动切换面板，时钟首页右滑进入设置。天气和 AI 支持轻点和上下滑动。监控总览点哪项看哪项，上滑从 CPU 开始。详情左右滑动翻项，CPU 页下滑或轻点任意详情页返回。声纹样式可在设置 → 更多设置中选择。配网期间按 IO18 返回，5 分钟后热点自动关闭。</small>
@ONLY@
<label>Wi-Fi 名称<input name=ssid required maxlength=32 autocapitalize=off></label>
<label>Wi-Fi 密码<input name=pw type=password maxlength=63 autocomplete=off placeholder="开放网络留空"></label>
<label>电脑 IPv4 地址（可选）<input name=ip value="@HOST@" inputmode=decimal></label>
<label>监听端口<input name=port value="@PORT@" type=number min=1 max=65535 required></label>
<label>麦克风增益<select name=gain><option value=6>18 dB · 近距离</option><option value=8>24 dB · 常规</option><option value=10>30 dB · 较远</option><option value=12>34.5 dB · 轻声</option></select></label>
<button>保存并重启</button></form><small>配置仅保存在本机。重启后热点会断开，手机请切回原网络。</small></html>)PAGE";

void run(const Settings& old) {
  WiFi.mode(WIFI_AP);
  char name[24],pass[13];
  snprintf(name,sizeof(name),"S3Voice-%04X",unsigned(ESP.getEfuseMac() & 0xffff));
  constexpr char alphabet[]="ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
  for (int i=0;i<12;++i) pass[i]=alphabet[esp_random()%32];
  pass[12]=0;
  if (!WiFi.softAP(name,pass,1,0,1)) {
    screen::text(210,"AP ERROR",5,screen::red);
    delay(5000);
    ESP.restart();
  }
  if(screen::spare.begin(GFX_SKIP_OUTPUT_BEGIN)) screen::spare.setTextWrap(false);
  screen::setupPage(name,pass);
  WebServer server(80);
  bool saved=false;
  server.on("/",HTTP_GET,[&](){
    String page(form);
    page.replace("@HOST@",old.host);
    page.replace("@PORT@",String(old.port));
    page.replace("@ONLY@",old.ssid[0] ?
      "<button formaction=/wave formnovalidate>仅保存声纹并重启</button>":"");
    String choice=String(unsigned(screen::style));
    page.replace("value="+choice+">","value="+choice+" selected>");
    String mark="value="+String(old.gain)+">";
    page.replace(mark, "value="+String(old.gain)+" selected>");
    server.sendHeader("Cache-Control","no-store");
    server.send(200,"text/html; charset=utf-8",page);
  });
  auto validWave=[&](){
    String value=server.arg("wave");
    return value.length()==1 && value[0]>='0' && value[0]<'0'+waves::Count;
  };
  server.on("/wave",HTTP_POST,[&](){
    if(!old.ssid[0] || !validWave()){
      server.send(400,"text/plain; charset=utf-8","请先完成配网并选择有效样式。");
      return;
    }
    saved=saveStyle(waves::Style(server.arg("wave").toInt()));
    server.send(saved?200:500,"text/plain; charset=utf-8",
                saved?"声纹已保存，原网络配置不变，设备正在重启。":"写入失败，请重试。");
  });
  server.on("/save",HTTP_POST,[&](){
    String ssid=server.arg("ssid"), pw=server.arg("pw"), host=server.arg("ip");
    String port=server.arg("port");
    long n=port.toInt(), gain=server.arg("gain").toInt();
    IPAddress ip;
    if (!validWave() || !ssid.length() || ssid.length()>32 || (pw.length() && pw.length()<8) || pw.length()>63 ||
        (host.length() && (host.length()>15 || !ip.fromString(host) || ip.type()!=IPv4 || !ip[0] || ip[0]>=224 || ip[0]==127)) ||
        n<1 || n>65535 || port!=String(n) || !(gain==6 || gain==8 || gain==10 || gain==12)) {
      server.send(400,"text/plain; charset=utf-8","请返回检查 Wi-Fi 名称、密码、电脑 IPv4 地址和端口。");
      return;
    }
    Settings next;
    ssid.toCharArray(next.ssid,sizeof(next.ssid));
    pw.toCharArray(next.password,sizeof(next.password));
    if(host.length()) ip.toString().toCharArray(next.host,sizeof(next.host));
    next.port=n;
    next.gain=gain;
    Preferences prefs;
    saved=prefs.begin("s3voice",false) && prefs.putUChar("wave",server.arg("wave").toInt())==1 &&
          prefs.putBytes("settings1",&next,sizeof(next))==sizeof(next);
    server.send(saved?200:500,"text/plain; charset=utf-8",
                saved?"已保存。设备正在重启，请切回原 Wi-Fi。":"写入失败，请重试。");
  });
  server.begin();
  uint32_t began=millis();
  bool released=false;
  while (!saved) {
    server.handleClient();
    if(digitalRead(18)==HIGH) released=true;
    else if(released && millis()-began>600) break;
    if(millis()-began>300000) break;
    if(screen::spare.getFramebuffer() && screen::controls.ui.opts.rotate && motion::poll(millis())){
      screen::rotation=motion::orientation.current;
      screen::setupPage(name,pass);
    }
    delay(3);
  }
  delay(800);
  ESP.restart();
}
}
