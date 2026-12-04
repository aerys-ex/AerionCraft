@echo off
cd /d "%~dp0"
set VER=v1.1
set ZIP=AerionCraft-%VER%.zip
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if exist AerionCraft.exe del AerionCraft.exe
"%CSC%" /nologo /target:winexe /out:AerionCraft.exe /win32icon:AerionCraft.ico /resource:logo.png,logo.png /r:System.IO.Compression.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll AerionCraft.cs
if not exist AerionCraft.exe (echo Build failed - not making a release & pause & exit /b 1)
for %%F in (README.md LICENSE THIRD_PARTY_NOTICES.md MinecraftClient.ini) do if not exist "%%F" (echo Missing %%F - put it next to this script & pause & exit /b 1)
if exist release-stage rmdir /s /q release-stage
mkdir release-stage
copy /y AerionCraft.exe release-stage\ >nul
copy /y README.md release-stage\ >nul
copy /y LICENSE release-stage\ >nul
copy /y THIRD_PARTY_NOTICES.md release-stage\ >nul
copy /y MinecraftClient.ini release-stage\ >nul
if exist "%ZIP%" del "%ZIP%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; $zip = Join-Path (Get-Location) '%ZIP%'; [IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path 'release-stage').Path, $zip, [IO.Compression.CompressionLevel]::Optimal, $false); $z = [IO.Compression.ZipFile]::OpenRead($zip); Write-Host ''; Write-Host 'Files in the zip:'; $z.Entries | ForEach-Object { Write-Host ('  ' + $_.FullName + '  (' + [math]::Round($_.Length/1KB) + ' KB)') }; $z.Dispose(); $f = Get-Item $zip; Write-Host ''; Write-Host ('size:   ' + [math]::Round($f.Length/1KB) + ' KB'); Write-Host ('sha256: ' + (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())"
rmdir /s /q release-stage
echo.
echo Done: %ZIP%
pause
