@echo off
setlocal
if not exist "%~2\MonitorPanel.h" (
  echo Set FirmwareDir to the S3Voice folder in Esp32Hub.
  exit /b 1
)
if not exist "%~3\cJSON.c" (
  echo Set CJsonDir to the cJSON 1.7.19 source folder.
  exit /b 1
)
if not defined VCToolsInstallDir (
  for /f "usebackq tokens=*" %%p in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%p\VC\Auxiliary\Build\vcvars64.bat" >nul
)
if not exist "%~1" mkdir "%~1"
cl /nologo /utf-8 /O2 /MT /DCJSON_HIDE_SYMBOLS /c /Fo"%~1\cJSON.obj" "%~3\cJSON.c" || exit /b 1
cl /nologo /utf-8 /O2 /MT /std:c++17 /EHsc /c /Fo"%~1\CaptureSessions.obj" "%~dp0..\Voice\CaptureSessions.cpp" || exit /b 1
cl /nologo /utf-8 /O2 /MT /std:c++17 /EHsc /c /Fo"%~1\DesktopStream.obj" "%~dp0..\Mobile\DesktopStream.cpp" || exit /b 1
cl /nologo /utf-8 /O2 /MT /std:c++17 /EHsc /c /Fo"%~1\DesktopAudio.obj" "%~dp0..\Mobile\DesktopAudio.cpp" || exit /b 1
cl /nologo /utf-8 /O2 /MT /std:c++17 /EHsc /c /Fo"%~1\DesktopViewer.obj" "%~dp0..\Mobile\DesktopViewer.cpp" || exit /b 1
cl /nologo /utf-8 /O2 /MT /std:c++17 /EHsc /c /Fo"%~1\DesktopToast.obj" "%~dp0..\DesktopToast.cpp" || exit /b 1
cl /nologo /utf-8 /DCJSON_HIDE_SYMBOLS "%~1\CaptureSessions.obj" "%~1\DesktopStream.obj" "%~1\DesktopAudio.obj" "%~1\DesktopViewer.obj" "%~1\DesktopToast.obj" ole32.lib uuid.lib runtimeobject.lib user32.lib gdi32.lib d3d11.lib dxgi.lib mfplat.lib mf.lib mfuuid.lib windowscodecs.lib winmm.lib /I"%~3" "%~1\cJSON.obj" /std:c++17 /O2 /EHsc /MT /LD /I"%~2" /Fo"%~1\Render.obj" "%~dp0Render.cpp" /link /OUT:"%~1\DeskHub.Panel.dll" /IMPLIB:"%~1\Panel.lib"
exit /b %errorlevel%
