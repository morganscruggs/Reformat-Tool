@echo off
rem Builds Release\ReformatTool.exe - the only file you need to share.
rem Needs the .NET SDK (https://dotnet.microsoft.com/download). The exe itself needs nothing installed.
setlocal
cd /d "%~dp0"

dotnet build "src\ReformatTool\ReformatTool.csproj" -c Release -nologo -v minimal
if errorlevel 1 (
    echo.
    echo BUILD FAILED
    if /i not "%~1"=="nopause" pause
    exit /b 1
)

echo.
echo Built: %~dp0Release\ReformatTool.exe
if /i not "%~1"=="nopause" pause
