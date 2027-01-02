#pragma once
#include "SettingsModel.h"

namespace deviceui {
// Type 7 is sent only by capable devices and their configured DeskHub.
// Big endian, version, request, result, revision, clock flag, 12 public bytes.
// Network configuration and credentials never enter this payload.
struct PublicSettings {
  uint8_t data[12]{};
  static unsigned read(const uint8_t* p){return (unsigned(p[0])<<8)|p[1];}
  static void write(uint8_t* p,unsigned n){p[0]=uint8_t(n>>8);p[1]=uint8_t(n);}
  static PublicSettings from(const State& s){
    auto& o=s.opts;
    PublicSettings v{{o.brightness,o.volume,o.timeout,o.rotate,o.wake,s.gain,s.wave,uint8_t(s.schedule.enabled)}};
    write(v.data+8,s.schedule.start);
    write(v.data+10,s.schedule.end);
    return v;
  }
  Options options() const {return {data[0],data[1],data[2],data[3],data[4]};}
  SleepSchedule schedule() const {return {uint16_t(read(data+8)),uint16_t(read(data+10)),data[7]};}
  bool valid() const {
    return options().valid() && data[5]>=6 && data[5]<=12 && !(data[5]%2) && data[6]<waves::Count && schedule().valid();
  }
  void restore(State& s) const {s.opts=options();s.gain=data[5];s.wave=waves::valid(data[6]);s.schedule=schedule();}
  enum Group { Same, Display, Gain, Style, Plan, Invalid };
  Group difference(const PublicSettings& old) const {
    if(!valid()) return Invalid;
    Group result=Same;
    for(int i=0;i<12;i++) if(data[i]!=old.data[i]){
      Group g=i<5?Display:i==5?Gain:i==6?Style:Plan;
      if(result!=Same && g!=result) return Invalid;
      result=g;
    }
    return result;
  }
};
struct SettingsSync {
  enum Result : uint8_t { Ok, Busy, Stale, Invalid, Storage, Hardware };
  static constexpr int size=19;
  uint8_t report[size]{};
  uint16_t revision=0;
  bool refresh(const PublicSettings& value,bool clock){
    if(revision && !memcmp(report+7,value.data,12) && report[6]==uint8_t(clock)) return false;
    if(!++revision) ++revision;
    report[0]=1;
    PublicSettings::write(report+4,revision);
    report[6]=clock;
    memcpy(report+7,value.data,12);
    return true;
  }
  // Type 7, command v2: request and revision as in v1, desired theme at 6,
  // expected current theme at 7. Never interpret these bytes as public settings.
  template<class Save> Result applyTheme(const uint8_t* command, bool busy, Theme current, Save save) const {
    if(command[0]!=2 || !PublicSettings::read(command+1) || command[3] || command[6]>3 || command[7]>3) return Invalid;
    for(int i=8;i<size;i++) if(command[i]) return Invalid;
    if(busy) return Busy;
    if(!revision || PublicSettings::read(command+4)!=revision || command[7]!=uint8_t(current)) return Stale;
    if(command[6]==command[7]) return Ok;
    return save(Theme(command[6]))?Ok:Storage;
  }
  template<class Save> Result apply(const uint8_t* command,bool busy,Save save){
    if(command[0]!=1 || !PublicSettings::read(command+1) || command[3] || command[6]) return Invalid;
    if(busy) return Busy;
    if(!revision || PublicSettings::read(command+4)!=revision) return Stale;
    PublicSettings old,next;
    memcpy(old.data,report+7,12);
    memcpy(next.data,command+7,12);
    auto group=next.difference(old);
    if(group==PublicSettings::Invalid) return Invalid;
    return group==PublicSettings::Same?Ok:save(group,next);
  }
};
}
