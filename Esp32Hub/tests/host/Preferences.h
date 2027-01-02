#pragma once
#include <map>
#include <string>
#include <vector>

// Host-side NVS double. A failed put leaves the previous value intact.
struct Preferences {
  inline static std::map<std::string,std::vector<uint8_t>> items;
  inline static std::string fail;
  bool begin(const char*,bool){return true;}
  bool isKey(const char* name){return items.count(name)!=0;}
  size_t getBytesLength(const char* name){return isKey(name)?items.at(name).size():0;}
  size_t getBytes(const char* name,void* out,size_t cap){
    auto n=getBytesLength(name);
    if(!n || n>cap) return 0;
    memcpy(out,items.at(name).data(),n);
    return n;
  }
  size_t putBytes(const char* name,const void* data,size_t n){
    if(name==fail) return 0;
    auto p=static_cast<const uint8_t*>(data);
    items[name].assign(p,p+n);
    return n;
  }
  bool getBool(const char* name,bool fallback){return isKey(name)?items.at(name)[0]!=0:fallback;}
  size_t putBool(const char* name,bool value){return putBytes(name,&value,1);}
  bool remove(const char* name){return items.erase(name)!=0;}
};
