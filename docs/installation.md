# Installation & Setup Guide

## System Requirements

- **Operating System**: Windows 10 (version 1809 or later) or Windows 11 (`x64`) with the built-in Windows Cloud Files Mini-Filter (`cldflt.sys`).
- **Privileges**: Standard user account (per-user `HKCU` installation; no Administrator elevation or Developer Mode required).

## Option 1: Windows Installer (Recommended)

1. Download `SoraDriveSetup-2.1.0.exe` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/yk-ayush-07/sora-drive/releases/latest).
2. Verify the installer checksum in PowerShell:
   ```powershell
   Get-FileHash .\SoraDriveSetup-2.1.0.exe -Algorithm SHA256
   ```
3. Run `SoraDriveSetup-2.1.0.exe`. It installs to `%LOCALAPPDATA%\Programs\Sora Drive` and optionally pins **Sora Drive** to the Windows File Explorer sidebar and **Send to Sora Drive** context menu.

## Option 2: Portable Package

1. Download `SoraDrive-win-x64.zip` from [GitHub Releases](https://github.com/yk-ayush-07/sora-drive/releases/latest).
2. Extract to a local folder and run `SoraDrive.UI.exe`.

## Connecting Google Cloud Storage (GCS)

1. Provision a GCS bucket and a service account (or OAuth client) with bucket-scoped `roles/storage.objectUser` permissions.
2. Keep your service-account JSON key in a private local folder outside any Git repository.
3. In Sora Drive, add a **Google Cloud Storage** account, specify your bucket name, optional prefix, and the path to your local service-account JSON file (or sign in via OAuth).

## Configuration Templates

- [`config.example.json`](../config.example.json): Sanitized template showing cache limits, workload profiles, `UseRustEngine` toggle, and GCS/provider settings.
- [`oauth-defaults.example.json`](../oauth-defaults.example.json): Optional template for custom OAuth client IDs (`%LOCALAPPDATA%\SoraDrive\oauth-defaults.json`).

Never commit real credentials, tokens, or `.env` files.
