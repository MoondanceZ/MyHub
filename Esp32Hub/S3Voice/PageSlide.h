#pragma once
#include <stdint.h>
#include <string.h>

namespace desk {
enum class Slide : uint8_t { None, Left, Right, Up, Down };

namespace slide {
constexpr int width=480, height=480, rows=8;
constexpr uint32_t duration=260;
static_assert(height%rows==0,"Only complete strips are sent to the LCD");
static_assert(width==height,"Both slide axes use the same travel distance");

// Start with the swipe's momentum and ease out. The elapsed time, not the
// number of SPI transfers, determines how far the page has moved.
inline int distance(uint32_t elapsed){
  if(elapsed>=duration) return width;
  // t + t² - t³ starts at the swipe speed and comes to rest without
  // jumping across the first part of the screen on a slow first frame.
  constexpr uint32_t scale=duration*duration;
  uint32_t smooth=elapsed*duration+elapsed*elapsed*(duration-elapsed)/duration;
  return int((width*smooth+scale/2)/scale);
}

// A vertical slide is two contiguous runs of full rows. Send them directly
// to the LCD without copying an intermediate frame.
struct Bands {
  uint16_t *top, *bottom;
  int split;
};
inline Bands bands(uint16_t* from,uint16_t* to,Slide direction,int offset){
  if(direction==Slide::Up) return {from+offset*width,to,height-offset};
  return {to+(height-offset)*width,from,offset};
}

// Each row is a window into the two adjacent horizontal pages. Both sources
// stay intact for the entire slide, including when a new reading arrives.
inline void compose(uint16_t* dest,const uint16_t* from,const uint16_t* to,
                    Slide direction,int offset){
  const bool left=direction==Slide::Left;
  const auto* first=left?from:to;
  const auto* second=left?to:from;
  const int skip=left?offset:width-offset;
  for(int y=0;y<rows;y++){
    memcpy(dest,first+skip,(width-skip)*sizeof(uint16_t));
    memcpy(dest+width-skip,second,skip*sizeof(uint16_t));
    first+=width;
    second+=width;
    dest+=width;
  }
}
}
}
