#pragma once
#include "DirectProfile.h"
#include <Preferences.h>
#include <mbedtls/platform_util.h>
#include <memory>

namespace direct {
// Slot zero is the existing installation. Never copy or rewrite it on upgrade.
// The selector commits the available slots and the most recent pairing together.
struct Selection {
  uint8_t slot=0, dual=0, key[32]{};
  ~Selection(){mbedtls_platform_zeroize(key,sizeof(key));}
  bool read(Preferences& p){
    return !p.isKey("aiSelect") || (p.getBytes("aiSelect",this,sizeof(*this))==sizeof(*this) &&
      slot<=1 && dual<=1 && (dual || !slot));
  }
  bool commit(Preferences& p){return p.putBytes("aiSelect",this,sizeof(*this))==sizeof(*this);}
  const char* name() const {return slot?"assistant2":"assistant1";}
};
struct Credentials {
  uint8_t bytes[profileLimit];
  size_t size=0;
  Profile view;
  void clear(){
    mbedtls_platform_zeroize(bytes,sizeof(bytes));
    size=0;
    view={};
  }
  ~Credentials(){clear();}
  bool read(Preferences& p,const Selection& selected){
    const char* name=selected.name();
    size=p.getBytesLength(name);
    return size && size<=sizeof(bytes) && p.getBytes(name,bytes,size)==size && view.parse(bytes,size);
  }
  bool load(){
    Preferences p;
    Selection selected;
    return p.begin("s3voice",true) && selected.read(p) && read(p,selected);
  }
  bool save(deviceui::State& s,const uint8_t* switchKey){
    Preferences p;
    Selection selected;
    if(!view.parse(bytes,size) || !p.begin("s3voice",false) || !selected.read(p)) return false;
    uint8_t kind=view.isHub()?1:2;
    if(s.profileKind && s.profileKind!=kind){
      selected.slot^=1;
      selected.dual=1;
    }else if(!s.profileKind && p.isKey(selected.name())) return false;
    memcpy(selected.key,switchKey,sizeof(selected.key));
    if(p.putBytes(selected.name(),bytes,size)!=size || !selected.commit(p)) return false;
    s.dualProfile=selected.dual;
    return true;
  }
};
inline void applyProfileState(deviceui::State& s,const Profile* p){
  if(!p || !p->endpoint){
    s.dualProfile=false;
    s.provisioned=false;
    s.profileKind=0;
    s.profileHost[0]=0;
  }else{
    s.provisioned=true;
    s.profileKind=p->isHub()?1:2;
    extractHost(p->endpoint,s.profileHost,sizeof(s.profileHost));
  }
  s.profileDirty=true;
}
inline void initialize(deviceui::State& s){
  Preferences p;
  Selection selected;
  applyProfileState(s,nullptr);
  if(!p.begin("s3voice",true)) return;
  if(!selected.read(p) || !p.isKey(selected.name())){
    s.provisioned=p.isKey("assistant1") || p.isKey("assistant2") || p.isKey("aiSelect");
    return;
  }
  std::unique_ptr<Credentials> cred(new(std::nothrow) Credentials);
  if(!cred || !cred->read(p,selected)){s.provisioned=true;return;}
  applyProfileState(s,&cred->view);
  if(selected.dual){
    selected.slot^=1;
    s.dualProfile=cred->read(p,selected) && (cred->view.isHub()!=(s.profileKind==1));
  }
}
inline bool switchProfile(deviceui::State& s){
  if(!s.dualProfile || !s.profileKind) return false;
  Preferences p;
  Selection selected;
  if(!p.begin("s3voice",false) || !selected.read(p) || !selected.dual) return false;
  selected.slot^=1;
  std::unique_ptr<Credentials> cred(new(std::nothrow) Credentials);
  if(!cred || !cred->read(p,selected) || cred->view.isHub()==(s.profileKind==1) || !selected.commit(p)) return false;
  applyProfileState(s,&cred->view);
  return true;
}
inline bool erase(){
  Preferences p;
  if(!p.begin("s3voice",false)) return false;
  for(auto name:{"assistant2","assistant1","aiSelect"})
    if(p.isKey(name) && !p.remove(name)) return false;
  return true;
}
}
