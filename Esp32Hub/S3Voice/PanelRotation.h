#pragma once
#include <stdint.h>

namespace desk {
enum class Rotation : uint8_t { Upright, Right, Inverted, Left };

// In the Waveshare 05_LVGL_Widgets example (+Y, +X, -Y, -X) correspond
// to LVGL 8 rotations (NONE, 270, 180, 90). Here Right is clockwise.
class Orientation {
  Rotation candidate=Rotation::Upright;
  uint32_t since=0,last=0;
public:
  Rotation current=Rotation::Upright;
  void cancel(){ candidate=current; }
  bool sample(uint32_t now,float x,float y,float z){
    float norm=x*x+y*y+z*z;
    float ax=x<0?-x:x, ay=y<0?-y:y;
    Rotation next=current;
    // Ignore shocks, near-flat positions and the diagonal between two axes.
    if(norm>=0.64f && norm<=1.44f){
      if(ax>=0.38f && ax>ay*1.35f) next=x>0?Rotation::Right:Rotation::Left;
      if(ay>=0.38f && ay>ax*1.35f) next=y>0?Rotation::Upright:Rotation::Inverted;
    }
    if(next!=candidate || now-last>120){
      candidate=next;
      since=now;
    }
    last=now;
    if(next==current || now-since<180) return false;
    current=next;
    return true;
  }
};

// Undo the pixel transform after the driver's fixed 0xA0 touch alignment.
inline void logicalPoint(Rotation rotation,int16_t& x,int16_t& y){
  int16_t u=x,v=y;
  switch(rotation){
    case Rotation::Right: x=v; y=479-u; break;
    case Rotation::Inverted: x=479-u; y=479-v; break;
    case Rotation::Left: x=479-v; y=u; break;
    default: break;
  }
}

// CO5300's setRotation only flips axes. Transpose short strips at the
// display boundary so partial voice updates and slides use logical rows.
// Called exclusively by the display task (or the startup portal before it).
template<class Display>
void sendRows(Display& lcd,Rotation rotation,int y,uint16_t* src,int rows){
  constexpr int side=480, block=8;
  if(rotation==Rotation::Upright){
    lcd.draw16bitRGBBitmap(0,y,src,side,rows);
    return;
  }
  static uint16_t strip[block*side];
  while(rows>0){
    const int n=rows<block?rows:block;
    if(rotation==Rotation::Inverted){
      for(int i=0;i<n*side;i++) strip[n*side-1-i]=src[i];
      lcd.draw16bitRGBBitmap(0,side-y-n,strip,side,n);
    }else{
      const bool right=rotation==Rotation::Right;
      // Read consecutive pixels from PSRAM; write strided into internal RAM.
      for(int j=0;j<n;j++){
        const auto* row=src+j*side;
        if(right) for(int i=0;i<side;i++) strip[i*n+n-1-j]=row[i];
        else for(int i=0;i<side;i++) strip[(side-1-i)*n+j]=row[i];
      }
      lcd.draw16bitRGBBitmap(right?side-y-n:y,0,strip,n,side);
    }
    src+=side*n;
    rows-=n;
    y+=n;
  }
}
}
