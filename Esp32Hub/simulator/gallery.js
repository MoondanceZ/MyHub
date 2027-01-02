// Level history for F. Each pair trails the center by another 64 ms.
// Interpolate in elapsed time so changes in browser frame rate do not
// speed up or slow down the waveform. Only scalar peaks are retained.
class VoiceTrail {
  constructor(){ this.clear(); }
  clear(){
    this.history=[];
    this.envelope=0;
    this.lastTime=null;
  }
  sample(now,peak){
    if(this.lastTime!==null && now-this.lastTime>350) this.clear();
    const dt=this.lastTime===null ? 32 : now-this.lastTime;
    this.lastTime=now;
    // Suppress quiet room noise visually. No gain is applied to the audio.
    const target=peak<=96 ? 0 : Math.min(1,Math.log(peak/96)/Math.log(64));
    const tau=target>this.envelope ? 22 : 82;
    this.envelope+=(target-this.envelope)*(1-Math.exp(-dt/tau));
    if(this.envelope<.015) this.envelope=0;
    const h=this.history;
    h.push({time:now,value:this.envelope});
    while(h.length>1 && h[1].time<=now-448) h.shift();
    return this.window(now,5,64);
  }
  window(now,count,spacing){
    const h=this.history;
    return Array.from({length:count},(_,n)=>{
      const delay=n*spacing;
      const time=now-delay;
      if(time<h[0].time) return 0;
      const i=h.findIndex(p=>p.time>=time);
      if(i===0) return h[0].value;
      const a=h[i-1], b=h[i];
      return a.value+(b.value-a.value)*(time-a.time)/(b.time-a.time);
    });
  }
}

const gallery = (() => {
  const byId=id=>document.getElementById(id);
  const ids=Object.keys(Faces.themes);
  const series=id=>Faces.themes[id]?.wave?'waves':Faces.themes[id]?.minimal?'minimal':'styles';
  const number=id=>id.padStart(2,'0');
  let group=ids;
  const screens={};
  const lab=byId('lab');
  const trail=new VoiceTrail();
  const choices=[...document.querySelectorAll('#waveChoices button')];
  const styleIds=choices.map(button=>button.dataset.id);
  const preference='s3voice.wave.v1';
  function savedStyle(){
    try{
      const value=localStorage.getItem(preference);
      if(styleIds.includes(value)) return value;
    }catch{}
    return '3';
  }
  function choose(id){
    if(mode!==READY || held() || !styleIds.includes(id) || selected===id) return;
    location.hash='theme-'+id;
  }
  for(const button of choices) button.onclick=()=>choose(button.dataset.id);
  let canStore=true;
  let voiceOnly=false, waves=false, lastMessage='', audioStart=0, sourceId=-1;
  let active=false, selected='', enlarged='', last=-100, level=0;
  for (const id of ids) {
    const a=document.createElement('a');
    a.href='#'+id;
    a.className='face';
    a.innerHTML='<div class="bezel"><canvas width="480" height="480"></canvas></div>'+
      '<div class="caption"><b>'+(Faces.themes[id].wave?number(id):id)+'</b><i>/</i>'+Faces.themes[id].name+'</div>';
    byId('screens').append(a);
    screens[id]=a.querySelector('canvas');
  }
  function cycle(step) {
    location.hash=group[(group.indexOf(enlarged)+step+group.length)%group.length];
  }
  byId('prev').onclick=()=>cycle(-1);
  byId('next').onclick=()=>cycle(1);
  function route(){
    const target=location.hash.slice(1)||(body.dataset.start==='player'?'theme-'+savedStyle():body.dataset.start);
    enlarged=ids.includes(target)?target:'';
    const wasActive=active;
    active=['styles','minimal','waves'].includes(target)||!!enlarged;
    selected=ids.find(id=>target==='theme-'+id)||'';
    const current=enlarged||selected;
    const family=current?series(current):target;
    waves=family==='waves';
    const minimal=family==='minimal'||waves;
    voiceOnly=waves||current==='F';
    const configurable=!!selected && voiceOnly;
    byId('waveOptions').hidden=!configurable;
    if(configurable){
      try{localStorage.setItem(preference,selected);}
      catch{canStore=false;}
      for(const button of choices) button.setAttribute('aria-pressed',String(button.dataset.id===selected));
    }
    body.classList.toggle('voicePreview',!!selected && voiceOnly);
    document.querySelector('header h1').textContent=selected && voiceOnly?
      (waves?Faces.themes[selected].name+' · 声纹':'声纹预览'):'设备模拟器';
    group=ids.filter(id=>series(id)===family);
    const home=minimal?'#'+family:'#styles';
    lab.classList.toggle('minimal',minimal);
    lab.classList.toggle('waves',waves);
    lab.querySelector('.labHead span').textContent=waves?'声纹实验室':'屏幕实验室';
    byId('waveLink').hidden=family!=='minimal';
    byId('series').href=family==='minimal'?'#styles':'#minimal';
    byId('series').textContent=family==='minimal'?'极客系列 ↗':'简约系列 ↗';
    byId('stylesLink').href=home;
    lab.querySelector('.labTitle a').href=home;
    lab.querySelector('.labControls small').textContent=minimal&&!enlarged?
      '点击屏幕放大，按住空格体验录音':'模拟音量　·　仅本机预览';
    last=-100;
    lab.hidden=!active;
    body.classList.toggle('inLab',active);
    lab.classList.toggle('detail',!!enlarged);
    document.title='S3Voice · '+(active?(waves?'声纹实验室':'屏幕实验室'):
      voiceOnly?'声纹预览':'设备模拟器');
    lab.querySelector('h3').textContent=enlarged?
      (waves?number(enlarged):enlarged)+'　/　'+Faces.themes[enlarged].name:'选择屏幕风格';
    byId('applyStyle').href='#theme-'+enlarged;
    for(const id of ids) {
      const link=screens[id].closest('a');
      link.hidden=enlarged ? enlarged!==id : !group.includes(id);
      link.href=enlarged?home:'#'+id;
      link.setAttribute('aria-label',enlarged?'返回对比':'放大 '+id+' '+Faces.themes[id].name);
    }
    if(wasActive!==active) {
      byId(active?'labTalk':'simTalk').append(talk);
      switches.forEach(s=>s.checked=true);
      real=false;
      $('fake').setAttribute('aria-pressed','true');
      $('real').setAttribute('aria-pressed','false');
      preview(false);
    }
    draw(!active && !wasActive && !held());
    window.scrollTo(0,0);
  }
  function key(e){
    if (!active || e.altKey || e.ctrlKey || e.metaKey) return false;
    const key=e.key.toUpperCase();
    if(ids.includes(key)) location.hash=key;
    else if(enlarged && e.key==='Escape') location.hash=lab.querySelector('.labTitle a').hash;
    else if(enlarged && ['ArrowLeft','ArrowRight'].includes(e.key))
      cycle(e.key==='ArrowLeft'?-1:1);
    else return false;
    e.preventDefault();
    return true;
  }
  function render(now,amplitude,changed) {
    const rec=mode===REC;
    // While IO18 release is being debounced, preserve the last good frame.
    if(voiceOnly && rec && !held() && !changed && last>=0) return true;
    const invalidSource=rec && held() && real && !meter;
    const message=invalidSource ? (audio?'等待授权':'麦克风不可用') :
      mode===WIFI?'等待 Wi-Fi':mode===PC?'等待电脑连接':
      mode===RELEASE?'请先松开':mode===ERROR?'麦克风异常':'';
    const newInput=sourceId!==generation || lastMessage!==message;
    if(changed || newInput){
      trail.clear();
      sourceId=generation;
      lastMessage=message;
      audioStart=now;
    }
    if(voiceOnly && selected && (changed||last<0)){
      for(const button of choices) button.disabled=mode!==READY;
      byId('waveNote').textContent=mode!==READY?'就绪后可切换':canStore?'待机时在此选择':'仅本次预览有效';
    }
    if ((!active && !selected) || mode===SETUP || (!voiceOnly && mode!==READY && !rec)) return false;
    if(!changed && !newInput && last>=0 && ((voiceOnly && !rec) || now-last<(voiceOnly ? 32 : 48))) return true;
    const resetPanel=last<0 || newInput || changed;
    last=now;
    if(changed) level=0;
    const target=Math.min(1,Math.log1p(amplitude/64)/4.25);
    level+=(target-level)*(target>level ? .8 : .34);
    const seconds=Math.floor((now-(voiceOnly && real ? audioStart : started))/1000);
    if(voiceOnly && selected && !message){
      device.paintWave(styleIds.indexOf(selected),rec,seconds,amplitude,now,resetPanel);
      ctx.putImageData(frame,0,0);
      return true;
    }
    const timer=[Math.floor(seconds/60),seconds%60].map(n=>String(n).padStart(2,'0')).join(':');
    const showTrail=voiceOnly || (active && !enlarged && group.includes('F'));
    const voice=showTrail && rec && !invalidSource ? trail.sample(now,amplitude) : null;
    const trace=voice && waves ? trail.window(now,29,16) : null;
    const data={t:now*.001,rec,level,timer,voice,message,trace};
    if(active){
      for(const id of group) if(!enlarged||enlarged===id) Faces.paint(screens[id],id,data);
      const message=rec?'正在录音　'+timer:'已就绪';
      if(byId('labState').textContent!==message) byId('labState').textContent=message;
    } else Faces.paint(canvas,selected,data);
    return true;
  }
  function start(){
    window.addEventListener('hashchange',route);
    route();
  }
  return {key,render,start,animating:()=>!voiceOnly && (active || (!!selected && mode===READY && !body.classList.contains('dim')))};
})();
