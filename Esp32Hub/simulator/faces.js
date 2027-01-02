'use strict';
// The face renderers use a 480 × 480 coordinate system. They share a clock
// and an amplitude envelope, never a microphone handle or raw audio.
const Faces = (() => {
  const mono='"JetBrainsMono Nerd Font",Consolas,monospace';
  const sans='Arial,"Segoe UI",sans-serif';
  const rad=Math.PI/180;
  let g;
  function box(x,y,w,h,c,r=0) {
    g.fillStyle=c;
    if (!r) return g.fillRect(x,y,w,h);
    g.beginPath();g.roundRect(x,y,w,h,r);g.fill();
  }
  function path(coords,c,w=1,fill=false){
    g.beginPath();
    for (let i=0;i<coords.length;i+=2) g.lineTo(coords[i],coords[i+1]);
    if (fill) { g.fillStyle=c;g.fill(); }
    else { g.lineWidth=w;g.strokeStyle=c;g.stroke(); }
  }
  function arc(x,y,r,start,end,c,w=1){
    g.beginPath();g.arc(x,y,r,start*rad,end*rad);
    g.strokeStyle=c;g.lineWidth=w;g.stroke();
  }
  function disk(x,y,r,c){
    g.fillStyle=c;g.beginPath();g.arc(x,y,r,0,Math.PI*2);g.fill();
  }
  function text(str,x,y,size,c,align='center',font=mono,weight=700) {
    g.font=weight+' '+size+'px '+font;
    g.textAlign=align;g.textBaseline='middle';g.fillStyle=c;
    g.fillText(str,x,y);
  }
  function glow(c,n=0) {g.shadowColor=c;g.shadowBlur=n;}
  function gradient(x,y,r,colors){
    const fill=g.createRadialGradient(x,y,0,x,y,r);
    colors.forEach((c,i)=>fill.addColorStop(i/(colors.length-1),c));
    return fill;
  }
  const glyphs={
    R:[30,17,17,30,20,18,17], E:[31,16,16,30,16,16,31],
    A:[14,17,17,31,17,17,17], D:[30,17,17,17,17,17,30],
    Y:[17,17,10,4,4,4,4], C:[15,16,16,16,16,16,15],
    '>':[16,8,4,2,4,8,16], '_':[0,0,0,0,0,0,31],
    ' ':[0,0,0,0,0,0,0]
  };
  function pixels(str,x,y,s,c,thick=0){
    x-=Math.round((6*str.length-1)*s/2);
    for (const ch of str) {
      glyphs[ch].forEach((bits,j)=>{
        for(let i=0;i<5;i++) if(bits & (16>>i)) box(x+i*s,y+j*s,s+thick,s,c);
      });
      x+=s*6;
    }
  }

  function scope({t,rec,level,timer}) {
    const green='#86ff00', ink=rec?'#ff603c':green;
    text('S3://VOICE',34,46,28,green,'left');
    text('MONO',357,46,26,green,'right');
    [10,20,30].forEach((h,i)=>box(397+15*i,58-h,9,h,green));
    box(66,91,382,244,gradient(259,210,222,['#0b2703','#010900','#000']));
    for(let i=0;i<=10;i++){
      const x=66+38.2*i;
      path([x,91,x,339],'#67cf13',1.2);
      if(i%2===0) text(i===10?'50 ms':String(5*i),x-(i===10?7:0),358,18,green);
    }
    for(let i=0;i<=8;i++){
      const y=91+i*30.5;
      path([61,y,448,y],i===4?'#9aff11':'#5eb902',i%2===0?1.3:.65);
      if(i%2===0) text((1-i/4).toFixed(1),54,y,18,green,'right');
    }
    // Stylized carrier modulated by the input peak, not a sample-accurate trace.
    const line=[];
    for(let i=0;i<=382;i+=2){
      const p=i/382, phi=p*5.7+Math.sin(t*.85)*.2;
      const envelope=.075+.9*Math.pow(Math.sin(p*Math.PI),.65)*Math.pow(Math.sin(phi*2.44),4);
      const amp=rec ? Math.min(118,level*125) : 94+8*Math.sin(t*2);
      const wave=2/Math.PI*Math.asin(Math.sin(2*Math.PI*(25*p+t*(rec?1.4:.26))));
      line.push(66+i,213-wave*envelope*amp);
    }
    glow('#66ff00',15);path(line,'#70ff0b',5);
    glow('#77ff00',5);path(line,'#bcff45',2.8);glow('transparent');
    const label=rec?'> REC':'> READY';
    pixels(label,222,387,6,ink,1);
    if((t%1)<.72) box(rec?318:357,428,29,6,ink);
    text(rec?timer:'HOLD IO18',240,454,27,green);
    for(let y=4;y<480;y+=4)box(0,y,480,1,'#0002');
  }

  function orbit({t,rec,level,timer}) {
    const cyan='#00f4fc',white='#f2fdff',hot=rec?'#ff525a':cyan;
    g.save();g.translate(240,195);
    disk(0,0,183,gradient(0,0,184,['#0b3847','#03171f','#000']));
    for(const sx of [-1,1])for(const sy of [-1,1])
      path([sx*182,sy*172,sx*203,sy*172,sx*203,sy*152],cyan,2.5);
    glow('#00cffc',6);
    arc(0,0,157,0,360,'#08dbf5',1.5);
    arc(0,0,105,0,360,'#0f8e9f',1.4);
    arc(0,0,98,0,360,'#00f2ff',1.2);
    for(let j=0;j<120;j++){
      g.save();g.rotate(j*3*rad);
      box(-.85,-168,1.7,j%5?4:9,'#00b4cb');
      const h=(rec?15*level:5)*(1+Math.cos(j*.158+t*1.6))*.5+6;
      box(-1.6,-93,3,h,j%5===0?white:cyan);
      if(j%15===0)box(-1,-170,2,27,cyan);
      if(j%30===0){box(-3.5,-144,7,9,cyan);box(-1,-131,2,22,cyan);}
      g.restore();
    }
    const angle=(t*(rec?72:16))%360;
    for (let i=0;i<2;i++){
      const a=angle+i*180;
      arc(0,0,138,a+17,a+54,hot,12);
      arc(0,0,126,a+10,a+46,cyan,2);
      arc(0,0,112,a+87,a+139,'#00a4bb',1.5);
      g.setLineDash([3,6]);arc(0,0,131,a+59,a+123,cyan,2);g.setLineDash([]);
    }
    glow('transparent');
    for (let i=0;i<8;i++){
      const a=(i*45-90)*rad;
      text(i*45+'°',Math.cos(a)*190,Math.sin(a)*177,18,white);
    }
    glow(rec?'#ff4144':'#45edff',13);
    const mic=rec?'#ff6164':white;
    box(-22,-55,44,74,mic,22);
    g.lineCap='round';arc(0,-3,35,0,180,mic,7);
    path([0,34,0,51],mic,7);path([-19,52,19,52],mic,7);
    g.restore();
    glow(rec?'#ff485f':'#51cce7',6);text(rec?'REC':'READY',240,410,50,rec?hot:white,'center',sans,900);glow('transparent');
    text(rec?timer:'HOLD IO18',240,456,26,cyan);
    for(const x of [40,394]){
      for(let i=0;i<3;i++){
        const a=x+i*16;
        path([a,448,a+11,435,a+21,435,a+10,448],cyan,0,true);
      }
      box(x+(x===40?21:-27),460,72,2,cyan);
    }
  }

  function radio({t,rec,level,timer}) {
    const orange='#ff8d0b',black='#180f08';
    box(0,0,480,480,'#0e0d0b');
    const paper=gradient(240,144,300,['#fff5d8','#ffebc4','#c99957']);
    box(14,20,452,245,paper,23);
    // Vintage backlit scale. The dial and the LEDs share one input envelope.
    g.save();g.translate(240,267);
    arc(0,0,150,217,323,black,3);
    arc(0,0,151,303,323,'#ef3019',9);
    const marks=['-20','-10','-7','-5','-3','-1','0','+1','+3'];
    for(let i=0;i<=32;i++){
      g.save();g.rotate((i-16)*3.3125*rad);
      const red=i>=26, c=red?'#f3240e':black;
      const height=i%4===0?23:i%2?8:13;
      box(-1.4,-150-height,2.8,height,c);
      if(i%4===0)text(marks[i/4],0,-191,24,c,'center',sans);
      g.restore();
    }
    text('VU',0,-87,42,black,'center',sans,900);
    const power=rec?level:.298+.029*Math.sin(t*1.8)+.013*Math.cos(t*3);
    g.rotate((power-.5)*106*rad);glow('#3f240aa8',7);
    path([-4,0,-2,-173,2,-173,4,0],'#15100b',1,true);g.restore();
    disk(240,266,37,gradient(230,240,42,['#524635','#100f0e','#030303']));
    disk(240,269,19,'#070707');
    for(const x of [42,438])for(const y of [48,240]){
      glow('#5a331d',5);disk(x,y,11,gradient(x-4,y-5,13,['#bbb4a3','#34302a','#010100']));
      glow('transparent');path([x-5,y-5,x+5,y+5],'#000',3);path([x-5,y+5,x+5,y-5],'#000',3);
    }
    box(0,266,480,214,'#0d0d0e');
    box(20,267,440,2,'#3b3430');
    glow('#ff600737',9);
    text(rec?'REC':'READY',29,324,64,rec?'#ff4c21':orange,'left',mono,900);
    for(let i=0;i<4;i++){
      const x=320+i*31;
      path([x,342,x+25,311,x+46,311,x+21,342],'#ff6100',1,true);
    }
    glow('transparent');box(30,371,420,2,'#443628');
    for(let i=0;i<17;i++){
      const lit=i<Math.round((rec?level:power+.31)*17);
      const x=32+i*25;
      glow(lit?'#ff6000':'transparent',lit?14:0);
      box(x,392,17,21,lit?(i>13?'#ff3714':'#ff8d00'):'#37210d',1);
      if(lit)box(x+2,394,13,17,i>13?'#ff7041':'#ffde46');
    }
    glow('transparent');text(rec?timer:'HOLD IO18',240,451,27,'#fff1d5');
  }

  // A 120-pixel landscape and animated sprite, drawn in whole screen pixels.
  const backdrop=document.createElement('canvas');
  backdrop.width=backdrop.height=120;
  function landscape(){
    const saved=g;
    g=backdrop.getContext('2d');
    const sky=g.createLinearGradient(0,0,0,94);
    ['#020008','#060110','#10042b','#50219c','#ff79cf'].forEach((c,i)=>sky.addColorStop([0,.42,.65,.87,1][i],c));
    box(0,0,120,94,sky);
    glow('#ff40b0',7);
    for(let j=-16;j<=16;j++){
      if([-4,-1,2,5,8,11,14].includes(j))continue;
      const dx=Math.floor(Math.sqrt(270-j*j));
      box(60-dx,85+j,dx*2,1,j<0?'#ff2cae':j<5?'#ff7ac5':'#ffbd88');
    }
    glow('transparent');
    let seed=144;
    const random=()=>((seed=seed*16807%2147483647)/2147483647);
    function ridge(points,color,highlight){
      for(let i=1;i<points.length;i++){
        const [a,b]=points[i-1], [x,y]=points[i];
        for(let u=a;u<x;u++){
          const h=Math.round(b+(u-a)*(y-b)/(x-a)+random()*1.8);
          box(u,h,1,96-h,color);
          box(u,h,1,Math.round(random()*3+(u<60?y>b:b>y)*2),highlight);
        }
      }
    }
    ridge([[0,80],[6,75],[11,78],[25,71],[42,82],[60,94],[82,82],[99,73],[107,79],[113,75],[120,80]],'#472084','#c75dfe');
    ridge([[0,86],[9,80],[17,85],[26,76],[34,82],[44,87],[57,94],[70,90],[86,84],[101,78],[109,84],[120,80]],'#241465','#643ae1');
    ridge([[0,80],[8,86],[18,83],[33,89],[56,95],[76,92],[86,87],[94,89],[111,81],[120,86]],'#0b082f','#3a21a0');
    for(let i=0;i<120;i+=3){
      const h=Math.floor((Math.abs(60-i)/60)*random()*12)+3;
      for(let j=0;j<h;j++){
        const w=Math.floor(j/3);
        box(i-w,95-h+j,2*w+1,2,'#03020e');
      }
    }
    box(0,95,120,25,'#000');
    g=saved;
  }
  landscape();

  function buddy({t,rec,level,timer}) {
    g.save();g.scale(4,4);g.imageSmoothingEnabled=false;
    g.drawImage(backdrop,0,0);
    for(let i=0;i<24;i++){
      const x=6+i*37%109,y=7+i*17%61;
      const bright=Math.sin(t*2.3+i)>0;
      box(x,y,1,1,bright?'white':'#b56afa');
      if(i%4===0) {
        const r=bright?2:1;
        box(x-r,y,r*2+1,1,'#b991fa');box(x,y-r,1,r*2+1,'#eeeaff');
      }
    }
    g.translate(0,Math.round(1.7*Math.sin(t*2)));
    function oval(x,y,w,h,r,c){
      for(let j=0;j<h;j++){
        const dy=Math.max(0,r-.5-Math.min(j,h-j-1));
        const d=Math.round(r-Math.sqrt(r*r-dy*dy));
        box(x+d,y+j,w-2*d,1,c);
      }
    }
    const edge='#240b52',deep='#4c238b',purple='#9367ff',snow='#f8f4ff',pink='#fb43c4',blue='#0efffb';
    oval(24,20,72,40,18,edge);oval(26,21,68,39,17,purple);
    oval(28,23,64,36,16,'#120721');
    box(48,21,11,1,'#d8adff');
    for(let j=0;j<12;j++)box(60+Math.floor(j/3),24-j,3,2,j%2?pink:'#bb23bc');
    oval(61,6,9,9,4,'#b5129b');oval(62,6,7,7,3,pink);box(63,7,2,2,snow);
    for(let side=0;side<2;side++){
      g.save();
      if(side){g.translate(120,0);g.scale(-1,1);}
      oval(19,34,17,24,6,edge);oval(20,35,14,21,5,'#6824d6');
      oval(22,36,7,19,3,'#a83dff');box(23,38,2,6,'#ff9afa');
      box(29,36,4,19,'#31105c');box(20,41,1,9,pink);
      if(rec)for(let i=0;i<3;i++){
        const h=2+Math.round((.5+.5*Math.sin(i*2+t*9))*level*12);
        box(7+i*4,45-h,2,2*h,blue);
      }
      g.restore();
    }
    oval(29,24,62,43,15,edge);
    oval(30,25,60,40,14,'#9864e4');oval(31,25,58,38,14,'#c9adff');
    oval(32,26,54,35,13,snow);
    oval(35,32,50,26,10,'#9d75ed');oval(36,33,48,24,9,'#09031c');
    box(42,34,12,1,'#372455');box(39,36,4,1,'#372455');
    for(const x of [50,70]){
      glow(blue,6);
      if(t%4.25>4.04)box(x-4,46,9,2,blue);
      else if(rec)oval(x-3,40,6,9,3,blue);
      else for(let i=-5;i<=5;i++)box(x+i,41+Math.max(0,Math.abs(i)-1),1,3,blue);
      glow('transparent');
      for(let i=0;i<3;i++)box(x+(x<60?-8:3)+i*2,51,1,2,pink);
    }
    if(rec)oval(57,50,6,2+Math.round(level*4),2,pink);
    g.restore();
    pixels(rec?'REC':'READY',240,388,7,rec?'#ff65b0':'#fffaff',3);
    text(rec?timer:'HOLD IO18',240,458,27,'#dbb9ff');
  }
  const mint='#a9f9c9', coral='#ff7367';
  const ui='"Segoe UI","Microsoft YaHei UI",sans-serif';
  function elapsed(timer,y) {
    text(timer,240,y,42,'#fff','center',ui,400);
  }
  function clockFace({rec,level,timer}){
    const now=new Date();
    const clock=[now.getHours(),now.getMinutes()].map(n=>String(n).padStart(2,'0')).join(':');
    const date=(now.getMonth()+1)+'月'+now.getDate()+'日　周'+'日一二三四五六'[now.getDay()];
    disk(240,60,8,rec?coral:mint);
    const value=rec?timer:clock;
    text(value,240,208,value.length>5?109:143,'white','center','"Segoe UI Light",'+ui,300);
    if(rec){
      box(136,325,208,9,'#333',5);
      box(136,325,Math.max(9,208*level),9,coral,5);
    } else text(date,240,323,32,'#bcbcbc','center',ui,400);
  }
  const idleBars=[42,90,134,74,178,96,124,68,42];
  const barRange=[192,144,116,81,45];
  const voiceInks=['#fff','#fff','#f4f5f5','#dcdfdf','#bfc4c4'];
  function soundFace({rec,voice,timer,message}){
    // The central pill is always visible, even in a silent recording.
    const accent=message?'#ffbf66':rec?coral:mint;
    idleBars.forEach((idle,i)=>{
      const d=Math.abs(4-i);
      const h=message?24:rec?24+voice[d]*barRange[d]:idle;
      const ink=d===0?accent:message?'#54565a':voiceInks[d];
      box(72+i*39,198-h/2,24,h,ink,12);
    });
    if(!rec || message){
      g.letterSpacing=message?'1px':'3px';
      text(message||'按住说话',240,message?294:350,36,'#f4f5f5','center',ui,500);
      return;
    }
    timerText(timer,366);
  }
  function timerText(timer,y,size=37){
    // Fixed digit positions keep the clock centered at each rollover.
    const step=timer.length>6?size*.84:size;
    const width=(timer.length-1)*step+step*.55;
    let x=240-width/2;
    for(const digit of timer){
      const w=digit===':'?step*.55:step;
      text(digit,x+w/2,y,step*1.74,'#fff','center',ui,500);
      x+=w;
    }
  }
  // Four views of the same amplitude history. Idle previews are still.
  // All positions are in panel pixels. The bottom strip is for one shared label.
  function waveStyle(painter){
    return data=>{
      const {message,rec,voice,timer}=data;
      const color=message?'#ffbf66':rec?coral:'#83fbc4';
      const volume=message?0:rec?voice[0]:.78;
      g.save();
      g.translate(240,rec?198:210);
      if(message) g.globalAlpha=.55;
      painter({...data,color,volume});
      g.restore();
      if(rec&&!message) timerText(timer,406,30);
      else{
        g.letterSpacing='2px';
        text(message||'按住说话',240,407,32,'#f7f7f7','center',ui,500);
      }
    };
  }
  function silk({volume,rec,t,color,voice,message}){
    const shift=rec&&!message?t*2:0;
    const power=rec&&!message ? .62*volume+.38*voice[2] : volume;
    if(!power) return path([-240,0,240,0],color,2);
    // Two families of fine strands. Their phases cross at different points.
    g.globalCompositeOperation='lighter';
    for(let sheet=0;sheet<2;sheet++){
      const grad=g.createLinearGradient(-240,0,240,0);
      const tint=rec?'#ff5445':'#48ffa3';
      [0,.27,.56,.81,1].forEach((p,i)=>grad.addColorStop(p,(i+sheet)%2?tint:'#e9f2f7'));
      const count=36;
      g.strokeStyle=grad;
      for(let j=0;j<=count;j++){
        const u=j/count;
        g.lineWidth=j===0||j===count?1.65:1.05;
        g.globalAlpha=(j===0||j===count ? .8 : .2+.38*u*u)*Math.min(1,power*5);
        g.beginPath();
        for(let x=-242;x<=242;x+=3){
          const phase=x*.012+shift+sheet*2.76;
          const front=Math.sin(phase+.14)*118;
          const back=Math.sin(x*.019-shift*.72+sheet*2.42+.65)*57;
          const y=power*((1-u)*front+u*back+Math.sin(u*Math.PI)*Math.cos(phase)*23);
          g.lineTo(x,y);
        }
        g.stroke();
      }
    }
  }
  const dotPeaks=[0,0,1,2,1,2,3,4,3,2,2,3,5,6,7,6,5,3,2,1,2,3,4,3,2,1,2,1,0];
  function dots({rec,color,message,trace}){
    for(let i=0;i<29;i++){
      const d=Math.abs(i-14);
      const height=message?0:rec?trace[d*2]*(7.8-d*.36):dotPeaks[i];
      const ink=d<=5?color:'#f8f9fb';
      for(let j=-8;j<=8;j++){
        const fraction=Math.min(1,height+1-Math.abs(j));
        if(fraction>0)disk((i-14)*15.4,j*15.3,(d<=5?5.4:4.7)*fraction,ink);
      }
    }
  }
  function halo({t,color,rec,volume}){
    const turn=rec?t*.86:0;
    const count=17;
    const grad=g.createLinearGradient(-160,-100,160,95);
    ['#fff',color,'#e8eff2',color,'#fff'].forEach((c,i)=>grad.addColorStop(i/4,c));
    g.strokeStyle=grad;
    // A closed contour contracts into a single fine ring in the pauses.
    for(let k=0;k<=(volume?count:0);k++){
      const u=k/count;
      g.beginPath();
      for(let i=0;i<240;i++){
        const a=i*Math.PI/120;
        // Maximum radius 165 px leaves room for the timer even at full scale.
        const r=99+volume*(29+16*Math.sin(3*a+turn+u*4.2)
          +14*Math.sin(5*a-turn*1.7-u*3.7)+7*Math.cos(2*a+u*3.6+turn));
        g.lineTo(r*Math.cos(a),r*Math.sin(a));
      }
      g.closePath();
      g.lineWidth=1.45;
      g.globalAlpha=volume ? .38+.48*Math.sin(Math.PI*u) : .55;
      g.stroke();
    }
    g.globalAlpha=1;
    disk(0,0,11+4*volume,color);
  }
  const idleTrace=[0,0,0,0,-.04,.20,-.31,.66,-.58,.22,-.25,.02,-.12,.43,-.39,.98,-.85,.39,-.29,.21,-.06,.02,0,0,0];
  function lineWave({rec,t,color,message,trace}){
    g.lineJoin='round';g.lineCap='round';
    const line=[];
    for(let i=0;i<=400;i++){
      const u=i/400;
      let y=0;
      if(!message && rec){
        // Read the last 448 ms left to right. A carrier makes the peaks
        // legible at this scale without claiming to be a raw PCM trace.
        const pos=(1-u)*28,j=Math.floor(pos);
        const v=trace[j]+((trace[j+1]??trace[j])-trace[j])*(pos-j);
        const taper=Math.min(1,u*7,(1-u)*7);
        y=taper*v*(.78*Math.sin(62*u-t*9)+.22*Math.sin(119*u-t*6));
      }else if(!message){
        const pos=u*(idleTrace.length-1),j=Math.floor(pos);
        const mix=(1-Math.cos((pos-j)*Math.PI))/2;
        y=idleTrace[j]*(1-mix)+(idleTrace[j+1]||0)*mix;
      }
      line.push(u*410-205,-y*108);
    }
    path(line,'#fafafa',4.2);
    disk(205,0,8.2,color);
  }
  function smileFace({rec,t,level,timer}){
    const blink=Math.max(0,1-Math.abs(t%5.4-4.4)*8);
    const h=90-80*blink;
    for(const x of [159,321])box(x-19,202-h/2,38,h,'white',19);
    if(rec){
      const opening=16+level*48;
      box(200,310-opening/2,80,opening,coral,opening/2);
      elapsed(timer,405);
    }else{
      g.lineCap='round';
      arc(240,250,71,55,125,mint,15);
    }
  }
  const themes={
    A:{name:'极客终端',draw:scope},
    B:{name:'轨道核心',draw:orbit},
    C:{name:'模拟电台',draw:radio},
    D:{name:'像素搭档',draw:buddy},
    E:{name:'时钟',draw:clockFace,minimal:true},
    F:{name:'声纹',draw:soundFace,minimal:true},
    G:{name:'微笑',draw:smileFace,minimal:true},
    '1':{name:'流光',draw:waveStyle(silk),wave:true},
    '2':{name:'点阵',draw:waveStyle(dots),wave:true},
    '3':{name:'回声',draw:waveStyle(halo),wave:true},
    '4':{name:'声线',draw:waveStyle(lineWave),wave:true}
  };
  function paint(canvas,id,data){
    g=canvas.getContext('2d',{alpha:false});
    g.save();box(0,0,480,480,'black');
    themes[id].draw(data);
    g.restore();
  }
  return {themes,paint};
})();
