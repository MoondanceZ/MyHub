// Run after the DeskHub Checks --screen loopback test.
const {PNG}=require('pngjs'),fs=require('fs');
for(const name of ['assistant-reply','ai-session','ai-session-title','ai-session-done','ai-orca-session',
  ...'cover main light sound timeout schedule scheduled schedule-sync schedule-time more host port networks password caps numbers symbols joining phone'.split(' ').map(n=>'settings-'+n),
  'ai-status','ai-live','ai-notice','ai-idle','ai-orca','ai-busy','ai-batch','system-status','system-wait','system-full','system-max','system-unavailable','system-live',
  'system-cpu','system-gpu','system-memory','system-network','system-detail-wait',
  'clock-live','clock-day','clock-night','clock-sync','clock-expired','clock-maximum','clock-midnight',
  'clock-forecast','clock-forecast-live','clock-forecast-cache','clock-forecast-wait','clock-forecast-expired',
  'clock-forecast-empty','clock-forecast-gaps','clock-forecast-extreme']){
  if(!fs.existsSync('build/'+name+'.rgb'))continue;
  const pixels=fs.readFileSync('build/'+name+'.rgb');
  const png=new PNG({width:480,height:480});
  for(let i=0;i<480*480;i++){
    const c=pixels.readUInt16LE(2*i),x=i%480-239.5,y=Math.floor(i/480)-239.5;
    png.data[4*i]=(c>>11)*255/31;
    png.data[4*i+1]=((c>>5)&63)*255/63;
    png.data[4*i+2]=(c&31)*255/31;
    png.data[4*i+3]=x*x+y*y<240*240?255:0;
  }
  fs.writeFileSync('build/'+name+'.png',PNG.sync.write(png));
}
