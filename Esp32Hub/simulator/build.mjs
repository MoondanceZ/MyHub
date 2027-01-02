import {readFileSync, writeFileSync, mkdirSync} from 'node:fs';
import {execFileSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {join} from 'node:path';

process.chdir(fileURLToPath(new URL('.',import.meta.url)));
const clang = process.env.WASM_CXX || 'D:/Android/Sdk/ndk/29.0.13599879/toolchains/llvm/prebuilt/windows-x86_64/bin/clang++.exe';
const gfx = process.env.ARDUINO_GFX || 'D:/Arduino/Sketchbook/libraries/GFX_Library_for_Arduino';
const read = path => readFileSync(path,'utf8');
const config = read('../S3Voice/SetupPortal.h');
const address = '192.168.1.100:' + config.match(/uint16_t port=(\d+)/)[1];
mkdirSync('../build',{recursive:true});
const wasm='../build/voice-preview.wasm';
execFileSync(clang,['--target=wasm32-unknown-unknown','-ffreestanding','-nostdlib','-std=c++17','-O2',
  '-Ishim','-I../S3Voice','-I'+join(gfx,'src'),'-DDEMO_ENDPOINT="'+address+'"',
  '-mbulk-memory','device.cpp','-Wl,--no-entry,--export=buffer,--export=step,--export=paintWave,--export-memory,--strip-all','-o',wasm],{stdio:'inherit'});
const page=read('template.html')
  .replace('/*STYLE*/',()=>read('style.css')+'\n'+read('gallery.css'))
  .replace('/*APP*/',()=>['faces.js','gallery.js','app.js'].map(read).join('\n'))
  .replace('__WASM__',readFileSync(wasm).toString('base64'))
  .replace('__FONT_LICENSE__',()=>read(join(gfx,'license.txt'))+'\nNoto Sans SC\n'+read('../tools/OFL-NotoSansSC.txt'));
writeFileSync('index.html',page.replace('<body>','<body data-start="player">'));
writeFileSync('styles.html',page.replace('<body>','<body data-start="styles">'));
writeFileSync('minimal.html',page.replace('<body>','<body data-start="minimal">'));
writeFileSync('voice.html',page.replace('<body>','<body data-start="player">'));
writeFileSync('waves.html',page.replace('<body>','<body data-start="waves">'));
