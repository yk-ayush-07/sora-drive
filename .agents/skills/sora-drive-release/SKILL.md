---
name: sora-drive-release
description: >-
  Build, test, package, silently install, and verify Sora Drive on Windows 11.
  Use when validating changes to the Cloud Filter engine, UI, Explorer integration,
  or Inno Setup installer.
---

# Sora Drive Build, Package & Verify

## Steps

1. **Stop running UI instances and set .NET PATH**:
   ```powershell
   Get-Process SoraDrive.UI -ErrorAction SilentlyContinue | Stop-Process -Force
   $env:PATH = "$env:LocalAppData\Microsoft\dotnet;$env:PATH"
   ```

2. **Build and run all automated tests** (unit + live Windows Cloud Filter tests):
   ```powershell
   dotnet build SoraDrive.sln --no-restore
   dotnet test SoraDrive.sln --no-build --verbosity normal
   ```
   Verify `0 Warning(s)`, `0 Error(s)`, and `0 failed` across `Cache.Tests`, `CloudProviders.Tests`, `Crypto.Tests`, and `SyncEngine.Tests`.

3. **Build portable ZIP and Inno Setup installer**:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\Build-Release.ps1"
   ```
   Confirm `dist\SoraDrive-win-x64.zip` and `dist\SoraDriveSetup-1.0.0.exe` succeed.

4. **Silent install & Explorer single-entry check**:
   ```powershell
   Start-Process -FilePath "dist\SoraDriveSetup-1.0.0.exe" `
     -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TASKS="desktopicon,startupicon,explorer"' `
     -Wait -PassThru
   ```
   Verify:
   - Only `{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}` (`Sora Drive`) exists under `HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace`, 64-bit `HKCU:\Software\Classes\CLSID`, and 32-bit `WOW6432Node\CLSID`.
   - `Get-Process SoraDrive.UI` count is `0` at completion so Desktop launch works cleanly.
