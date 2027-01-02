#pragma once
#include "WavePanel.h"

namespace desk {
inline void arrow(uint16_t* pixels,int x,int y,bool right,uint16_t color,int radius=7){
  for(int i=-radius;i<=radius;i++){
    int dx=(right?1:-1)*(radius/2-waves::absolute(i));
    auto p=pixels+(y+i)*480+x+dx;
    p[-1]=p[0]=p[1]=color;
  }
}

// Shared clock geometry. Panels can override the default dim teal.
constexpr uint16_t rimColor=0x11a8;
namespace accents {
constexpr uint16_t mint=0x67f9, blue=0x65bf, lilac=0xc43f;
}
// Match the clock rim's brightness while retaining each accent's hue.
inline uint16_t themedRimColor(uint16_t accent){
  const int level=accent==accents::mint?56:accent==accents::lilac?80:72;
  return waves::shade(accent,level);
}
inline void drawRim(uint16_t* pixels,uint16_t color=rimColor){
  // Smooth both edges of the rim with a one-pixel coverage ramp.
  // Only touch the narrow band, using symmetry to draw four quadrants.
  int x0=230;
  for(int y=0;y<=230;y++){
    while(x0*x0+y*y>230*230) --x0;
    for(int x=x0;x>=0 && x*x+y*y>=226*226;--x){
      int edge=waves::absolute(x*x+y*y-228*228);
      int alpha=256*(2*456-edge)/456;
      if(alpha<=0) continue;
      auto shade=alpha>=256?color:waves::shade(color,alpha);
      for(int sy=-1;sy<=1;sy+=2){
        int center=(240+sy*y)*480+240;
        pixels[center-x]=pixels[center+x]=shade;
      }
    }
  }
}
}
