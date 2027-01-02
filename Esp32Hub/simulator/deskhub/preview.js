// UI design study. State is in memory only. No audio capture, network or desktop API.
const $=s=>document.querySelector(s), app=$('#app'), modal=$('dialog');
const nav=['概览','AI 会话','声音桥接','设备管理','通知中心','系统监控','扩展中心','设置'];
const glyphs=['House','MessageSquareMore','AudioLines','Monitor','Bell','Activity','Blocks','Settings'];
const styles=['云蓝','夜航','陶土'], css=['blue','night','clay'];
const tasks=[
 ['Codex','DeskHub Core','固件编译','运行中','04:32','Orca'],
 ['Antigravity','Audio Bridge','检查桥接设备','待确认','02:18','Hooks'],
 ['DeepSeek Harness','Device Link','检查设备连接','已完成','00:56','插件'],
 ['ChatGPT','S3 Monitor','整理界面方案','空闲','—','会话示例']
];
const metrics=[['CPU','Cpu','Ryzen 5 5600','54 °C'],['GPU','Gpu','Radeon RX 560','46 °C'],['内存','MemoryStick','32 GB DDR4','28.5 GB']];
const notices=[['09:24:10','声音桥接已连接','ESP32-S3 → VB-Audio CABLE','Mic'],['09:17:03','设备上线','ESP32-S3 · 电量 86%','Wifi'],['09:12:46','DeepSeek Harness 已完成','检查设备连接 · 00:56','CircleCheck']];
const pref={'登录后启动':true,'关闭时最小化到托盘':true,'任务完成提醒':true,'等待授权提醒':true,'提示音':true,'推送到桌面屏':true,'免打扰':false,'电脑监控':true,'AI 事件':true,'声音桥接':true,'天气':false,'番茄时钟':false,'服务器状态':false};
const hash=new URLSearchParams(location.hash.slice(1));
let theme=[0,1,2].includes(+hash.get('style')-1)?+hash.get('style')-1:0,page=Number(hash.get('page'))||0;
if(!nav[page])page=0;
let input='ESP32-S3',output='CABLE Input',hotkey='Alt + Q',volume=76,on=true,live=false,unread=2,range=60,filter='全部',wave=0,brightness=75,clock=272,values=[25,5,89],serial=0,toastTimer,screen='系统负载',capture=false,selected=0,zoom=false;
const ico=(n,size='1.35em')=>`<svg aria-hidden="true" width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.85" stroke-linecap="round" stroke-linejoin="round">${art.icons[n]||''}</svg>`;
const btn=(id,label,cls='',title='')=>`<button type="button" data-do="${id}" class="${cls}" ${title?'title="'+title+'" aria-label="'+title+'"':''}>${label}</button>`;
const dot=(label,color='var(--ok)')=>`<span class="dot" style="--dot:${color}">${label}</span>`;
const color=['var(--ok)','var(--warn)','var(--accent)','var(--dim)'];
const head=(title,actions='')=>`<div class="head"><h1>${title}</h1><div class="flex">${actions}</div></div>`;
const row=(label,control,help='')=>`<div class="setting"><div>${label}${help?'<small>'+help+'</small>':''}</div>${control}</div>`;
const select=(key,opts,v)=>`<label class="select"><select aria-label="${key}" data-control="${key}">${opts.map(x=>`<option ${x==v?'selected':''}>${x}</option>`).join('')}</select>${ico('ChevronDown','1em')}</label>`;
const slider=(key,v)=>`<label class="slider"><input type="range" aria-label="${key}" data-control="${key}" value="${v}"><output>${v}%</output></label>`;
const toggle=k=>btn('toggle:'+k,'<i></i>','toggle '+(pref[k]?'yes':''),k+' · '+(pref[k]?'已开启':'已关闭'));
function mark(){
 if(theme===1)return ico('Activity','1.4em');
 return `<svg width="1.35em" height="1.35em" viewBox="0 0 40 40">${theme===0?
 [19,11,3].map((y,i)=>`<path fill="${['#004ac5','#137cf4','#30baff'][i]}" stroke="#e5f2ff" stroke-width="1.6" d="M2 ${y+7}L20 ${y-2}L38 ${y+7}V${y+10}L20 ${y+19}L2 ${y+10}Z"/>`).join(''):
 '<path fill="#EE6829" d="M20 1L39 11L20 22L1 11Z"/><path fill="#FF884E" d="M1 11L20 22V40L1 30Z"/><path fill="#C43E12" d="M20 22L39 11V30L20 40Z"/>'}</svg>`
}
function tabs(rail=false){
 return `<nav class="${rail?'rail':'mainnav'}">${nav.map((v,i)=>btn('page:'+i,(theme===2&&!rail?'':ico(glyphs[i]))+(rail?'':v)+(i===4&&unread?'<i class="badge"></i>':''),i===page?'selected':'',v)).join('')}</nav>`
}
const timer=n=>String(Math.floor(n/60)).padStart(2,'0')+':'+String(n%60).padStart(2,'0');
function logo(i){
 const shape=theme===2&&i<2?ico(i?'Layers':'CodeXml','1.75em'):art.logos[i].replaceAll('lobe-',`lobe${++serial}-`);
 return `<span class="logo l${i}">${shape}</span>`
}
function taskRows(full=false){
 const count=tasks.filter(t=>['运行中','待确认'].includes(t[3])).length;
 const name=theme===1&&!full?ico('MessageSquareMore')+'AI 会话':'AI 会话';
 return `<section class="card tasks ${full?'all':''}">${full?'':`<div class="line"><h2>${name}</h2>${btn('page:1',theme===2?count+' 项进行中':'全部会话'+ico('ChevronRight','1em'),'link')}</div>`}
 ${theme===1&&!full?'<div class="task listhead"><span>#</span><span>工具</span><span>状态</span><span>运行时间</span></div>':''}
 ${tasks.map(([tool,project,work,status,time,via],i)=>{
 if(full&&filter!=='全部'&&filter!==status)return '';
 return btn('task:'+i,`${theme===1&&!full?'<span>'+(i+1)+'</span>':''}<div class="flex">${logo(i)}<div class="caption"><strong>${tool}</strong>${theme!==1||full?'<small>'+project+(full?' · '+work:'')+'</small>':''}</div></div>${full?'<span class="via">'+via+'</span>':''}${dot(status,status==='已完成'?color[2]:color[i===0&&status==='运行中'?0:i])}<time ${i===0?'data-clock':''}>${i===0?timer(clock):time}</time>${full?ico('ChevronRight','1em'):''}`,'task')
 }).join('')}</section>`
}
const waveData=[[12,21,18,33,24,47,37,57,39,28,34,22,31],[13,9,20,18,13,17,23,18,13,19,14,18],[24,39,35,55,64,59,57,74,58,56,72,81]];
function chart(i,large=false){
 const col=large?'var(--accent)':`var(--m${i})`,id='fill'+(++serial);
 let points=large?Array.from({length:range===60?64:86},(_,k)=>Math.max(3,Math.min(100,values[i]+Math.sin(k*1.83)*4+Math.sin(k*3)*4+Math.sin(k*.54)*5+(k===26?23:k%13===4?10:0)-3))):waveData[i];
 let w=large?640:180,h=large?180:90,step=w/(points.length-1),d='M0 '+(h-points[0]*h/100);
 points.slice(1).forEach((v,k)=>{let x=(k+1)*step,y=h-v*h/100,mid=x-step/2;d+=large?` L${x} ${y}`:` C${mid} ${h-points[k]*h/100} ${mid} ${y} ${x} ${y}`});
 let svg=`<svg class="graph" viewBox="0 0 ${w} ${h}" preserveAspectRatio="none"><defs><linearGradient id="${id}" x2="0" y2="1"><stop stop-color="${col}" stop-opacity=".53"/><stop offset="1" stop-color="${col}" stop-opacity=".06"/></linearGradient></defs><path d="${d} L${w} ${h} H0Z" fill="url(#${id})"/><path d="${d}" fill="none" stroke="${col}" stroke-linejoin="round" stroke-width="${large?3:2.4}"/></svg>`;
 if(!large)return svg;
 return `<div class="plot"><div class="yaxis">${[100,80,60,40,20,0].map(n=>'<span>'+n+'%</span>').join('')}</div><div class="gridplot">${svg}</div><div class="xaxis">${Array.from({length:7},(_,k)=>'<span>'+Math.round((6-k)*range/6)+'s</span>').join('')}</div></div>`
}
function tile(i){
 let [name,icon]=metrics[i];
 return btn('metric:'+i,`<div class="tileico">${ico(icon,'2.1em')}</div><div class="number"><span>${name}</span><strong>${values[i]}%</strong></div>${chart(i)}`,'card tile t'+i)
}
function blockMeter(v){
 return `<div class="meter"><div style="width:${v}%"></div></div>`
}
function bars(n=42){
 return `<div class="bars">${Array.from({length:n},(_,i)=>`<i style="--h:${Math.round(12+76*Math.pow(Math.sin(i*.26+.4),4)*(.54+Math.cos(i*2.1)*.22+Math.sin(i*1.5)*.25))}%;--k:${(i%13)*-.06}s"></i>`).join('')}</div>`
}
const battery=()=>`<span class="battery">${ico('BatteryFull','1.4em')} 86% ${ico('Wifi','1.2em')}</span>`;
const routeInfo=()=>`<span class="route">${input}${ico('ArrowRight','1.15em')}${output}</span>`;
const listenState=()=>dot(on?'监听中':'已停止',on?'var(--ok)':'var(--dim)');
const keycap=()=>btn('shortcut',hotkey,'keycap','修改按住说话快捷键');
function push(){return `<div class="push">${btn('talk',ico('Mic')+'<span>按住说话</span>','primary talk')+keycap()}</div>`}
function device(){
 return `<div class="device"><div class="glass"><svg viewBox="0 0 220 220"><path d="M19 107A91 91 0 0 1 201 107" fill="none" stroke="#253838" stroke-width="9" stroke-linecap="round"/><path d="M19 107A91 91 0 0 1 45.65 42.65" fill="none" stroke="#70f9d3" stroke-width="9" stroke-linecap="round"/></svg><span>CPU</span><strong>${values[0]}%</strong><div>${chart(0)}</div></div></div>`
}
const pin=()=>`<div class="panelpath"><div>${ico(input==='ESP32-S3'?'Mic':'Smartphone','2.1em')}<div><strong>${input}</strong><small>Wi-Fi · 电量 ${input==='ESP32-S3'?86:72}%</small></div></div>${ico('ArrowRight','1.7em')}<div>${ico('Cable','2.1em')}<div><strong>${output}</strong><small>VB-Audio CABLE</small></div></div></div>`;
function bridgeBlock(){
 return `<section class="card compact"><div class="line"><h2>${theme===1?ico('AudioLines'):''}声音桥接</h2>${btn('page:2',listenState(),'link')}</div>${theme===1?pin()+blockMeter(on?64:0):routeInfo()+bars(44)}${push()}${theme===2?battery():''}</section>`
}
function statsPanel(i){
 let [label,icon,hw,temp]=metrics[i];
 return `<section class="card telemetry"><div class="summary"><div class="flex">${ico(icon)}<b>${label}</b><small>${hw}</small></div><strong>${values[i]}%</strong>${(i===0?[['当前频率','4.31 GHz'],['温度',temp],['功耗','49.1 W']]:i===1?[['显存','2.94 GB'],['温度',temp],['功耗','11.7 W']]:[['已使用','28.5 GB'],['可用','3.4 GB'],['容量','32 GB']]).map(([n,v])=>`<div class="pair"><span>${n}</span>${v}</div>`).join('')}</div>${chart(i,true)}<div class="sideStats">${metrics.map(([n,s],j)=>j===i?'':btn('metric:'+j,`<div>${ico(s)} ${j===2?'RAM':n}</div><div class="line"><strong>${values[j]}%</strong>${chart(j)}</div>`)).join('')}</div></section>`
}
const period=()=>select('时间范围',['最近 60 秒','最近 5 分钟'],range===60?'最近 60 秒':'最近 5 分钟');
function overview(){
 if(theme===0)return head('系统概览',dot('系统在线')+btn('refresh',ico('RefreshCw'),'plain','刷新演示数据'))+
 `<div class="tiles">${[0,1,2].map(tile).join('')}</div><div class="bluegrid">${taskRows()}<section class="card devicecard"><h2>我的设备</h2>${device()}<strong>ESP32-S3</strong>${battery()}${btn('page:3','管理设备','tint')}</section><section class="card minisound">${btn('page:2',`<div class="tileico">${ico('Mic','2.15em')}</div><div><h2>声音桥接</h2>${routeInfo()}</div>`)}${bars(18)}${keycap()}</section></div>`;
 if(theme===1)return head('实时监控',period())+statsPanel(0)+`<div class="nightgrid">${taskRows()}${bridgeBlock()}</div>`;
 return `<div class="paper"><div class="paperMain"><div class="bigtime"><strong>09:29</strong><span>12月18日　星期五</span></div>${taskRows()}<div class="recent"><h2>最近通知</h2>${notices.slice(0,2).map(([at,n,m])=>btn('page:4',`<time>${at}</time><span>${n} · ${m}</span>`)).join('')}</div></div><aside><h2>系统负载</h2>${metrics.map(([n],i)=>btn('metric:'+i,`<div class="line"><b>${i===2?'RAM':n}</b>${values[i]}%</div>${blockMeter(values[i])}`,'loadrow')).join('')}${bridgeBlock()}</aside></div>`
}
function listening(){return btn('listen',ico(on?'Pause':'Play','1.1em')+(on?'停止监听':'开始监听'),on?'plain':'primary')}
function voice(){
 return head('声音桥接',listenState()+listening())+`<div class="voicegrid"><section class="card flow"><h2>音频通道</h2>${pin()}<div class="line level"><span>输入电平</span><small id="level">${on?'等待按键':'未监听'}</small></div>${bars(65)}${push()}</section>
 <section class="card join"><h2>手机连接</h2><div class="qr">${art.qr}</div><strong>192.0.2.18</strong><small>监听端口　8765</small><p>连接码仅作演示</p></section>
 <section class="card settings"><h2>桥接设置</h2>${row('输入设备',select('输入设备',['ESP32-S3','Xiaomi 手机'],input))}${row('桥接输出',select('桥接输出',['CABLE Input','CABLE In 16ch'],output))}${row('输出音量',slider('输出音量',volume))}${row('按住说话快捷键',keycap())}</section>
 <section class="card instructions"><h2>连接状态</h2>${row('接收服务',listenState())}${row('音频格式','16 kHz · PCM16') }${row('通道','单声道')}<p>在 Windows 中选择 CABLE Output 作为麦克风，并将输入法的按住说话快捷键设为 ${hotkey}。</p></section></div>`
}
function pageContent(){
 if(page===0)return overview();
 if(page===1)return head('AI 会话',btn('finish',ico(tasks[0][3]==='运行中'?'CircleCheck':'RotateCcw')+(tasks[0][3]==='运行中'?'模拟完成':'重新演示'),'primary'))+`<div class="filters">${['全部','运行中','待确认','已完成','空闲'].map(x=>btn('filter:'+x,x,filter===x?'tint':'')).join('')}</div>${taskRows(true)}<section class="card settings"><h2>会话提醒</h2>${row('任务完成后通知',toggle('任务完成提醒'))}${row('等待授权时通知',toggle('等待授权提醒'))}</section>`;
 if(page===2)return voice();
 if(page===3)return head('设备管理',dot('2 台在线'))+`<div class="columns devices"><section class="card devicecard"><h2>ESP32-S3</h2>${device()}${battery()}<small>2.16″ AMOLED　480 × 480</small>${btn('test','预览完成提醒','tint')}</section><section class="card settings"><h2>桌面屏设置</h2>${row('默认页面',select('默认页面',['系统负载','会话总览','专注计时'],screen))}${row('屏幕亮度',slider('屏幕亮度',brightness))}${row('声纹样式',select('声纹样式',['九柱','流光','点阵','回声','声线'],['九柱','流光','点阵','回声','声线'][wave]))}${row('接收 AI 通知',toggle('推送到桌面屏'))}<h2>其他设备</h2>${row('Xiaomi 手机',dot('在线'),'Wi-Fi · 电量 72%')}${btn('page:2',ico('Mic')+'声音桥接','plain')}</section></div>`;
 if(page===4)return head('通知中心',btn('read',ico('CheckCheck')+'全部已读','plain'))+`<section class="card inbox">${notices.map(([t,n,m,g],k)=>btn('notice:'+k,`<div class="tileico">${ico(g)}</div><div class="caption"><strong>${n}</strong><small>${m}</small></div><time>${t}</time>${k<unread?'<i class="new"></i>':'<i></i>'}`)).join('')}</section><section class="card settings"><h2>通知偏好</h2>${row('提示音',toggle('提示音'))}${row('免打扰',toggle('免打扰'),'开启后仅保留通知记录')}</section>`;
 if(page===5)return head('系统监控',period()+btn('refresh',ico('RefreshCw'),'plain','刷新演示数据'))+statsPanel(selected)+`<div class="tiles">${[0,1,2].map(tile).join('')}</div><section class="card settings"><h2>本机资源</h2>${row('存储空间','C:　235 GB 可用　/　D:　47 GB 可用') }${row('网络速度','↓ 4.3 MB/s　　　 ↑ 280 KB/s')}</section>`;
 if(page===6)return head('扩展中心')+'<div class="extensions">'+[['电脑监控','Cpu','采集处理器、显卡与内存使用情况'],['AI 事件','MessageSquareMore','汇总工具的会话与完成提醒'],['声音桥接','AudioLines','将无线麦克风接入 CABLE'],['天气','Sun','在桌面副屏显示天气预报'],['番茄时钟','Timer','专注倒计时与休息提醒'],['服务器状态','Server','查看 Linux 主机负载']].map(([n,g,desc])=>`<section class="card"><div class="line"><div class="tileico">${ico(g,'1.9em')}</div>${toggle(n)}</div><h2>${n}</h2><small>${desc}</small></section>`).join('')+'</div>';
 return head('设置')+`<section class="card settings"><h2>常规</h2>${row('登录后启动',toggle('登录后启动'))}${row('关闭时最小化到托盘',toggle('关闭时最小化到托盘'))}${row('界面风格',select('界面风格',styles,styles[theme]))}${row('提示音',toggle('提示音'))}</section><section class="card settings"><h2>本地服务</h2>${row('设备 API','9527') }${row('声音桥接','8765') }${row('通知中心',btn('page:4','管理提醒'+ico('ChevronRight','1em'),'link'))}</section><p>演示模式下所有设置仅在本次预览生效，不修改系统配置。</p>`
}
function render(){
 serial=0;document.body.className=css[theme]+(zoom?' enlarged':'')+(on?'':' stopped');
 const anchor='style='+(theme+1)+'&page='+page;
 if(location.hash!=='#'+anchor)location.hash=anchor;
 app.innerHTML=`<header><div class="brand">${mark()}DeskHub</div><div class="styles">${styles.map((x,i)=>btn('style:'+i,`<i></i>0${i+1} ${x}`,i===theme?'chosen':'')).join('')}</div><div class="chrome"><span>演示模式</span>${btn('min',ico('Minus'),'','最小化')+btn('zoom',ico(zoom?'Minimize2':'Square','1em'),'','切换窗口尺寸')+btn('close',ico('X'),'','关闭窗口')}</div></header>
 ${tabs()}${theme===2?tabs(true):''}
 <main class="p${page}">${pageContent()}</main><footer>${dot('服务正常')}<span>API　9527</span><span>桥接　8765</span><small>${live?'音频传输中':on?'':'监听已停止'}</small><span>DeskHub　0.1</span></footer>`;
 document.querySelectorAll('.talk').forEach(b=>b.disabled=!on);
}
function toast(t){clearTimeout(toastTimer);$('#toast').textContent=t;$('#toast').className='visible';toastTimer=setTimeout(()=>$('#toast').className='',2400)}
function show(title,body,act='dismiss',lbl='知道了'){
 modal.innerHTML=`<div class="line"><h2>${title}</h2>${btn('dismiss',ico('X'),'','关闭')}</div>${body}<div class="end">${btn(act,lbl,'primary')}</div>`;modal.showModal()
}
const complete=()=>{const ok=tasks[0][3]==='运行中';tasks[0][3]=ok?'已完成':'运行中';filter='全部';
 if(ok&&pref['任务完成提醒']){notices.unshift(['09:29:00','Codex 已完成','固件编译 · '+timer(clock),'CircleCheck']);unread++;if(!pref['免打扰'])toast('Codex　固件编译已完成 · '+timer(clock))}
 else if(!ok)clock=272
};
function hold(v){
 if(live===v||v&&!on)return;
 live=v;document.body.classList.toggle('live',v);
 document.querySelectorAll('.talk span').forEach(s=>s.textContent=v?'松开结束':'按住说话');
 if($('#level'))$('#level').textContent=v?'模拟传输 · '+volume+'%':'等待按键'
}
document.addEventListener('pointerdown',e=>{let t=e.target.closest('.talk');if(t&&e.button===0){t.setPointerCapture(e.pointerId);hold(true)}});
for(const ev of ['pointerup','pointercancel','lostpointercapture','blur'])window.addEventListener(ev,()=>hold(false));
document.addEventListener('keydown',e=>{
 if(capture){e.preventDefault();if(e.key==='Escape'){capture=false;modal.close();return}
 if(/^[a-z0-9]$/i.test(e.key)&&(e.ctrlKey||e.altKey||e.shiftKey)){
 hotkey=[e.ctrlKey?'Ctrl':'',e.altKey?'Alt':'',e.shiftKey?'Shift':'',e.key.toUpperCase()].filter(Boolean).join(' + ');capture=false;modal.close();render();toast('演示快捷键已更新')}return}
 if(!modal.open&&e.target.closest('.talk')&&[' ','Enter'].includes(e.key)){e.preventDefault();hold(true)}
});
window.addEventListener('keyup',()=>hold(false));modal.onclose=()=>capture=false;
document.addEventListener('click',e=>{
 const t=e.target.closest('[data-do]');if(!t)return;
 const [action,arg]=t.dataset.do.split(':');
 if(action==='talk')return;
 if(modal.open){modal.close();capture=false}
 switch(action){
 case 'dismiss':return;
 case 'style':theme=+arg;break;
 case 'page':page=+arg;filter='全部';break;
 case 'metric':page=5;selected=+arg;break;
 case 'listen':on=!on;toast(on?'已模拟开始监听':'已模拟停止监听');break;
 case 'toggle':pref[arg]=!pref[arg];toast(arg+(pref[arg]?'已开启':'已关闭')+' · 仅预览');break;
 case 'refresh':values=[20+Math.floor(Math.random()*20),2+Math.floor(Math.random()*13),83+Math.floor(Math.random()*10)];toast('已更新演示数据');break;
 case 'task':{let [tool,project,work,status,time,via]=tasks[+arg];show(tool,row('项目',project)+row('当前任务',work)+row('状态',status)+row('来源',via)+row('用时',arg==='0'?timer(clock):time),arg==='0'?'finish':'dismiss',arg==='0'?(status==='运行中'?'模拟完成':'重新演示'):'关闭');return}
 case 'read':unread=0;toast('全部通知已读');break;
 case 'notice':{let [tm,n,m]=notices[+arg];if(+arg<unread){notices.splice(+arg,1);unread--;notices.splice(unread,0,[tm,n,m,n.includes('桥接')?'Mic':'CircleCheck'])}render();show(n,'<p>'+m+'</p><small>'+tm+'</small>');return}
 case 'filter':filter=arg;break;
 case 'finish':complete();break;
 case 'shortcut':show('按住说话快捷键','<p>按下新的组合键，例如 Ctrl + Q。按 Esc 取消。</p><kbd>'+hotkey+'</kbd>','dismiss','取消');capture=true;return;
 case 'test':show('桌面屏提醒','<div class="alertDial">'+ico('CircleCheck','4em')+'<b>Codex</b><strong>任务完成</strong><span>固件编译 · 04:32</span></div>');return;
 case 'zoom':zoom=!zoom;break;
 case 'close':case 'min':show('DeskHub',action==='close'&&!pref['关闭时最小化到托盘']?'<p>这是设计预览。关闭此标签页即可结束演示。</p>':'<p>已模拟收起到系统托盘。桌面版将保留后台服务。</p>','dismiss','返回预览');return;
 }
 render()
});
document.addEventListener('input',e=>{let t=e.target;if(t.type==='range'){t.nextElementSibling.textContent=t.value+'%';if(t.dataset.control==='输出音量')volume=t.value;else brightness=t.value}});
document.addEventListener('change',e=>{
 const t=e.target;if(t.tagName!=='SELECT')return;
 switch(t.dataset.control){
 case '输入设备':input=t.value;break;
 case '桥接输出':output=t.value;break;
 case '时间范围':range=t.selectedIndex?300:60;break;
 case '默认页面':screen=t.value;break;
 case '声纹样式':wave=t.selectedIndex;break;
 case '界面风格':theme=t.selectedIndex;break;
 } render()
});
setInterval(()=>{if(!modal.open&&tasks[0][3]==='运行中'){clock++;document.querySelectorAll('[data-clock]').forEach(t=>t.textContent=timer(clock))}},1000);
window.addEventListener('hashchange',()=>{
 const q=new URLSearchParams(location.hash.slice(1)),a=Number(q.get('style'))-1,b=Number(q.get('page'));
 if(styles[a]&&nav[b]&&(a!==theme||b!==page)){theme=a;page=b;filter='全部';if(modal.open)modal.close();render()}
});
render();
