#pragma once
#include <algorithm>
#include <cmath>
#include <cstring>
#include <initializer_list>
#include "Theme.h"
#include "PanelRim.h"

namespace daylightUI {
using deviceui::Theme;
using Color=uint16_t;
constexpr Color rgb(unsigned c){
  return Color((c>>8&0xf800)|(c>>5&0x7e0)|(c>>3&31));
}
constexpr Color ink=rgb(0x10383b), muted=rgb(0x476466), teal=rgb(0x00776c),
                orange=rgb(0xd75119), paper=rgb(0xfff9eb);
constexpr Color snow=0xffff,navy=rgb(0x132741),slate=rgb(0x50647e),rule=rgb(0xe1e8ef),
                blue=rgb(0x175ede),aqua=rgb(0x008974),sky=rgb(0x168ade),violet=rgb(0x804bdb);
struct Palette {
  Color text,sub,action,good,cool,secondary,rule,base;
  bool scenic;
};
constexpr Palette whitePage{navy,slate,blue,aqua,sky,violet,rule,snow,false};
constexpr Palette nightPage{rgb(0xf4f4f5),rgb(0x8e8e96),rgb(0x60a5fa),rgb(0x2cd4b0),
                            rgb(0x38bdf8),rgb(0xc4b5fd),rgb(0x27272d),0x0000,false};
constexpr Palette mountainPage{ink,muted,teal,rgb(0x008061),rgb(0x247e9a),
                              rgb(0x986024),rgb(0xc9dbcf),paper,true};
enum class Scene { forecast,session,monitor,voice,settings,clock,detail,wave,cover,plain };


inline Color blend(Color a,Color b,float t){
  int k=int(std::clamp(t,0.f,1.f)*256);
  auto channel=[&](int mask){
    return (((a&mask)*(256-k)+(b&mask)*k+128*(mask&-mask))>>8)&mask;
  };
  return Color(channel(0xf800)|channel(0x7e0)|channel(31));
}
struct Brush {
  uint32_t seed;
  explicit Brush(unsigned n):seed(n){}
  unsigned operator()(){seed=seed*1664525u+1013904223u;return seed>>8;}
};

class Canvas {
protected:
  Color* frame;
  const Palette& p;
public:
  Canvas(Color* buffer,Theme theme):frame(buffer),
    p(theme==Theme::Mountain?mountainPage:theme==Theme::Night?nightPage:whitePage){}
  void paint(int x,int y,Color c,float opacity=1){
    if(unsigned(x)>=480 || unsigned(y)>=480 || opacity<=0) return;
    Color& pixel=frame[y*480+x];
    pixel=opacity>=1?c:blend(pixel,c,opacity);
  }
  template<class X,class Y,class R>
  void disc(X cx,Y cy,R radius,Color c){
    float x=float(cx),y=float(cy),r=float(radius);
    for(int j=int(y-r);j<=y+r+1;j++)for(int i=int(x-r);i<=x+r+1;i++)
      paint(i,j,c,r+.5f-hypotf(i-x,j-y));
  }
  template<class X,class Y,class U,class V>
  void line(X fromX,Y fromY,U toX,V toY,float r,Color c){
    float x=float(fromX),y=float(fromY),u=float(toX),v=float(toY);
    int n=int(hypotf(u-x,v-y)*2)+1;
    for(int i=0;i<=n;i++)disc(x+(u-x)*i/n,y+(v-y)*i/n,r,c);
  }

  struct Peak {int x,y;};
  void boat(int x0,int y0,Brush& random){
    for(int x=0;x<36;x++){
      int depth=(std::min)({4,x/2,(35-x)/2});
      for(int y=0;y<depth;y++)paint(x0+x,y0+y,ink,.78f);
      if(x%3)paint(x0+x,y0+7+random()%3,teal,.35f);
    }
    for(int x=0;x<16;x++)for(int y=0;y<5;y++){
      if(x>1 && x<14 && y>1 && x%5)continue;
      paint(x0+7+x,y0-5+y+int(abs(x-8)*.20f),ink,.78f);
    }
    disc(x0+28,y0-9,1.5f,ink);
    line(x0+28,y0-6,x0+29,y0,1.1f,ink);
    line(x0+25,y0-8,x0+31,y0-8,.6f,ink);
    line(x0+25,y0-6,x0+41,y0+4,.45f,ink);
  }
  void wash(int y,Color tint,float amount,Brush& random){
    Color ramp[16];
    for(int j=0;j<16;j++)ramp[j]=blend(paper,tint,amount+(j-7)*.009f);
    for(int x=0;x<480;x++)frame[y*480+x]=ramp[random()&15];
  }
  void landscape(){
    Brush random(7);
    auto noise=[&](){return int(random()%101)/100.f-.5f;};
    for(int y=0;y<480;y++){
      float t=y<300?(300-y)/300.f:(480-y)/180.f*(std::min)(1.f,(y-300)/16.f);
      wash(y,y<300?rgb(0xe1f3ee):rgb(0xc7e6dc),t,random);
    }
    // Soft limestone ridges and their broken reflections.
    auto ridge=[&](Color color,int shore,std::initializer_list<Peak> peaks){
      auto b=peaks.begin()+1;
      float grain=0;
      for(int x=0;x<480;x++){
        if(x>b->x)++b;
        auto a=b-1;
        float t=float(x-a->x)/(b->x-a->x);
        grain=grain*.82f+noise()*2.1f;
        float top=a->y+(b->y-a->y)*(.5f-.5f*cosf(t*waves::pi))+grain;
        for(int y=int(top);y<=shore;y++){
          float fade=(y-top)/(shore+1-top);
          paint(x,y,color,(1-.82f*fade+noise()*.1f)*(std::min)(1.f,1+y-top));
          if(random()%3)paint(x,2*shore-y,color,.13f*fade);
        }
      }
    };
    ridge(rgb(0xa4cfc6),306,{{0,164},{18,188},{43,171},{65,218},{79,221},{111,266},
      {119,273},{163,309},{222,304},{304,308},{363,293},{377,266},{408,207},{422,215},{459,156},{480,184}});
    ridge(rgb(0x68a7a3),310,{{0,205},{14,220},{34,197},{56,243},{63,237},{95,284},
      {110,277},{153,310},{324,315},{386,262},{396,271},{432,186},{452,230},{480,209}});
    ridge(rgb(0x287875),314,{{0,221},{20,258},{39,247},{66,287},{80,282},{110,314},
      {353,317},{403,291},{426,252},{437,258},{464,216},{480,219}});
    for(int i=0;i<125;i++){
      int x=15+random()%420,y=310+random()%31;
      int n=3+random()%28;
      for(int j=0;j<n;j++)paint(x+j,y,i%3?paper:teal,.22f*(341-y)/31.f);
    }
    {
      // Ripples and a small boat near the far bank.
      for(int i=0;i<80;i++){
        int x=random()%455,y=315+random()%35;
        int width=4+random()%19;
        for(int j=0;j<width;j++)paint(x+j,y,paper,.4f);
      }
      boat(276,314,random);
    }
    for(auto bird:{Peak{357,202},Peak{376,193},Peak{380,211}}){
      for(int i=-6;i<=6;i++)
        disc(bird.x+i,bird.y-1.3f*sqrtf(float(abs(i)))-.14f*i,.85f,muted);
    }
  }
  void sun(int cx,int cy){
    for(int i=0;i<12;i++){
      float a=i*waves::pi/6;
      line(cx+26*cosf(a),cy+26*sinf(a),cx+32*cosf(a),cy+32*sinf(a),1.9f,orange);
    }
    for(int y=-21;y<=21;y++)for(int x=-21;x<=21;x++)
      paint(cx+x,cy+y,blend(rgb(0xffbb35),rgb(0xfa611d),(y+21)/42.f),21.5f-hypotf(float(x),float(y)));
  }
  // A strip of limestone peaks fades into the page. The voice view has more
  // space between its waveform and controls, so the lake sits higher there.
  void panorama(Scene page){
    const bool cover=page==Scene::cover;
    const bool voice=page==Scene::voice || cover;
    const bool detail=page==Scene::detail;
    const bool wave=page==Scene::wave;
    const int shore=cover?282:voice?324:page==Scene::forecast?468:453;
    const int sunX=detail?363:cover?345:wave?132:page==Scene::session?215:page==Scene::monitor?245:235;
    Brush random(47+int(page));
    auto grain=[&](){return random()%101/100.f-.5f;};
    for(int y=0;y<480;y++){
      float tint=(std::max)(0.f,1-y/153.f)+.25f*(std::max)(0.f,1-abs(y-shore)/115.f);
      wash(y,rgb(0xdaf1ea),tint,random);
    }
    int sunY=cover?173:voice?297:wave?66:40;
    int radius=voice?17:13;
    for(int j=-radius;j<=radius;j++)for(int i=-radius;i<=radius;i++)
      paint(sunX+i,sunY+j,blend(rgb(0xffbf5e),rgb(0xef7130),(j+radius)/(2.f*radius)),
            radius+.4f-hypotf(float(i),float(j)));

    // Restrict the stronger ink to the margins or to the gap between labels.
    auto ridge=[&](int base,Color color,float strength,std::initializer_list<Peak> peaks){
      auto b=peaks.begin()+1;
      float noise=0;
      for(int x=0;x<480;x++){
        if(x>b->x)++b;
        auto a=b-1;
        float f=float(x-a->x)/(b->x-a->x);
        noise=.68f*noise+grain()*1.8f;
        float top=base-a->y-(b->y-a->y)*(.5f-.5f*cosf(f*waves::pi))+noise;
        for(int y=int(top);y<base;y++){
          float t=(y-top)/(base-top);
          float alpha=(1.f-.86f*t+grain()*.12f)*(std::min)(1.f,1+y-top)*strength;
          if(base!=shore)alpha*=std::clamp((base-top)/8.f,0.f,1.f);
          if(base==shore&&!voice){
            float edge=(std::max)(0.f,1.f-(std::min)(x,479-x)/51.f);
            float foot=std::clamp((y-(page==Scene::forecast?454:417))/25.f,0.f,1.f);
            alpha*=(wave?.60f:.17f)+(wave?.40f:.83f)*(std::max)(edge,foot);
          }
          paint(x,y,color,alpha);
        }
      }
    };
    if(detail || wave){
      int base=wave?124:81;
      ridge(base,rgb(0x84bcaf),.81f,{{0,0},{225,0},{251,15},{270,11},{300,41},{313,29},
        {324,39},{349,18},{364,23},{385,8},{414,31},{429,20},{450,36},{480,12}});
      ridge(base,rgb(0x29817b),.78f,{{0,0},{243,0},{280,9},{306,4},{329,22},{346,9},
        {370,17},{388,6},{403,14},{410,12},{439,32},{456,17},{480,26}});
    }else if(!voice){
      ridge(81,rgb(0x88bfb3),.72f,{{0,3},{130,0},{166,19},{178,13},{201,35},{234,12},
          {251,22},{261,16},{283,43},{300,19},{313,25},{350,0},{480,2}});
      ridge(82,rgb(0x2b8480),.76f,{{0,0},{145,1},{184,15},{201,8},{219,14},{244,2},
          {274,17},{285,12},{301,26},{317,9},{352,0},{480,0}});
    }
    for(auto bird:{Peak{0,0},Peak{13,-7},Peak{19,3}}){
      for(int i=-4;i<=4;i++)disc((detail?395:cover?305:voice?309:269)+bird.x+i,(cover?143:voice?266:27)+bird.y-sqrtf(float(abs(i)))-.2f*i,.7f,muted);
    }
    ridge(shore,rgb(0x91c6ba),.85f,{{0,108},{15,87},{43,98},{61,57},{76,65},{108,19},
       {127,36},{148,13},{171,20},{204,3},{274,7},{302,25},{324,14},{350,47},{371,35},
       {399,65},{418,49},{451,108},{463,98},{480,122}});
    ridge(shore,rgb(0x559f98),.92f,{{0,71},{20,52},{32,62},{62,27},{79,38},{114,8},
       {148,14},{169,3},{290,0},{361,23},{379,12},{425,69},{444,51},{480,84}});
    ridge(shore,rgb(0x216f70),.91f,{{0,49},{12,22},{23,32},{78,1},{389,2},{417,24},
       {431,16},{456,42},{480,36}});
    for(int y=shore;y<480;y++){
      float t=(std::max)(0.f,1-(y-shore)/(voice?114.f:43.f));
      wash(y,rgb(0x9fd7cd),t*.51f,random);
    }
    for(int i=0;i<140;i++){
      int x=random()%450,y=shore+random()%(std::min)(480-shore,27);
      int width=4+random()%24;
      for(int j=0;j<width;j++)paint(x+j,y,i%4?paper:teal,.16f);
    }
    if(page!=Scene::forecast)boat(cover?90:voice?159:page==Scene::session?292:194,shore,random);
  }
  void divider(int y,int left=36){
    for(int x=left;x<444;x++)paint(x,y,p.rule,p.scenic?.8f:1.f);
  }

  const Palette& colors() const {return p;}
  // Share one immutable background per display task across full and regional draws.
  static const Color* backdrop(Scene scene){
#ifdef ARDUINO_ARCH_ESP32
    static Color* cache=nullptr;
    static Scene last=Scene::plain;
    if(!cache) cache=static_cast<Color*>(ps_malloc(480*480*sizeof(Color)));
    if(!cache) return nullptr;
#else
    static thread_local Color cache[480*480];
    static thread_local Scene last=Scene::plain;
#endif
    if(last!=scene){
      Canvas art(cache,Theme::Mountain);
      if(scene==Scene::clock) art.landscape();
      else art.panorama(scene);
      last=scene;
    }
    return cache;
  }
  bool background(Scene scene,int first=0,int rows=480){
    if(!p.scenic || scene==Scene::plain){
      std::fill_n(frame+480*first,480*rows,p.base);
      return true;
    }
    if(auto src=backdrop(scene)) memcpy(frame+480*first,src+480*first,rows*480*sizeof(Color));
    else if(rows!=480) return false;
    else if(scene==Scene::clock) landscape();
    else panorama(scene);
    return true;
  }
};

// The existing waveform effects render coverage and hue on black. Re-map only
// the freshly cleared region so meter updates never reprocess the timer label.
inline void tintWave(Color* pixels,int count,Theme theme,int first=0){
  if(deviceui::dark(theme))return;
  const Palette& colors=theme==Theme::Mountain?mountainPage:whitePage;
  const Color* scene=colors.scenic?Canvas::backdrop(Scene::wave):nullptr;
  if(scene) scene+=480*first;
  for(int i=0;i<count;i++){
    Color base=scene?scene[i]:colors.base;
    Color v=pixels[i];
    if(!v){pixels[i]=base;continue;}
    int r=v>>11,g=(v>>6)&31,b=v&31;
    int level=(std::max)({r,g,b});
    Color fg=r>g+3?orange:r+4<g?colors.good:r+4<b?colors.action:colors.text;
    pixels[i]=waves::mix(base,fg,(level*256+15)/31);
  }
}

}
