@echo off
setlocal
cd /d "%~dp0"
if not exist ..\build mkdir ..\build
call "D:\Visual Studio\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cl /nologo /EHsc /std:c++17 /W4 /utf-8 /Ihost /Fo..\build\ /Fe:..\build\device.exe device.cpp /Tp..\xiaozhi\main\device_state_machine.cc || exit /b 1
dotnet run --project ReceiverCheck.csproj --configuration Release -- "%~dp0..\build\device.exe"
exit /b %errorlevel%
