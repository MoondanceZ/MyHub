// Compile a compact fixed vocabulary and original weather artwork for the AMOLED.
const {chromium}=require('playwright');
const fs=require('node:fs'),path=require('node:path');
(async()=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME,headless:true});
  try {
    const page=await browser.newPage();
    const {font,groups,pictures}=await page.evaluate(async()=>{
      const face=new FontFace('ClockSC','local("Noto Sans SC Medium")');
      await face.load(); document.fonts.add(face);
      const font=[],groups=[];
      const ctx=new OffscreenCanvas(320,160).getContext('2d',{willReadFrequently:true});
      function add(name,size,chars,anchor){
        groups.push([name,font.length]);
        for(const s of chars){
          ctx.clearRect(0,0,320,160);
          ctx.font=size+'px ClockSC';
          const m=ctx.measureText(s),ref=ctx.measureText(anchor||s);
          const w=(Math.ceil(m.width)+3)&~1,h=size+8;
          ctx.fillText(s,1,Math.round((h+ref.actualBoundingBoxAscent-ref.actualBoundingBoxDescent)/2));
          const p=ctx.getImageData(0,0,w,h).data, bytes=[];
          for(let i=3;i<p.length;i+=8)bytes.push((p[i]&240)|(p[i+4]>>4));
          if(!bytes.some(Boolean))throw Error(s);
          font.push({w,h,bytes});
        }
      }
      add('hours',108,'0123456789:−','0');
      add('seconds',33,'0123456789','0');
      add('temperature',48,'0123456789−°C','0');
      add('body',22,'0123456789−°C%./ms:~','0');
      add('date',23,['月','日','周日','周一','周二','周三','周四','周五','周六']);
      add('description',26,['晴','多云','阴','雾','小雨','雨','雪','雷雨','天气']);
      add('city',22,['北京市']);
      add('state',21,['正在校时','天气更新中','天气暂不可用','暂无天气数据']);
      add('source',16,['Open-Meteo','缓存','等待网络']);
      add('tiny',16,'0123456789:/','0');
      add('forecast',23,['未来5天','明天','预报更新中','预报暂不可用']);
      add('summary',21,['晴','多云','阴','雾','小雨','雨','雪','雷雨','暂无']);
      const c=new OffscreenCanvas(352,352).getContext('2d');
      const tile=new OffscreenCanvas(88,88).getContext('2d');
      const pictures=[],small=[];
      function gradient(a,b,t,h){
        let g=c.createLinearGradient(0,t,0,t+h);
        g.addColorStop(0,a);g.addColorStop(1,b);return g;
      }
      function line(d,color,width){
        c.lineWidth=width;c.strokeStyle=color;c.stroke(new Path2D(d));
      }
      function disk(x,y,r,color){
        c.fillStyle=color;c.beginPath();c.arc(x,y,r,0,2*Math.PI);c.fill();
      }
      function sun(){
        for(let k=0;k<12;k++){c.rotate(Math.PI/6);line('M0 30V37','#ffb42a',4.6);}
        disk(0,0,24,gradient('#fff480','#ff8d12',-24,48));
      }
      function moon(){
        c.fillStyle=gradient('#fff5b0','#ffc366',-32,64);
        c.fill(new Path2D('M-5 -31A32 32 0 1 0 32 9Q-9 14 -5 -31'));
        c.fillStyle='#bcd9ff';
        c.fill(new Path2D('M17 -32L20 -22L29 -19L20 -16L17 -6L14 -16L5 -19L14 -22Z'));
      }
      function cloud(y,shadow=false){
        c.save();c.translate(0,y);
        c.fillStyle=shadow?gradient('#7596d3','#365685',-24,45):gradient('#f5ffff','#88b9ef',-24,48);
        c.fill(new Path2D('M-22 20A16 16 0 0 1 -21 -12A23 23 0 0 1 23 -10A15 15 0 0 1 23 20Z'));
        c.restore();
      }
      for(let id=0;id<=10;id++){
        c.setTransform(4,0,0,4,176,176);c.fillStyle='black';c.fillRect(-44,-44,88,88);
        c.lineCap='round';c.lineJoin='round';
        if(id===0)sun();
        if(id===1)moon();
        if(id===2||id===3){
          c.save();c.translate(-13,-13);c.scale(.75,.75);id===2?sun():moon();c.restore();
          c.save();c.translate(6,12);c.scale(.9,.9);cloud(0);c.restore();
        }
        if(id===4){
          c.save();c.translate(-6,-9);c.scale(.86,.86);cloud(0,true);c.restore();
          c.save();c.translate(3,8);cloud(0);c.restore();
        }
        if(id>=5 && id<=9)cloud(-11);
        if(id===5) line('M-30 18H20 M-16 29H30','#a8c9dd',5);
        if(id===6||id===7) for(const x of [-18,0,18]){
          line('M'+(x+3)+' 17l-4 7'+(id===7?'m-3 6l-3 6':''),'#52ccff',5);
        }
        if(id===8)for(const x of [-20,0,20]){
          c.save();c.translate(x,24);for(let k=0;k<3;k++){c.rotate(Math.PI/3);line('M0 -7V7','#b7edff',2.8);}c.restore();
        }
        if(id===9){c.fillStyle='#ffca38';c.fill(new Path2D('M0 3L-15 24H-1L-5 42L18 16H6L13 3Z'));}
        if(id===10){line('M-32 0H-16L-8 -23L5 22L13 0H30','#64f5cf',5);}
        for(const size of [88,44]){
          if(size===44 && (id===1 || id===3))continue; // daily icons only
          tile.imageSmoothingQuality='high';tile.drawImage(c.canvas,0,0,size,size);
          const p=tile.getImageData(0,0,size,size).data,colors=[];
          for(let i=0;i<p.length;i+=4)colors.push((p[i]>>3)<<11|(p[i+1]>>2)<<5|p[i+2]>>3);
          (size===88?pictures:small).push(colors);
        }
      }
      return {font,groups,pictures:pictures.concat(small)};
    });
    const bytes=[],labels=[],runs=[],offsets=[];
    for(const {w,h,bytes:b} of font){labels.push([bytes.length,w,h]);bytes.push(...b);}
    for(const p of pictures){
      offsets.push(runs.length);
      for(let i=0;i<p.length;){
        let j=i+1;
        while(j<p.length&&p[j]===p[i])j++;
        runs.push(j-i,p[i]);i=j;
      }
    }
    const wrap=a=>a.join(',').replace(/(?:\d+,){24}/g,'$&\n');
    fs.writeFileSync(path.join(__dirname,'../S3Voice/ClockArt.h'),[
      '#pragma once','#include <stdint.h>',
      '// Generated by tools/make-clock.cjs. Noto Sans SC Medium, SIL OFL 1.1.',
      'namespace rongan { namespace art {',
      'enum Glyph { '+groups.map(g=>g.join('=')).join(', ')+' };',
      'static constexpr uint32_t labels[][3]={'+labels.map(l=>'{'+l+'}').join(',')+'};',
      'static constexpr uint8_t ink[]={',wrap(bytes),'};',
      'static constexpr uint32_t offsets[]={'+offsets.join(',')+'};',
      'static constexpr uint16_t runs[]={',wrap(runs),'};','} }',''
    ].join('\n'));
    console.log(groups,bytes.length+' bytes of type, '+runs.length*2+' bytes of weather graphics');
  }finally{await browser.close();}
})();
