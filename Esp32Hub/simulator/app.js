const $ = id => document.getElementById(id);
const canvas = document.querySelector('canvas');
const ctx = canvas.getContext('2d',{alpha:false});
const binary = Uint8Array.from(atob('__WASM__'), c => c.charCodeAt(0));
const device = new WebAssembly.Instance(new WebAssembly.Module(binary)).exports;
const frame = new ImageData(new Uint8ClampedArray(device.memory.buffer,device.buffer(),480*480*4),480,480);
const [SETUP,WIFI,PC,RELEASE,READY,REC,ERROR] = [0,1,2,3,4,5,6];
const labels = ['配网预览','正在连接 Wi-Fi','等待电脑连接','请先松开按键','已就绪','正在录音','麦克风异常'];
const switches = [$('network'),$('receiver'),$('microphone')];
const talk = $('talk'), io = $('io'), body = document.body;
let keyboard = false, pointer = null, setup = false, real = false;
let mode = -1, changedAt = 0, lastDraw = 0, started = 0, quick = false;
const held = () => keyboard || pointer!==null;

// Never connect a source to speakers or a network destination.
let audio, stream, meter, waveform, generation=0, audioNote='';
function stopAudio() {
  generation++;
  if (stream) stream.getTracks().forEach(t => t.stop());
  if (audio) audio.close().catch(()=>{});
  audio=stream=meter=waveform=null;
  audioNote='';
}
async function startAudio() {
  stopAudio();
  const token=generation;
  audioNote='等待麦克风授权';
  try {
    audio=new AudioContext();
    audio.resume().catch(()=>{});
    const input=await navigator.mediaDevices.getUserMedia({audio:true});
    if (generation!==token || !held() || mode!==REC) {
      input.getTracks().forEach(t=>t.stop());
      return;
    }
    stream=input;
    meter=audio.createAnalyser();
    meter.fftSize=4096;
    waveform=new Float32Array(meter.fftSize);
    audio.createMediaStreamSource(stream).connect(meter);
    audioNote='仅在本机读取音量，不保存或发送音频';
    input.getAudioTracks()[0].onended=()=>{
      if (generation===token) { stopAudio(); audioNote='麦克风已断开，请松开重试'; }
    };
  } catch {
    if (generation!==token) return;
    stopAudio();
    audioNote='麦克风不可用，请检查权限或改用模拟音量';
  }
}
function peak(now) {
  if (!real) {
    const t=(now-started)/1000;
    const syllable=Math.abs(Math.cos(t*5.2) + .45*Math.sin(t*14));
    return Math.min(32767,Math.round(26+2450*syllable**2*(.6+.4*Math.sin(t*3.4))));
  }
  if (!meter) return 0;
  meter.getFloatTimeDomainData(waveform);
  let max=0;
  for (const sample of waveform) max=Math.max(max,Math.abs(sample));
  return Math.round(max*32768);
}
function hint() {
  if (setup) return '热点与密码仅作示例，点击“退出预览”返回';
  if (quick && mode===READY) return '请持续按住按钮或空格键，说完后松开';
  if (mode===RELEASE) return '连接已恢复，松开后再按住说话';
  if (mode===WIFI) return '打开 Wi-Fi 连接开关，模拟恢复联网';
  if (mode===PC) return '打开电脑接收端开关，模拟连接成功';
  if (mode===ERROR) return '打开麦克风开关，模拟恢复正常';
  if (real) return audioNote || '按住时读取本机音量，不保存或发送音频';
  return '仅本机预览，不发送音频';
}
function draw(reset=false) {
  const now=performance.now();
  const down=held();
  const amplitude=mode===REC && down ? peak(now) : 0;
  const next=device.step(now,down,...switches.map(s=>s.checked),amplitude,setup,reset);
  const changed = next!==mode || reset;
  if (changed) {
    mode=next;
    changedAt=now;
    body.dataset.mode=mode;
    if (mode===REC) {
      started=now;
      if (real) startAudio();
    } else stopAudio();
    talk.querySelector('strong').textContent=setup ? '退出预览' :
      mode===REC ? '松开结束' : mode===RELEASE ? '松开按键' : '按住说话';
    talk.querySelector('kbd').textContent=setup ? 'Esc' : 'Space';
    talk.setAttribute('aria-keyshortcuts', setup?'Escape':'Space');
    for (const el of [...switches,$('fake'),$('real'),io]) el.disabled=setup;
  }
  if (!gallery.render(now,amplitude,changed) && (changed || (mode===REC && now-lastDraw>=32))) {
    ctx.putImageData(frame,0,0);
    lastDraw=now;
  }
  const title = mode===REC && held() && real && !meter ?
    (audio ? '等待授权' : '麦克风不可用') : labels[mode];
  if ($('status').textContent!==title) $('status').textContent=title;
  body.classList.toggle('held',down);
  body.classList.toggle('dim',mode!==REC && !setup && now-changedAt>=30000);
  const message=hint();
  if ($('hint').textContent!==message) $('hint').textContent=message;
}
function source(useReal) {
  real=useReal;
  $('fake').setAttribute('aria-pressed',String(!real));
  $('real').setAttribute('aria-pressed',String(real));
  if (real && mode===REC && held()) startAudio();
  else stopAudio();
  draw();
}
function clearKeys() {
  keyboard=false;
  pointer=null;
  quick=false;
  stopAudio();
  draw(true);
}
function preview(value) {
  setup=value;
  $('setup').setAttribute('aria-pressed',String(setup));
  $('setup').textContent=setup?'退出预览':'配网预览';
  clearKeys();
}
function press() {
  quick=false;
  if (mode===REC && real && !audio) startAudio();
  draw();
}
function release() {
  if (!held()) {
    quick=mode===READY;
    stopAudio();
  }
  draw();
}
for (const el of [talk,io]) {
  el.onpointerdown=e=>{
    if (setup || e.button!==0 || pointer!==null) return;
    el.setPointerCapture(e.pointerId);
    pointer=e.pointerId;
    press();
  };
  el.onpointerup=el.onpointercancel=el.onlostpointercapture=e=>{
    if (pointer!==e.pointerId) return;
    pointer=null;
    release();
  };
  el.oncontextmenu=e=>e.preventDefault();
}
talk.onclick=()=>{ if (setup) preview(false); };
window.addEventListener('keydown',e=>{
  if (gallery.key(e)) return;
  if (e.code==='Escape') { preview(false); return; }
  if (e.code!=='Space' || e.altKey || e.ctrlKey || e.metaKey) return;
  e.preventDefault();
  if (setup || e.repeat || keyboard) return;
  keyboard=true;
  press();
});
window.addEventListener('keyup',e=>{
  if (e.code!=='Space' || !keyboard) return;
  e.preventDefault();
  keyboard=false;
  release();
});
window.addEventListener('blur',()=>{ if (held()) clearKeys(); });
window.addEventListener('pagehide',clearKeys);
document.addEventListener('visibilitychange',()=>{ if (document.hidden) clearKeys(); });
switches.forEach(s=>{
  s.onchange=()=>{quick=false; draw();};
  s.onkeydown=e=>{if (e.key==='Enter') s.click();};
});
$('real').onclick=()=>source(true);
$('fake').onclick=()=>source(false);
$('setup').onclick=()=>preview(!setup);
$('reset').onclick=()=>{
  switches.forEach(s=>s.checked=true);
  preview(false);
  source(false);
};
draw(true);
gallery.start();
// Poll quickly through debounce and key transitions, then coast when idle.
let tick;
function schedule() {
  clearTimeout(tick);
  const active=held() || mode===REC || mode===RELEASE || performance.now()-changedAt<60;
  tick=setTimeout(()=>{ draw(); schedule(); },active ? 12 : gallery.animating() ? 50 : 250);
}
schedule();
// Routing and loss of focus reset the key. Observe the stable release
// immediately after either reset, before going back to idle polling.
for (const event of ['keydown','pointerdown','change','click','hashchange','blur','focus'])
  window.addEventListener(event,schedule);
document.addEventListener('visibilitychange',schedule);
