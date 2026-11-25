@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
    echo 没找到 dotnet。请先安装 .NET 9 SDK：https://dotnet.microsoft.com/download/dotnet/9.0
    pause
    exit /b 1
)

echo 正在生成 TDExpress.exe 和 tdx.exe ...
dotnet publish src\TDExpress\TDExpress.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o . --nologo -v q
if errorlevel 1 goto :failed
dotnet publish src\tdx\tdx.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o . --nologo -v q
if errorlevel 1 goto :failed

echo 完成。
if /i not "%~1"=="/nopause" pause
exit /b 0

:failed
echo.
echo 生成失败。把上面的输出发出来看看。
pause
exit /b 1
