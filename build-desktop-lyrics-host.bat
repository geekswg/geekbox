@echo off
setlocal
set "FWDIR=C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
set "SRC=%~dp0DesktopLyricsHost"
set "OUT=%~dp0Screenbox\DesktopLyrics"
if not exist "%OUT%" mkdir "%OUT%"

set "CSC="
rem 1) Prefer Roslyn csc.exe from the latest Visual Studio / Build Tools install (located via vswhere)
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if exist "%VSWHERE%" (
    for /f "usebackq delims=" %%I in (`"%VSWHERE%" -latest -products * -find MSBuild\**\Roslyn\csc.exe`) do set "CSC=%%I"
)
rem 2) Fallback: well-known Visual Studio / Build Tools layouts
if not defined CSC (
    for %%P in (
        "%ProgramFiles(x86)%\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\Roslyn\csc.exe"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe"
        "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"
    ) do if not defined CSC if exist %%~P set "CSC=%%~P"
)
rem 3) Last resort: .NET Framework 4.x compiler (older C# language version)
if not defined CSC if exist "%FWDIR%\csc.exe" set "CSC=%FWDIR%\csc.exe"
if not defined CSC (
    echo === csc.exe not found. Install Visual Studio Build Tools or the .NET Framework 4.x SDK. ===
    exit /b 1
)

echo === Building desktop lyrics host with "%CSC%" ===
"%CSC%" -nologo -noconfig -nostdlib+ -target:winexe -platform:x64 -optimize+ -unsafe+ -warn:4 ^
  -out:"%OUT%\GeekBox.DesktopLyrics.exe" ^
  -r:"%FWDIR%\mscorlib.dll" -r:"%FWDIR%\System.dll" -r:"%FWDIR%\System.Core.dll" ^
  "%SRC%\Native.cs" "%SRC%\Raster.cs" "%SRC%\Host.cs"
if errorlevel 1 (
    echo === HOST BUILD FAILED ===
    exit /b 1
)
echo === Host built: %OUT%\GeekBox.DesktopLyrics.exe ===
endlocal
