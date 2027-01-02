@echo off
setlocal
cd /d "%~dp0.."
if not exist build mkdir build
call "D:\Visual Studio\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cl /nologo /EHsc /std:c++17 /W4 /utf-8 /Fobuild\ /Fe:build\day-clock.exe simulator\day-clock.cpp || exit /b 1
build\day-clock.exe || exit /b 1
for %%f in (day landscape white night forecast sessions monitor voice settings shan-forecast shan-sessions shan-monitor shan-voice shan-settings picker-night picker-shan picker-white night-settings) do (
  ffmpeg -loglevel error -y -f rawvideo -pix_fmt rgba -s 480x480 -i build\clock-%%f.rgba ^
    -frames:v 1 -update 1 build\clock-%%f.png || exit /b 1
)
ffmpeg -loglevel error -y -i build\clock-night.png -i build\clock-landscape.png -i build\clock-white.png ^
  -filter_complex "color=c=0x303939:s=1568x544,format=rgba[bg];[bg][0]overlay=32:32:format=rgb[left];[left][1]overlay=544:32:format=rgb[mid];[mid][2]overlay=1056:32:format=rgb" ^
  -frames:v 1 -update 1 build\clock-comparison.png || exit /b 1
