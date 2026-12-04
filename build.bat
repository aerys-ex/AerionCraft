@echo off
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /out:AerionCraft.exe /win32icon:AerionCraft.ico /resource:logo.png,logo.png /r:System.IO.Compression.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll AerionCraft.cs
if exist AerionCraft.exe (echo Built AerionCraft.exe) else (echo Build failed)
pause
