#pragma once
#include <stdint.h>
#include <string.h>
#include "WaveFont.h"
#include "WaveStyle.h"

// RGB565 software renderer shared by the S3 and the single-device simulator.
// No microphone, I2C, flash or network calls are made by this code.
namespace waves {
constexpr int width=480, height=480;
constexpr uint16_t white=0xffff, mint=0x87f8, coral=0xfb8d;
constexpr float pi=3.14159265f;
inline float sine(float a) {
  // Parabolic approximation, corrected at the quarter waves.
  a-=int(a/(2*pi))*(2*pi);
  if(a>pi) a-=2*pi;
  if(a< -pi) a+=2*pi;
  float x=1.27323954f*a-.40528473f*a*(a<0?-a:a);
  return x*(.775f+.225f*(x<0?-x:x));
}
inline int absolute(int n){return n<0?-n:n;}
inline uint16_t shade(uint16_t c,int k){
  // Eight fractional bits need more padding than RGB565 provides.
  return uint16_t(((((c&0xf800u)*k)>>8)&0xf800u) |
                  ((((c&0x07e0u)*k)>>8)&0x07e0u) | (((c&31u)*k)>>8));
}
inline uint16_t mix(uint16_t a,uint16_t b,int k){
  return shade(a,256-k)+shade(b,k);
}
class Panel {
  uint16_t* image=nullptr;
  struct Sample { uint32_t ms; float level; };
  Sample samples[20]{};
  int count=0;
  float at(uint32_t now,int delay) const {
    for(int i=0;i<count;i++){
      int age=int(now-samples[i].ms);
      if(age<delay) continue;
      if(!i) return samples[0].level;
      int before=int(now-samples[i-1].ms);
      float ratio=float(delay-before)/(age-before);
      return samples[i-1].level+(samples[i].level-samples[i-1].level)*ratio;
    }
    return 0;
  }
  void update(uint32_t now,uint32_t peak){
    if(count && now-samples[0].ms>500) count=0;
    // Approximate a four-octave logarithmic scale from 180 to 2880 so room
    // noise settles back to the gentle resting ripple while speech blooms wide.
    float target=0;
    if(peak>180){
      int octave=0;
      while(peak>=360 && octave<4){ peak>>=1; ++octave; }
      target=octave==4?1.f:(octave+(peak-180)/180.f)/4.f;
    }
    float last=count?samples[0].level:0;
    float dt=count?float(now-samples[0].ms):80.f;
    float tau=target>last?8.f:34.f;
    float value=last+(target-last)*dt/(dt+tau);
    if(count<20) ++count;
    for(int i=count-1;i>0;--i) samples[i]=samples[i-1];
    samples[0]={now,value<.02f?0.f:value};
  }
  void pixel(int x,int y,uint16_t ink){
    if(unsigned(x)<width && unsigned(y)<height) image[y*width+x]=ink;
  }
  void blend(int x,int y,uint16_t ink,int opacity){
    if(unsigned(x)>=width || unsigned(y)>=height || !opacity) return;
    uint16_t &dst=image[y*width+x];
    dst=mix(dst,ink,opacity);
  }
  // Antialias the two lightweight line patterns without an extra canvas.
  void hairline(int x,int y,int xx,int yy,uint16_t ink){
    const int dx=xx-x,dy=yy-y;
    if(absolute(dx)>=absolute(dy)){
      if(!dx){pixel(x,y,ink);return;}
      int step=dy*256/absolute(dx),fy=y*256;
      for(;x!=xx;x+=dx>0?1:-1,fy+=step){
        blend(x,fy>>8,ink,256-(fy&255));
        blend(x,(fy>>8)+1,ink,fy&255);
      }
    }else{
      int step=dx*256/absolute(dy),fx=x*256;
      for(;y!=yy;y+=dy>0?1:-1,fx+=step){
        blend(fx>>8,y,ink,256-(fx&255));
        blend((fx>>8)+1,y,ink,fx&255);
      }
    }
  }
  void disk(int x,int y,int r,uint16_t ink){
    for(int dy=-r;dy<r;dy++){
      int dx=r;
      while(dx>0 && (2*dx-1)*(2*dx-1)+(2*dy+1)*(2*dy+1)>4*r*r) --dx;
      for(int i=x-dx;i<x+dx;i++) pixel(i,y+dy,ink);
    }
  }
  void stroke(int x,int y,int xx,int yy,uint16_t ink,bool thick=false){
    int dx=absolute(xx-x),sx=x<xx?1:-1,dy=-absolute(yy-y),sy=y<yy?1:-1;
    int err=dx+dy;
    while(true){
      if(thick) disk(x,y,2,ink);
      else pixel(x,y,ink);
      if(x==xx && y==yy) break;
      int e=2*err;
      if(e>=dy){err+=dy;x+=sx;}
      if(e<=dx){err+=dx;y+=sy;}
    }
  }
  void glyph(int index,int cx,int cy){
    const int w=index<11?36:40, h=index<11?60:40;
    const uint8_t* p=glyphs+(index<11?1080*index:11880+800*(index-11));
    for(int y=cy-h/2;y<cy+h/2;y++)
      for(int x=cx-w/2;x<cx+w/2;x+=2){
        uint8_t a=*p++;
        if(a>>4) pixel(x,y,shade(white,(a>>4)*17+1));
        if(a&15) pixel(x+1,y,shade(white,(a&15)*17+1));
      }
  }
  void label(bool rec,unsigned seconds,int y){
    if(!rec){
      for(int i=0;i<4;i++) glyph(11+i,180+i*40,y);
      return;
    }
    unsigned minutes=seconds/60,div=10;
    int digits=2;
    while(minutes/div>=10 && div<100000000){div*=10;digits++;}
    int x=240-(digits+2)*18+10;
    for(;div;div/=10,x+=36) glyph((minutes/div)%10,x,y);
    glyph(10,x-10,y);
    glyph(seconds/10%6,x+16,y);
    glyph(seconds%10,x+52,y);
  }
  void bars(bool rec,uint32_t now,uint16_t accent){
    const int idle[]={42,90,134,74,178,96,124,68,42};
    const int span[]={236,196,160,118,72};
    const uint16_t inks[]={accent,white,0xf7be,0xdefb,0xb618};
    for(int i=0;i<9;i++){
      int d=absolute(i-4),x=84+i*39;
      const int resting=24+idle[i]/8;
      int half=(rec?resting+int(at(now,64*d)*(24+span[d]-resting)):idle[i])/2-12;
      disk(x,198-half,12,inks[d]);disk(x,198+half,12,inks[d]);
      for(int j=198-half;j<198+half;j++)
        for(int k=x-12;k<x+12;k++) pixel(k,j,inks[d]);
    }
  }
  void dots(bool rec,uint32_t now,int cy,uint16_t accent){
    const int idle[]={0,0,1,2,1,2,3,4,3,2,2,3,5,6,7,6,5,3,2,1,2,3,4,3,2,1,2,1,0};
    for(int i=0;i<29;i++){
      int d=absolute(14-i);
      float resting=idle[i]*.15f;
      int h=rec?int(resting+at(now,d*32)*(9.2f-.42f*d-resting)+.5f):idle[i];
      for(int j=-h;j<=h;j++) disk(240+int((i-14)*15.4f),cy+j*15,5,d<=5?accent:white);
    }
  }
  void silk(int cy,float v,float t,uint16_t accent){
    if(!v){stroke(0,cy,479,cy,accent);return;}
    for(int sheet=0;sheet<2;sheet++){
      int last[29]{};
      for(int x=0;x<=480;x+=2){
        float p=(x-240)*.012f+t+sheet*2.76f;
        float front=sine(p+.14f)*118;
        float back=sine((x-240)*.019f-t*.72f+sheet*2.42f+.65f)*57;
        float curl=sine(p+pi/2)*23;
        auto c=mix(white,accent,int(128+124*sine(x*.019f+sheet*pi)));
        for(int j=0;j<=28;j++){
          float u=j/28.f;
          int y=cy+int(v*(front+u*(back-front)+4*u*(1-u)*curl));
          if(x) hairline(x-2,last[j],x,y,shade(c,j==0||j==28?256:76+5*j));
          last[j]=y;
        }
      }
    }
  }
  void halo(int cy,float v,float t,uint16_t accent,bool rec){
    for(int j=0;j<=(v||rec?15:0);j++){
      float u=j/15.f;
      int px=0,py=0;
      for(int i=0;i<=200;i++){
        float a=i*(2*pi/200);
        float w3=sine(3*a+t+u*4.2f), w5=sine(5*a-t*1.7f-u*3.7f), w2=sine(2*a+u*3.6f+t);
        float r=rec
          ? 91+25*v+(3.5f+18.5f*v)*w3+(2.8f+15.5f*v)*w5+(1.8f+7.5f*v)*w2
          : 99+v*(29+16*w3+14*w5+7*w2);
        int x=240+int(r*sine(a+pi/2)), y=cy+int(r*sine(a));
        if(i)hairline(px,py,x,y,shade(mix(white,accent,int(128+122*sine(3*a))),145+int(110*sine(pi*u))));
        px=x;py=y;
      }
    }
    disk(240,cy,rec?10+int(v*9):11+int(v*4),accent);
  }
  void line(bool rec,uint32_t now,int cy,float t,uint16_t accent){
    const int idle[]={0,0,0,0,-4,20,-31,66,-58,22,-25,2,-12,43,-39,98,-85,39,-29,21,-6,2,0,0,0};
    int last=cy;
    for(int i=0;i<=410;i++){
      float u=i/410.f,y;
      if(rec){
        float taper=i<58?u*7:i>352?(1-u)*7:1;
        y=(.08f+1.17f*at(now,int((1-u)*448)))*taper*(.78f*sine(62*u-t*9)+.22f*sine(119*u-t*6));
      }else{
        float p=u*24;
        int j=i==410?23:int(p);
        float f=(1-sine((p-j)*pi+pi/2))*.5f;
        y=(idle[j]+f*(idle[j+1]-idle[j]))*.01f;
      }
      int next=cy-int(y*108);
      if(i)stroke(i+34,last,i+35,next,white,true);
      last=next;
    }
    disk(445,cy,8,accent);
  }
public:
  void attach(uint16_t* pixels){image=pixels;}
  uint16_t* framebuffer(){return image;}
  bool available() const {return image!=nullptr;}
  // Repaint the label only on transitions and whole-second changes.
  void draw(Style style,bool rec,unsigned seconds,uint32_t peak,uint32_t now,bool reset,bool full,bool showLabel=true){
    if(reset||!rec) count=0;
    if(rec) update(now,peak);
    int cy=rec?(style==Halo?202:198):210;
    const int top=full?0:style==Halo?24:style==Bars?60:46;
    const int end=full?height:style==Halo?374:style==Bars?334:350;
    memset(image+top*width,0,(end-top)*width*sizeof(uint16_t));
    uint16_t accent=rec?coral:mint;
    float v=rec?at(now,0):.78f;
    float t=rec?(now%62832)*.001f:0;
    switch(style){
      case Silk:silk(cy,rec ? .10f+.72f*v+.38f*at(now,128) : v,t*2,accent);break;
      case Dots:dots(rec,now,cy,accent);break;
      case Halo:halo(cy,v,t*.86f,accent,rec);break;
      case Line:line(rec,now,cy,t,accent);break;
      default:bars(rec,now,accent);break;
    }
    if(full && showLabel) label(rec,seconds,style==Bars?(rec?366:350):406);
    first=top;rows=end-top;
  }
  int first=0,rows=0;
  uint16_t* region(){return image+first*width;}
};
}
