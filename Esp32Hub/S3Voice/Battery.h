#pragma once
#include <stdint.h>

namespace desk {
// Type 11, version 1. Bits 0..6 hold 0..100, bit 7 indicates charging.
// Absent and unknown must never be interpreted as an empty or full battery.
struct Battery {
  static constexpr uint8_t absent=254, unknown=255;
  uint8_t raw=unknown;
  bool valid() const {return (raw&127)<=100;}
  unsigned percent() const {return raw&127;}
  bool charging() const {return valid() && (raw&128);}
  uint16_t color() const {
    if(!valid()) return 0x9d57;
    if(charging()) return 0x67f9;
    return percent()<=10?0xfb4a:percent()<=20?0xfe49:0xaff6;
  }

  // A 32 x 18 icon. Keep the charge level visible even with the bolt.
  void icon(uint16_t* pixels,int x,int cy,uint16_t foreground=0,uint16_t background=0) const {
    if(!valid()) return;
    auto ink=foreground?foreground:color();
    for(int y=-9;y<9;y++){
      int row=y<0?-y-1:y;
      int pad=row==8?2:row==7?1:0;
      for(int i=pad;i<29-pad;i++){
        bool edge=row>=7 || i<2 || i>=27 || (row==6 && (i==2 || i==26));
        bool fill=row<5 && i>=4 && i<4+int((percent()*21+50)/100);
        pixels[(cy+y)*480+x+i]=edge || fill?ink:background;
      }
      if(row<4) for(int i=30;i<32;i++) pixels[(cy+y)*480+x+i]=ink;
    }
    if(charging()){
      // Dark cutout with a bright centre, readable against either part of the fill.
      for(int pass=0;pass<2;pass++) for(int j=0;j<14;j++){
        int a=j<7?16-j:13-(j-7)/4, b=j<7?17-j/3:19-(j-7);
        for(int i=a-1+pass;i<=b+1-pass;i++)
          pixels[(cy-7+j)*480+x+i]=pass?0xff4a:background;
      }
    }
  }
};
}
