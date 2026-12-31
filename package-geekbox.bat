@echo off
setlocal
set "PATH=D:\dotnet;%PATH%"
set "NUGET_PACKAGES=D:\ai\nuget-packages"
set "VSBUILD=C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
cd /d "%~dp0"

if not exist "dist\appx" mkdir "dist\appx"

echo === Packaging GeekBox (Release x64, unsigned appx) ===
call "%~dp0build-desktop-lyrics-host.bat"
if errorlevel 1 (
    echo === HOST BUILD FAILED ===
    exit /b 1
)
"%VSBUILD%" Screenbox\Screenbox.csproj -p:Configuration=Release -p:Platform=x64 -p:GenerateAppxPackageOnBuild=true -p:AppxBundle=Never -p:AppxPackageSigningEnabled=false -p:PublishAot=false -p:AppxPackageDir="%CD%\dist\appx\\" -v:minimal
if errorlevel 1 (
    echo === PACKAGE FAILED ===
    exit /b 1
)
echo === PACKAGE SUCCEEDED ===
dir /b "dist\appx"
endlocal
