# Download Cleanup — Setup and Installation Instructions

## Purpose

This document explains how to install Download Cleanup on another Windows or Linux computer.

Nothing per-machine is ever edited inside the project folder, so the project can be shared through a sync provider (Resilio and similar) as-is: the extension folder is loaded directly from it, and the native helper is deployed locally by an installer script.

## Prerequisites

- A Chromium-based browser (Brave, Chrome, Chromium, Edge) and/or Firefox.
- The project folder, synced or copied to the computer.
- A .NET 10 SDK is only needed for *building* the native helper (the helper targets .NET 10). Running it does not require one: the published helper is a self-contained executable. Verify with:

  ```powershell
  dotnet --list-sdks
  ```

  If no SDK is installed, the installer deploys the already-published binary that arrived with the sync.

## Two kinds of computers

- **Development machines** share the project folder through the sync. The browser loads the extension directly from `extension\` (Load unpacked in Chromium-based browsers; Load Temporary Add-on in Firefox via `about:debugging`), and `installer\install-native-host.ps1` / `.sh` deploys only the native host locally.
  - Extension-only change: reload the unpacked extension in the browser; no rebuild, no installer run.
  - Native-host change: `dotnet publish`, then re-run the installer script.
- **End-user machines** have no project folder. They download the single-file helper (`DownloadCleanup-<version>-win-x64.exe`, or the Linux binary for their architecture), run it once with `install`, and load the extension from the locally deployed `%LOCALAPPDATA%\DownloadCleanup\extension` (Linux: `~/.local/share/DownloadCleanup/extension`). Firefox installs the signed add-on from addons.mozilla.org instead; the helper installer only registers the native host.
  - Any change (extension or host) ships as a new release: rebuild the helper — extension files are embedded into it at build time — and the user re-runs `install` to refresh the deployment.

Keep exactly one loaded extension entry per browser; on development machines that should be the one loaded from the project folder. Changing the extension ID (for example by adding or changing the `key` in `manifest.json`) makes the browser treat it as a new extension, and its stored settings, rules, and queue do not carry over from the old one.

## 1. Load the extension

1. Open:

   ```text
   brave://extensions
   ```

2. Enable Developer mode.

3. Click Load unpacked.

4. Select the synced project's extension folder:

   ```text
   <project-root>\extension
   ```

5. Copy the extension ID displayed by the browser.

   Example:

   ```text
   kapodfmhkhfpnphneadfnnbdjbfahbep
   ```

   The extension's `manifest.json` contains a `key` field, so the unpacked extension ID is **the same on every machine and Chromium-based browser**. The installers offer this pinned ID as the default, so the ID only needs to be copied once, if at all.

   For Firefox, open:

   ```text
   about:debugging#/runtime/this-firefox
   ```

   Choose **Load Temporary Add-on** and select `extension\manifest.json`. Firefox identifies the add-on by `browser_specific_settings.gecko.id` (`download-cleanup@bro-account.github.io`). Temporary add-ons disappear when Firefox restarts; permanent use requires the signed add-on from addons.mozilla.org.

The extension folder is read-only for setup purposes and stays where it is; later project updates simply appear after a reload of the extension.

## 2. Run the native host installer

Windows (PowerShell):

```powershell
cd <project-root>\installer

Set-ExecutionPolicy -Scope Process Bypass
.\install-native-host.ps1
```

Linux:

```bash
cd <project-root>/installer
./install-native-host.sh
```

The installer prompts for the extension ID and then:

1. Copies the published host binary to a **local** directory:

   ```text
   Windows: %LOCALAPPDATA%\DownloadCleanup\DownloadCleanup.Host.exe
   Linux:   ~/.local/share/DownloadCleanup/DownloadCleanup.Host
   ```

2. Generates the native messaging manifests next to it (pointing to the local binary and your extension IDs).

3. Registers the manifests for every supported browser on the machine:

   ```text
   Chromium (Windows): HKCU\Software\<browser>\NativeMessagingHosts\com.downloadcleanup.host
   Chromium (Linux):   ~/.config/<browser>/NativeMessagingHosts/com.downloadcleanup.host.json
   Firefox (Windows):  HKCU\Software\Mozilla\NativeMessagingHosts\com.downloadcleanup.host
   Firefox (Linux):    ~/.mozilla/native-messaging-hosts/com.downloadcleanup.host.json
   ```

   Chromium-based registration covers Chromium, Brave, Google Chrome, and Microsoft Edge (existing configurations only on Linux; Chromium as fallback). Firefox registration uses `allowed_extensions` with the add-on ID from `extension\manifest.json`; on Linux it is written when a Firefox configuration exists.

4. Leaves the helper's own `config.json` and `audit.log` untouched.

Notes:

- The installer never writes inside the synced project folder, so running it on one machine cannot break another machine's setup.
- If a .NET SDK is installed and a build input (`Program.cs`, the project file, or the embedded extension files) is newer than the published binary, the installer rebuilds the host automatically (`-Build`/`--build` forces a rebuild).
- Without an SDK it deploys the existing published binary and warns when the binary is older than the source; rebuild on a machine with an SDK and let it sync.
- **Rerun the installer after every project update** to refresh the local deployment. When re-run, it offers the currently registered extension ID as the default.

## 3. Configure the extension

1. Click the extension's toolbar icon and open Settings.
2. Under **Managed folders**, add this machine's download folders (for example `D:\Downloads`); each folder has a checkbox for whether subdirectories are included (default: included).
3. Review the **Archive extraction** settings (defaults: enabled, strict single-installer check, 7-Zip fallback when installed).

These settings are stored in the extension on this machine and sent to the native helper with every request. The helper's own `%LOCALAPPDATA%\DownloadCleanup\config.json` (`~/.config/DownloadCleanup/config.json` on Linux) is only a fallback for requests that carry no folder list, for example when testing the helper manually.

## 4. Reload and test

1. Return to the browser's extension page:

   ```text
   brave://extensions                    (Chromium-based)
   about:debugging#/runtime/this-firefox  (Firefox)
   ```

2. Reload Download Cleanup (Chromium) or the temporary add-on (Firefox).

3. Click the extension toolbar icon and confirm the Download Cleanup window opens.

4. Test with a harmless pair of versioned files before using automatic rules.

   Example pair:

   ```text
   npp.8.9.7.Installer.x64.exe
   npp.8.9.8.Installer.x64.exe
   ```

   Expected result: `npp.8.9.7.Installer.x64.exe` is displayed as an older cleanup candidate after the newer file is downloaded through the browser.

   Archive test example:

   ```text
   FreeCommanderXE-64_setup957.zip (contains FreeCommanderXE-64_setup.exe)
   FreeCommanderXE-64_setup952.exe (older)
   ```

   Expected result: `FreeCommanderXE-64_setup957.exe` is extracted and renamed, keeps the archive's modification time, the archive is deleted, and `FreeCommanderXE-64_setup952.exe` is displayed as an older cleanup candidate.

## Building the native helper manually

Only needed when developing, or when the host source changed and no machine with an SDK has published a fresh binary yet (the installer does this automatically when an SDK is present).

Windows:

```powershell
cd <project-root>\native-host

dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -o ..\published-host
```

Linux:

```bash
cd <project-root>/native-host
dotnet publish -c Release -r linux-arm64 --self-contained true \
  -p:PublishSingleFile=true -o ../published-host/linux-arm64
# or linux-x64 for x86-64 machines.
```

## Linux specifics

- Configuration and audit log live in `~/.config/DownloadCleanup/` (`config.json`, `audit.log`), following the XDG convention; `$XDG_CONFIG_HOME` is respected. The deployed host binary lives in `~/.local/share/DownloadCleanup/`.
- Firefox native messaging uses `~/.mozilla/native-messaging-hosts/` (not XDG). With Snap or Flatpak Firefox, the manifest must live inside that sandbox's home (for example `~/.var/app/org.mozilla.firefox/.mozilla/native-messaging-hosts/` for Flatpak), and the host binary must be reachable from the sandbox.
- Opening files uses `xdg-open` (part of `xdg-utils`).
- ZIP extraction is native; `.7z`/`.rar` require `7zz` (7-Zip for Linux) or `7z`/`7za` (p7zip) on the PATH.
- Path comparisons are case-sensitive on Linux, matching Unix file system semantics. Linux absolute paths such as `/home/you/Downloads` are accepted in the extension Settings.
- Extracted files preserve stored Unix permission bits (executables stay executable).

## Operational notes

- The extension reacts to downloads that complete after it has been installed and enabled.
- It does not currently rescan old browser history or existing directories retrospectively.
- Automatic rule results should create a cleanup-result card with an Open button.
- Stable-name replacement can rename a file such as `Setup (1).exe` back to `Setup.exe`.
- After such a rename, the browser's original Downloads-page Open action may point to the removed `(1)` name. Use the Open button in Download Cleanup instead.
- If the extension cannot reach the native helper, its toolbar button shows a persistent red `!` badge and the background/service-worker console logs the underlying error. Re-run the installer, reload the extension, and retry; the badge clears automatically after the next successful native-host exchange. A normal scan that finds no cleanup card does not show the badge.

## Migrating rules and settings to a new extension ID

Extension storage lives per extension ID, so when the ID changes (for example when the `key` in `manifest.json` was introduced) the browser treats the new entry as a fresh extension with empty storage. The old data can be moved over by hand via the extension's own DevTools console:

1. On the computer that still has the **old** extension entry loaded, open `brave://extensions`, find the old entry, and click **Inspect views: service worker**. This works with any extension version, including ones loaded before an export feature existed.

   Important: export **before** removing or reloading the old entry — removing it deletes its storage, and reloading it with a changed `key` re-keys the entry and orphans the old data.

2. In the service worker console, copy the entire storage to the clipboard:

   ```js
   copy(await chrome.storage.local.get(null))
   ```

   In Firefox, open the add-on's inspector from `about:debugging#/runtime/this-firefox` and use `browser.storage.local.get(null)` instead of the `chrome.*` call.

   If `copy()` is unavailable, run `(await chrome.storage.local.get(null))` and use "Copy object" on the printed result. Save it as a `.json` file.

3. In the **new** extension, open Settings and use **Import settings** in the **Transfer settings** section. The import accepts the DevTools dump exactly as copied, migrates old-format entries (for example managed folders once stored as plain path strings), and replaces the rules and settings contained in the file. The transient review queue (`cleanupQueue`) is never imported, and the page refreshes immediately — no reload needed.

   Alternatively, in the new extension's service worker console (Inspect views again), write the two configuration keys back:

   ```js
   const data = /* paste the exported JSON object here */;
   await chrome.storage.local.set({
     cleanupRules: data.cleanupRules,
     cleanupSettings: data.cleanupSettings
   });
   ```

4. When migrating to a computer with different folder paths, edit the paths in the exported file first with a search and replace. Paths appear in up to three places:

   - the managed folders list
   - each rule's `managedDirectory`
   - stable-name rules' `canonicalPath`

   Note that backslashes are doubled inside JSON strings (`C:\\Users\\you\\...`).

## Transferring settings between computers

The Settings page's **Transfer settings** section exports the managed folders, archive extraction settings, and automatic rules to `download-cleanup-settings.json`, and imports that file on another computer (or in another browser on the same computer).

The file is plain JSON. When the folder paths differ between the computers, edit them first with a search and replace — backslashes are doubled inside JSON strings. The import replaces only the rules and settings contained in the file; the review queue is never transferred.

## Installing without the project folder (distribution)

For computers that do not have the synced project folder — for example users who download a published release — the single-file helper executable *is* the installer.

1. Download `DownloadCleanup-<version>-win-x64.exe` (or the matching Linux binary) from a GitHub release.

2. Run in PowerShell or CMD from the download folder:

   ```powershell
   .\DownloadCleanup-<version>-win-x64.exe install
   ```

   The executable:

   - copies itself to the stable local path:

     ```text
     Windows: %LOCALAPPDATA%\DownloadCleanup\DownloadCleanup.Host.exe
     Linux:   ~/.local/share/DownloadCleanup/DownloadCleanup.Host
     ```

   - extracts the embedded browser extension to the local deployment directory;
   - generates the native messaging manifests for the pinned Chromium ID and the Firefox add-on ID;
   - registers every Chromium-based browser (Brave, Chrome, Chromium, Edge; on Linux only those with an existing configuration, with Chromium as fallback) and Firefox (registry on Windows; `~/.mozilla` on Linux when present).

   No prompts, no per-machine configuration.

3. In the browser: for Chromium-based browsers enable Developer mode, click **Load unpacked**, and select:

   ```text
   Windows: %LOCALAPPDATA%\DownloadCleanup\extension
   Linux:   ~/.local/share/DownloadCleanup/extension
   ```

   For Firefox, install the signed add-on from addons.mozilla.org, or load the deployed `extension\manifest.json` temporarily via `about:debugging#/runtime/this-firefox` for development.

   The loaded extension always has the pinned ID, matching the pre-generated manifest.

Removing it again:

```powershell
.\DownloadCleanup-<version>-win-x64.exe uninstall
```

This removes the browser registrations, the generated manifest, and the deployed files. The helper's own `config.json` and `audit.log` (user data) are kept. The same cleanup is available without the executable: `installer\uninstall-native-host.ps1` (Windows) or `installer\uninstall-native-host.sh` (Linux). Remove the extension itself afterwards on the browser's extensions page.

Because the extension files are embedded into the executable at build time, shipping extension changes to end users requires rebuilding the helper and re-running `install`.

## Historical note

The original manual setup edited absolute paths inside the synced project folder (a generated manifest plus a registration script), which conflicted with multi-machine sync. Those files have been removed from the project; the installers above replace them.
