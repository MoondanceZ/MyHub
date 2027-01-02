#pragma once
#include <stdint.h>
#include <string.h>
#include "pin_config.h"
#include <font/glcdfont.h>

// Stand-ins for the small subset of Arduino APIs used by Screen.h.
struct String {
  const char* value;
  const char* c_str() const { return value; }
};
struct { void printf(const char*, unsigned) {} } Serial;
struct Arduino_ESP32QSPI {
  Arduino_ESP32QSPI(int,int,int,int,int,int) {}
  void writeC8D8(int,int) {}
};

static uint32_t pixels[LCD_WIDTH * LCD_HEIGHT];
inline uint32_t millis(){ return 0; }
struct Arduino_CO5300 {
  int x, y, size, color;
  Arduino_CO5300(Arduino_ESP32QSPI*,int,int,int,int,int,int,int,int) {}
  bool begin() { return true; }
  void setBrightness(int) {} // Panel dimming is simulated by CSS.
  void setTextWrap(bool) {}
  void setTextSize(int s) { size = s; }
  void setTextColor(int c) { color = c; }
  void setCursor(int a, int b) { x = a; y = b; }

  void fillRect(int a, int b, int w, int h, unsigned c) {
    unsigned rgba = 0xff000000 | ((c>>11)*255/31) |
        (((c>>5 & 63)*255/63)<<8) | (((c&31)*255/31)<<16);
    for (int j=b; j<b+h && j<LCD_HEIGHT; ++j)
      for (int i=a; i<a+w && i<LCD_WIDTH; ++i)
        if (i>=0 && j>=0) pixels[j*LCD_WIDTH+i] = rgba;
  }
  void fillScreen(unsigned c) { fillRect(0,0,LCD_WIDTH,LCD_HEIGHT,c); }
  void draw16bitRGBBitmap(int x,int y,uint16_t* src,int w,int h){
    for(int row=0;row<h;++row)
      for(int col=0;col<w;++col) fillRect(x+col,y+row,1,1,*src++);
  }
  void fillRoundRect(int a,int b,int w,int h,int r,unsigned c) {
    for (int j=0; j<h; ++j) {
      int dy = 2*r-1-2*(j<h/2 ? j : h-1-j);
      int margin = 0;
      if (dy>0) {
        int dx = 2*r-1;
        while (dx*dx + dy*dy > 4*r*r) { ++margin; dx-=2; }
      }
      fillRect(a+margin,b+j,w-2*margin,1,c);
    }
  }
  void drawRoundRect(int a,int b,int w,int h,int r,unsigned c) {
    // Keep the already drawn microphone inside the one-pixel outline.
    for (int j=0;j<h;++j) for(int i=0;i<w;++i) {
      int dx = 2*r-1-2*(i<w/2 ? i : w-1-i);
      int dy = 2*r-1-2*(j<h/2 ? j : h-1-j);
      int d = (dx>0 ? dx*dx : 0) + (dy>0 ? dy*dy : 0);
      if (d<=4*r*r && d>4*(r-1)*(r-1)) fillRect(a+i,b+j,1,1,c);
    }
  }
  void print(const char* s) {
    for (;*s;++s,x+=6*size)
      for (int i=0;i<5;++i)
        for (int j=0;j<8;++j)
          if (font[5*uint8_t(*s)+i] & (1<<j))
            fillRect(x+i*size,y+j*size,size,size,color);
  }
};

// Screen.h only formats an elapsed time, with a minimum of two digits per field.
inline void snprintf(char* out, size_t, const char*, unsigned m, unsigned s) {
  unsigned div = 10;
  while (m/div >= 10) div *= 10;
  for (;div;div/=10) *out++ = '0'+m/div%10;
  *out++ = ':';
  *out++ = '0'+s/10;
  *out++ = '0'+s%10;
  *out = 0;
}

// Consume one queued View per browser paint, then exit the RTOS render loop.
// Each paint is a full redraw, so no persistent RTOS task is required.
using QueueHandle_t = int;
constexpr int pdPASS = 1;
#define xQueueCreate(...) 1
#define xTaskCreatePinnedToCore(...) pdPASS
static bool pending;
#define xQueueOverwrite(q, src) do { (void)(src); } while(false)
#define xQueueReceive(q, dst, timeout) ({ \
  if (!pending) return; \
  pending=false; *(dst)=currentView(); true; \
})
namespace screen { struct View; View currentView(); }
