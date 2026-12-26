@echo off
rem Builds bin\PasteToFolder.exe with the C# compiler that ships with Windows (.NET Framework 4). Nothing to install.
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set REFS=/r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:Microsoft.CSharp.dll
set OPTS=/nologo /target:winexe /optimize+ /platform:anycpu %REFS%

if not exist bin mkdir bin
taskkill /im PasteToFolder.exe /f >nul 2>&1

rem Pass 1 builds the exe so it can draw its own icon; pass 2 embeds that icon.
"%CSC%" %OPTS% /out:bin\PasteToFolder.exe src\*.cs || exit /b 1
start "" /wait bin\PasteToFolder.exe --write-icon bin\PasteToFolder.ico
"%CSC%" %OPTS% /win32icon:bin\PasteToFolder.ico /out:bin\PasteToFolder.exe src\*.cs || exit /b 1

echo Built bin\PasteToFolder.exe
