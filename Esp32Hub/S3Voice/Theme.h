#pragma once
#include <stdint.h>

namespace deviceui {
enum class Theme : uint8_t { Night, Mountain, White, Dial };
constexpr Theme themeFrom(unsigned v){
  return v<=unsigned(Theme::Dial)?Theme(v):Theme::Night;
}
constexpr const char* themeName(Theme t){
  return t==Theme::Mountain?"山水":t==Theme::White?"纯白":t==Theme::Dial?"圆盘":"夜间";
}
constexpr bool light(Theme t){return t!=Theme::Dial;}
constexpr bool dark(Theme t){return t==Theme::Night || t==Theme::Dial;}
// Use a separate one-byte NVS blob, never extend display1 or the settings packet.
template<typename Store> Theme readTheme(Store& store){
  uint8_t raw=0;
  return store.getBytesLength("theme1")==1 && store.getBytes("theme1",&raw,1)==1
    ?themeFrom(raw):Theme::Night;
}
template<typename Store> bool writeTheme(Store& store,Theme choice){
  uint8_t raw=uint8_t(choice);
  return themeFrom(raw)==choice && store.putBytes("theme1",&raw,1)==1;
}
// Shared safe area for the day pages (480x480 with rounded corners).
struct DayLayout {
  static constexpr int left=36,right=480-left,width=right-left;
  static constexpr int heading=46,rule=78,footer=424;
  static constexpr int pitch(int columns){return width/columns;}
  static constexpr int center(int i,int columns){return left+pitch(columns)*i+pitch(columns)/2;}
  static constexpr int column(int x,int columns){return x<left || x>=right?-1:(x-left)/pitch(columns);}
};
constexpr int sourceEnd(Theme t){return t==Theme::Mountain?437:t==Theme::Dial?390:462;}
// Circular back button coordinates (top-left on day themes, rim-inset on Dial).
constexpr int nightBackX=136,nightBackY=68;
constexpr bool headerBackHit(Theme t,int x,int y){
  if(light(t)) return x<98 && y<82;
  return x>=100 && x<172 && y>=32 && y<96;
}
constexpr int themeButtonX(Theme t){return light(t)?406:330;}
constexpr int themeButtonY(Theme t){return light(t)?46:nightBackY;}
// 2x2 visual theme grid geometry
constexpr int themeGridPad(Theme t){return light(t)?36:74;}
constexpr int themeGridTop(Theme t){return light(t)?96:104;}
constexpr int themeGridGap(Theme t){return light(t)?14:12;}
constexpr int themeGridCardW(Theme t){return (480-2*themeGridPad(t)-themeGridGap(t))/2;}
constexpr int themeGridCardH(Theme t){return light(t)?152:124;}
constexpr int themeRow(int i){return 132+74*i;}
// Grouped main-menu cards: 3 rows + gap + 3 rows
constexpr int menuPad(Theme t){return light(t)?34:76;}
constexpr int menuGroup1Y(Theme t){return light(t)?88:94;}
constexpr int menuRowH(Theme t){return light(t)?56:46;}
constexpr int menuGroupGap(Theme t){return light(t)?14:10;}
constexpr int menuGroup2Y(Theme t){return menuGroup1Y(t)+3*menuRowH(t)+menuGroupGap(t);}
constexpr int menuStep(Theme t){return menuRowH(t);}
constexpr int menuCenter(Theme t,int row){
  return row<3 ? menuGroup1Y(t)+row*menuRowH(t)+menuRowH(t)/2
               : menuGroup2Y(t)+(row-3)*menuRowH(t)+menuRowH(t)/2;
}
}
