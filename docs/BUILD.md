# Download Cleanup — Build Instructions

## Purpose

This document explains how to rebuild the Download Cleanup project after source-code changes.

## Project root

All paths below are relative to the project root — the cloned repository folder:

```text
download-cleanup\
├── extension\
│   ├── manifest.json
│   ├── service-worker.js
│   ├── cleanup.html
│   ├── cleanup.js
│   ├── cleanup.css
│   ├── options.html
│   ├── options.js
│   └── options.css
│
├── native-host\
│   ├── DownloadCleanup.Host.csproj
│   └── Program.cs
│
├── installer\
│   ├── install-native-host.ps1   (Windows: prompts for the extension ID,
│   │                               deploys the helper into %LOCALAPPDATA%,
│   │                               registers Brave/Chrome/Chromium/Edge and
│   │                               Firefox; re-runnable)
│   ├── install-native-host.sh    (Linux: same for ~/.local/share)
│   ├── uninstall-native-host.ps1 (Windows: removes the local deployment)
│   └── uninstall-native-host.sh  (Linux: same)
│
├── .github\workflows\            (CI: builds all platforms on push,
│                                  releases on version tags)
│
└── docs\
```

Build output goes to `published-host\` (not committed; CI builds the same
artifacts in the cloud).

## Prerequisites

The native helper is built with the .NET 10 SDK (`native-host\DownloadCleanup.Host.csproj` targets `net10.0`).

- Official download page: <https://dotnet.microsoft.com/download/dotnet/10.0>
- Direct Windows x64 SDK installer (current 10.0.x): <https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.exe>
- Linux: use the SDK for your distribution/architecture from the same download page, or the user-local script below.

No admin rights or system-wide installation is needed. A user-local SDK install via the official `dotnet-install.ps1` is sufficient:

```powershell
Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile "$env:TEMP\dotnet-install.ps1"
& "$env:TEMP\dotnet-install.ps1" -Channel 10.0 -InstallDir "$env:LOCALAPPDATA\Microsoft\dotnet"
& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" --list-sdks
```

`install-native-host.ps1` probes the user-local SDK locations (`%LOCALAPPDATA%\Microsoft\dotnet`, `%USERPROFILE%\.dotnet`, and `%DOTNET_ROOT%`) even when a machine-wide runtime-only `dotnet.exe` on `PATH` shadows them.

Verify the installed SDK:

```powershell
dotnet --version
```

Expected output:

```text
10.x.x
```

The browser extension uses plain JavaScript. No Node.js, npm, bundler, or frontend build process is required.

## When extension files changed

Extension files include:

```text
extension\manifest.json
extension\service-worker.js
extension\cleanup.html
extension\cleanup.js
extension\cleanup.css
extension\options.html
extension\options.js
extension\options.css
```

### Steps

1. Save the changed file or files.

2. Open:

   ```text
   brave://extensions
   ```

3. Enable Developer mode if necessary.

4. Find Download Cleanup.

5. Click the reload icon.

6. Reopen the Download Cleanup window if it was already open.

For Firefox, reload the temporary add-on from
`about:debugging#/runtime/this-firefox` instead.

No native-helper rebuild is required for extension-only changes during development.

However, the extension files are embedded as resources inside the single-file host executable, so an end-user deployment created with `DownloadCleanup.Host.exe install` only picks up extension changes after the host is rebuilt and the installer is re-run.

## When native-helper files changed

Native-helper files include:

```text
native-host\Program.cs
native-host\DownloadCleanup.Host.csproj
```

### Build commands

Open PowerShell in the project root:

```powershell
cd <project-root>\native-host
```

Build the helper for Windows:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -o ..\published-host
```

Build the helper for Linux:

```powershell
dotnet publish -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -o ..\published-host\linux-x64

dotnet publish -c Release -r linux-arm64 --self-contained true `
  -p:PublishSingleFile=true `
  -o ..\published-host\linux-arm64
```

Expected executables:

```text
<published-host>\DownloadCleanup.Host.exe        (win-x64)
<published-host>\linux-x64\DownloadCleanup.Host
<published-host>\linux-arm64\DownloadCleanup.Host
```

The same three builds run automatically on every push (see
`.github\workflows\build.yml`), and pushing a `v<version>` tag publishes
them as a GitHub release (`.github\workflows\release.yml`).

After rebuilding, reload the extension in:

```text
brave://extensions
```

A registry change is not normally required after rebuilding because the locally deployed manifest continues to point to the same executable path. To refresh the local deployment (new binary, regenerated manifest, browser registration), rerun the installer:

```powershell
cd <project-root>\installer

Set-ExecutionPolicy -Scope Process Bypass
.\install-native-host.ps1
```

The installer never writes inside the project folder, so it is safe to run on every machine sharing the project. It prompts only for the extension ID (prefilled with the currently registered one) and automatically rebuilds the host when a .NET SDK is present and a build input (`Program.cs`, the project file, or the embedded extension files) is newer than the published binary.

## Native-helper configuration

The native helper reads this local configuration file:

```text
%LOCALAPPDATA%\DownloadCleanup\config.json     (Windows)
~/.config/DownloadCleanup/config.json           (Linux)
```

Example:

```json
{
  "ManagedDirectories": [
    "D:\\Downloads",
    "D:\\Bootable"
  ]
}
```

This file is only a fallback for requests that carry no managed folder list; the extension Settings are the primary configuration.

Important:

- JSON paths use double backslashes: `\\`.
- `ManagedDirectories` contains permitted root directories.
- A download may be inside a subdirectory of a configured root.
- Matching and cleanup happen only in the download's actual directory.
- Files outside configured roots are ignored.
- The helper writes its activity log to:

  ```text
  %LOCALAPPDATA%\DownloadCleanup\audit.log      (Windows)
  ~/.config/DownloadCleanup/audit.log            (Linux)
  ```

## Quick verification

Verify the built helper exists:

```powershell
Test-Path "<project-root>\published-host\DownloadCleanup.Host.exe"
```

Expected result:

```text
True
```

Verify the locally deployed host:

```powershell
Test-Path "$env:LOCALAPPDATA\DownloadCleanup\DownloadCleanup.Host.exe"
Test-Path "$env:LOCALAPPDATA\DownloadCleanup\com.downloadcleanup.host.json"
```

Verify the Brave Native Messaging registration:

```powershell
reg query `
  "HKCU\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.downloadcleanup.host" `
  /ve
```

The displayed path should point to:

```text
%LOCALAPPDATA%\DownloadCleanup\com.downloadcleanup.host.json
```

Verify the Firefox registration:

```powershell
reg query `
  "HKCU\Software\Mozilla\NativeMessagingHosts\com.downloadcleanup.host" `
  /ve
```

The displayed path should point to:

```text
%LOCALAPPDATA%\DownloadCleanup\com.downloadcleanup.host.firefox.json
```

## Troubleshooting

### Extension UI opens but no cleanup card appears

Check:

1. The completed file is inside a configured managed directory.
2. A matching predecessor exists in the same actual directory.
3. The filename matcher can isolate a compatible version-like segment.
4. An automatic rule did not already clean the predecessor.
5. Brave was reloaded after extension-source changes.

### Native Messaging host cannot be found

Verify:

```powershell
Test-Path `
  "$env:LOCALAPPDATA\DownloadCleanup\com.downloadcleanup.host.json"

Test-Path `
  "$env:LOCALAPPDATA\DownloadCleanup\DownloadCleanup.Host.exe"
```

Both commands must return:

```text
True
```

If not, run `installer\install-native-host.ps1` again.

### Inspect extension errors

1. Open:

   ```text
   brave://extensions
   ```

2. Find Download Cleanup.

3. Open the Service worker inspection link.

4. Inspect the Console tab.
