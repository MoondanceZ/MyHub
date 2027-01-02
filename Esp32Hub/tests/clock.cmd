@echo off
setlocal
cd /d "%~dp0.."
if not exist build mkdir build
if not defined CJSON_DIR set "CJSON_DIR=S3Voice\cJSON"
call "D:\Visual Studio\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cl /nologo /EHsc /std:c++17 /W4 /utf-8 /I"%CJSON_DIR%" /Fobuild\ /Fe:build\clock.exe tests\clock.cpp "%CJSON_DIR%\cJSON.c" || exit /b 1
cl /nologo /EHsc /std:c++17 /W4 /utf-8 /I"%CJSON_DIR%" /Fobuild\ /Fe:build\direct.exe tests\direct.cpp build\cJSON.obj || exit /b 1
build\direct.exe || exit /b 1
build\clock.exe %*
exit /b %errorlevel%
