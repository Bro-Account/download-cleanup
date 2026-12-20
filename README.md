# Download Cleanup

Download Cleanup is a browser extension for Chromium-based browsers and
Firefox, with a small native helper that keeps download folders tidy. When
a download finishes in a folder you have put under management, the helper
looks for files the new download supersedes and offers to remove them —
one time, or automatically through a rule.

## What it detects

- **Versioned files** — `Windscribe_2.25.8_amd64.exe` supersedes
  `Windscribe_2.24.13_amd64.exe`. A cleanup card appears even without a
  rule; choosing "Always" on such a card (or creating a rule with a
  `<version>` placeholder) cleans future pairs automatically.
- **Stable-name collisions** — `TeamViewer_Setup_x64 (1).exe` can replace
  `TeamViewer_Setup_x64.exe`.
- **Archives with a single installer** — a `.zip` that contains exactly
  one `.exe`/`.msi` is unpacked, the installer inherits the archive name and
  timestamp, and the archive is deleted. An opt-in setting also accepts the
  installer sitting inside a subfolder. `.7z`/`.rar` work the same way when
  7-Zip is installed.
- **Archives matching a manual extraction rule** — an archive matching your
  own `<version>` pattern (for example `SomeGame-<version>-setup.zip`) is
  unpacked completely. Its top-level files and folders inherit the archive's
  download time so the set sorts together, and the archive is deleted.
  Optionally replaces existing files.

## Safety model

- Deletion is **direct** (no Recycle Bin) but only ever happens inside the
  folders you manage. The native helper re-validates every path against the
  folder list on every request.
- All actions are written to a local audit log.
- No folder paths are stored in the repository; managed folders live in the
  extension settings on each machine.

## Install (end users)

1. Download the matching binary from the
   [releases](https://github.com/Bro-Account/download-cleanup/releases)
   (`DownloadCleanup-<version>-win-x64.exe`, or the Linux binary for your
   architecture) and run:

   ```powershell
   .\DownloadCleanup-<version>-win-x64.exe install
   ```

   This deploys the helper to a machine-local directory, extracts the
   embedded extension, generates the native-messaging manifests, and
   registers Brave, Chrome, Chromium, Edge, and Firefox.

2. Load the extension: in Chromium-based browsers, open
   `brave://extensions` (or the matching `chrome://extensions` page) →
   Developer mode → **Load unpacked** → select
   `%LOCALAPPDATA%\DownloadCleanup\extension`
   (`~/.local/share/DownloadCleanup/extension` on Linux). In Firefox, use
   `about:debugging#/runtime/this-firefox` → **Load Temporary Add-on** for
   development, or install the signed add-on from addons.mozilla.org once
   it is published. The Chromium extension always has the pinned ID,
   matching the pre-generated manifest; Firefox uses the add-on ID declared
   in the manifest.

3. Open Download Cleanup's settings and add your download folders.

A detailed walkthrough lives in `docs/INSTALL.md`.

## Install (from source / development)

```powershell
git clone https://github.com/Bro-Account/download-cleanup.git
cd download-cleanup\installer
Set-ExecutionPolicy -Scope Process Bypass
.\install-native-host.ps1
```

Then load the extension from the repository's `extension\` folder.
Build instructions: `docs/BUILD.md`.

## How it works

A Manifest V3 background context (a service worker in Chromium, an event
page in Firefox) watches the downloads API, scans completed downloads
through a native-messaging host (C#/.NET 10, single-file executable), and
queues cleanup cards for review. The extension ID is pinned through the
`key` in `extension/manifest.json` for Chromium and through
`browser_specific_settings.gecko.id` for Firefox, so it is identical on
every machine of the same browser. End users never have to edit an
extension ID.

## License

GPL-3.0 — see [LICENSE](LICENSE).
