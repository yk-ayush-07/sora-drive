# Sora Drive (Windows)

An open-source Windows 10/11 infinite cloud storage drive:

- **Zero-byte Explorer placeholders** via the native Windows Cloud Files API (`cldflt.sys` / `Microsoft.Windows.CsWin32`)
- **On-demand byte-range streaming** for Google Drive, Dropbox, OneDrive, S3-compatible (AWS S3 / Cloudflare R2 / Backblaze B2), and SFTP (`Range` HTTP requests / SFTP `Seek` + 4 MiB aligned read-ahead)
- **Zero-disk streaming uploads & auto-dehydration** (`SeekableEncryptingStream` encrypts chunks on the fly with zero `%TEMP%` staging and dehydrates completed files back to `0 B` on disk)
- **Two-way local edit sync-back & conflict preservation** (locally edited cloud files re-upload automatically and dehydrate back to `0 B`; concurrent remote changes preserve conflict copies)
- **Seekable Chunked AES-256-GCM E2E encryption** (`SORAENC1`: 4 MiB chunks, Argon2id key wrapping, Windows DPAPI session unlock, 24-word BIP39 recovery phrase, encrypted filenames)
- **Thread-safe LRU local disk cache** (`512 MB` – `10 GB`, default `2 GB`)
- **Liquid-Glass WPF UI + Native Media Foundation Video Backdrop**, System Tray + Quick Drop, `Ctrl+Alt+F` Quick Search Palette, and normal per-user (`HKCU`) Windows Explorer sidebar & right-click menu integration

## Personal / Open-Source OAuth Setup

1. **Google Drive**: Create a free Desktop OAuth Client in [Google Cloud Console](https://console.cloud.google.com/) (Testing mode + add your email under Test users).
   - **Publishing / >7-day Tokens**: While a Google OAuth app is in **Testing**, refresh tokens expire every 7 days. To distribute publicly or get persistent tokens, publish your consent screen to **In production** and complete Google OAuth Verification (or request `drive.file` for app-created files vs full `drive` verification).
2. **Dropbox**: Create a Scoped App in the [Dropbox App Console](https://www.dropbox.com/developers/apps) with `http://127.0.0.1` loopback redirect URI and `files.content.read`, `files.content.write`, `files.metadata.read`, `sharing.write`.
3. **OneDrive**: Register a Desktop/Mobile public client app in Microsoft Entra ID (`http://127.0.0.1` redirect, `Files.ReadWrite offline_access User.Read`).
4. **S3 / Cloudflare R2 / Backblaze B2 / SFTP**: Connect directly using endpoint + bucket + keys or SSH credentials.
5. Optionally copy [`oauth-defaults.example.json`](oauth-defaults.example.json) to `%LOCALAPPDATA%\SoraDrive\oauth-defaults.json` for instant one-click sign-in buttons (or enter credentials under **Custom OAuth App** in the UI).

## Build, Test & Package (Windows)

```powershell
$env:PATH = "$env:LocalAppData\Microsoft\dotnet;$env:PATH"

# Build & run all automated tests (unit + live Windows Cloud Filter tests)
dotnet build SoraDrive.sln --no-restore
dotnet test SoraDrive.sln --no-build --verbosity normal

# Build portable ZIP + Inno Setup 6 installer (optional Authenticode signing flags supported)
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\Build-Release.ps1"
```

## License

MIT — see [LICENSE](LICENSE).

## Contributors & Acknowledgments

Built with contributions and engineering assistance from:
- **Antigravity**
- **Gemini**
- **Claude**
