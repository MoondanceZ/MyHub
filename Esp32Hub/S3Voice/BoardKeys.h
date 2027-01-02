#pragma once
#include "VoiceProtocol.h"
#include "Battery.h"
#ifdef ARDUINO
#include <Arduino.h>
#include <Wire.h>
#include <atomic>
#include <esp_timer.h>
#endif

namespace boardKeys {
// Key2 is also the download strap. Require a stable release after startup
// and emit a long press once, suppressing home on release.
class BootKey {
  voice::Key key;
  uint32_t pressed=0;
public:
  bool held=false, launch=false;
  bool sample(bool down,uint32_t now){
    auto edge=key.poll(down,now);
    if(edge==voice::Key::Press){pressed=now;held=true;}
    if(edge==voice::Key::Release) held=false;
    if(held && down && now-pressed>=800){held=false;launch=true;}
    return edge==voice::Key::Release && now-pressed<800;
  }
};

// Key1 goes to PWRON on the AXP2101, not an ESP32 GPIO. The PMU latches
// short presses in INTSTS2. Never clear other IRQs or change power rails,
// battery settings, or the hardware long-press action.
class PowerKey {
  static constexpr uint8_t chip=0x03, enable=0x41, status=0x49, shortPress=1u<<3;
  uint32_t last=0;
  bool ready=false;
public:
  template<class Bus> bool begin(Bus& bus,uint32_t now){
    last=now;
    ready=false;
    if(bus.readReg(chip)!=0x4a) return false;
    int mask=bus.readReg(enable);
    if(mask<0 || (!(mask&shortPress) && !bus.writeReg(enable,uint8_t(mask|shortPress)))) return false;
    // Discard the press that powered up the board.
    ready=bus.writeReg(status,shortPress);
    return ready;
  }
  template<class Bus> bool poll(Bus& bus,uint32_t now,uint32_t intervalMs=50){
    if(!ready){
      if(now-last>=3000) begin(bus,now);
      return false;
    }
    if(now-last<intervalMs) return false;
    last=now;
    int flags=bus.readReg(status);
    if(flags<0){ready=false;return false;}
    // Acknowledge before toggling, so a failed transaction cannot repeat it.
    return (flags&shortPress) && bus.writeReg(status,shortPress);
  }
};

// Read battery state and optionally set the constant-current charge limit (reg 0x62)
// without touching power rails, termination voltage or hardware long-press settings.
class BatteryMeter {
  uint32_t last=0;
  bool sampled=false;
public:
  template<class Bus> static bool setChargeCurrent(Bus& bus,uint8_t code){
    if(code>0x1f || bus.readReg(0x03)!=0x4a) return false;
    int cur=bus.readReg(0x62);
    if(cur<0) return false;
    uint8_t next=uint8_t((cur&~0x1f)|code);
    if(uint8_t(cur)==next) return true;
    return bus.writeReg(0x62,next) && bus.readReg(0x62)==int(next);
  }
  template<class Bus> static desk::Battery read(Bus& bus){
    if(bus.readReg(0x03)!=0x4a) return {};
    int status=bus.readReg(0x00);
    if(status<0) return {};
    if(!(status&8)) return {desk::Battery::absent};
    int mode=bus.readReg(0x01), percent=bus.readReg(0xa4);
    if(mode<0 || percent<0 || percent>100) return {};
    return {uint8_t(percent | ((mode>>5)==1?128:0))};
  }
  template<class Bus> bool poll(Bus& bus,uint32_t now,desk::Battery& value,uint32_t intervalMs=5000){
    if(sampled && now-last<intervalMs) return false;
    sampled=true;
    last=now;
    auto next=read(bus);
    if(value.raw==next.raw) return false;
    value=next;
    return true;
  }
};

#ifdef ARDUINO
struct PmuBus {
  static constexpr uint8_t address=0x34;
  int readReg(uint8_t reg){
    Wire.beginTransmission(address);
    Wire.write(reg);
    if(Wire.endTransmission(false)!=0 || Wire.requestFrom(address,size_t(1))!=1) return -1;
    return Wire.read();
  }
  bool writeReg(uint8_t reg,uint8_t value){
    Wire.beginTransmission(address);
    Wire.write(reg);
    Wire.write(value);
    return Wire.endTransmission()==0;
  }
};
static PmuBus pmu;
static PowerKey power;
static BatteryMeter meter;
static constexpr int bootPin=0;
static esp_timer_handle_t bootTimer=nullptr;
static std::atomic<bool> homeRequested{false}, launchRequested{false};

// The main task can be in a blocking TCP connect when BOOT is tapped.
// The timer task only samples GPIO0. All I2C and UI work stays in loop().
inline void sampleBoot(void*){
  static BootKey boot;
  if(boot.sample(digitalRead(bootPin)==LOW,millis())) homeRequested.store(true);
  if(boot.launch){boot.launch=false;launchRequested.store(true);}
}
inline void setBootTimer(bool active){
  if(!bootTimer) return;
  if(active) esp_timer_start_periodic(bootTimer,10000);
  else esp_timer_stop(bootTimer);
}
inline void begin(){
  pinMode(bootPin,INPUT_PULLUP);
  esp_timer_create_args_t args{};
  args.callback=sampleBoot;
  args.name="boot-key";
  args.skip_unhandled_events=true;
  if(esp_timer_create(&args,&bootTimer)!=ESP_OK || esp_timer_start_periodic(bootTimer,10000)!=ESP_OK){
    bootTimer=nullptr;
    Serial.println("BOOT key timer unavailable");
  }
  if(!power.begin(pmu,millis())) Serial.println("PWR key unavailable, retrying");
  else {
    BatteryMeter::setChargeCurrent(pmu,0x09); // 300 mA CC (safe 0.5C boost over 200 mA default)
    Serial.printf("AXP2101 regs: st0=0x%02x st1=0x%02x vbus=0x%02x pre=0x%02x ichg=0x%02x term=0x%02x cv=0x%02x soc=%d\n",
      pmu.readReg(0x00),pmu.readReg(0x01),pmu.readReg(0x16),pmu.readReg(0x61),
      pmu.readReg(0x62),pmu.readReg(0x63),pmu.readReg(0x64),pmu.readReg(0xa4));
  }
}
#endif
}
