@echo off
setlocal
set "PATH=D:\dotnet;%PATH%"
set "NUGET_PACKAGES=D:\ai\nuget-packages"
set "VSBUILD=C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
cd /d "%~dp0"

set "CONFIG=%~1"
if "%CONFIG%"=="" set "CONFIG=Debug"

echo === Building GeekBox (%CONFIG% x64) ===
call "%~dp0build-desktop-lyrics-host.bat"
if errorlevel 1 (
    echo === HOST BUILD FAILED ===
    exit /b 1
)
"%VSBUILD%" Screenbox\Screenbox.csproj -restore -p:RestoreConfigFile=nuget.config -p:Configuration=%CONFIG% -p:Platform=x64 -v:minimal
if errorlevel 1 (
    echo === BUILD FAILED ===
    exit /b 1
)

echo === BUILD SUCCEEDED ===
echo Output: %CD%\Screenbox\bin\x64\%CONFIG%\net11.0-windows10.0.26100.0\
endlocal
