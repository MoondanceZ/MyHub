// Build a portable HTML preview. Run with node build.cjs.
const fs=require('node:fs'),path=require('node:path'),lucide=require('lucide');
const assets=path.join(__dirname,'../../build/deskhub-assets/node_modules');
const qr=require(path.join(assets,'qrcode-generator'))(0,'Q');
qr.addData('mobiletopcinput://connect?host=192.0.2.18&port=8765');qr.make();
const logos=['codex-color','antigravity-color','deepseek-color','openai'].map(name=>
 fs.readFileSync(path.join(assets,'@lobehub/icons-static-svg/icons',name+'.svg'),'utf8'));
const icons={};
for(const name of 'House MessageSquareMore AudioLines Monitor Bell Activity Blocks Settings Layers Cpu MemoryStick Gpu BatteryFull Wifi ChevronRight ChevronDown RefreshCw Mic ArrowRight Cable Check CheckCheck ArrowUpRight Clock3 X Play Pause Volume2 VolumeX SlidersHorizontal Smartphone Radio Keyboard MousePointerClick Sun Moon Box Timer Folder GitBranch Repeat2 ChartNoAxesCombined Plus CircleCheck CircleHelp CirclePause CircleAlert ShieldCheck CodeXml MonitorDot Plug Zap CalendarDays CircleDot Search History RotateCcw Dot ArrowLeft Power ListFilter Unplug MonitorSmartphone Square Minus Maximize2 Minimize2 PanelLeftOpen BellRing BellOff Globe Network HardDrive Gauge Headphones Copy QrCode PanelTop Server Signal Ellipsis'.split(' ')){
 if(!lucide[name])throw Error(name);
 icons[name]=lucide[name].map(([tag,attrs])=>'<'+tag+' '+Object.entries(attrs).map(([k,v])=>k+'="'+v+'"').join(' ')+'/>').join('');
}
const read=name=>fs.readFileSync(path.join(__dirname,name),'utf8');
const src=read('preview.js');
const license=fs.readFileSync(path.join(path.dirname(require.resolve('lucide')),'../../LICENSE'),'utf8');
const licenses='Lucide\n'+license+'\nLobeHub Icons, Copyright © 2023 LobeHub.\nQR Code Generator, Copyright (c) 2009 Kazuhiko Arase.\n'+
'Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:\nThe above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.\nTHE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.';
let html='<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>DeskHub · 桌面交互设计</title><style>'+read('preview.css')+'</style><body><div id="app"></div><dialog></dialog><div id="toast" role="status"></div><script>const art='+JSON.stringify({icons,logos,qr:qr.createSvgTag({scalable:true,margin:4})})+';\n'+src+'\n</script><!--'+licenses.replaceAll('--','—')+'--></body></html>';
fs.writeFileSync(path.join(__dirname,'index.html'),html);
