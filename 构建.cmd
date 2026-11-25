@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
    echo 没找到 dotnet。请先安装 .NET 9 SDK：https://dotnet.microsoft.com/download/dotnet/9.0
    if /i not "%~1"=="/nopause" pause
    exit /b 1
)

echo 正在生成 .NET Framework 4.8 单文件版与分发压缩包 ...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0src\Publish.ps1"
if errorlevel 1 goto :failed

echo 完成。分发包：TDExpress-net48.zip
if /i not "%~1"=="/nopause" pause
exit /b 0

:failed
echo.
echo 生成失败。把上面的输出发出来看看。
if /i not "%~1"=="/nopause" pause
exit /b 1
