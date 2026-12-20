# Download Cleanup — Project Summary

**Status date:** December 7, 2026  
**Platform:** Windows and Linux (native helper is one shared C# codebase, published per platform)  
**Browser:** Chromium-based browsers and Firefox (Windows and Linux)  
**Project type:** Manifest V3 Chromium extension plus a C# Native Messaging helper

## Purpose

Download Cleanup reduces manual maintenance of a synced downloads and installers folder.

The original workflow involved using Brave's Save As dialog to search for older installers by manually replacing version text with `*`, then deleting old files and restoring the new filename.

The project instead performs cleanup analysis after a download completes.

## Core behavior

1. Brave reports a completed download to the extension.
2. The extension sends the final path, its managed-folder list, and its behavior settings to the native helper.
3. The helper confirms that the download is inside a configured managed root.
4. If the download is a supported archive containing a single installer, the helper extracts, renames, time-stamps, and deletes the archive, then continues with the extracted installer. Archives matching a manual extraction rule are unpacked completely instead.
5. The helper searches the download's actual directory for compatible older files.
6. The extension presents a cleanup card or applies a user-created automatic rule.
7. The helper directly deletes approved old files or performs a stable-name replacement.

The extension does not modify Brave's native Save As dialog.

## Important user decisions

- Cleanup is post-download only.
- Deletion is direct: no Recycle Bin and no application-managed archive folder.
- The sync provider is relied upon for deletion history and retention.
- Managed folders can have subdirectories.
- Matching is local to the download's actual directory; files in sibling directories are not compared.
- Retrospective scanning of existing folders and download history is intentionally out of scope for now.
- Automatic cleanup is enabled only through explicit user-created rules.
- Archive auto-extraction for single-installer archives is the one automatic action that needs no rule; it is controlled by a Settings toggle. Unpacking any other archive completely requires an explicit manual extraction rule.

## Main cleanup types

### Versioned files

The helper identifies a version-like part of the filename and requires all remaining text to match exactly.

Example:

```text
New:
npp.8.9.8.Installer.x64.exe

Old:
npp.8.9.7.Installer.x64.exe

Pattern:
npp.<version>.Installer.x64.exe
```

The goal is general filename support, not a growing collection of vendor-specific rules.

Version-matching behavior is implemented in:

```text
native-host\Program.cs
```

inside:

```text
DownloadMatcher
```

Changes to matching logic must preserve the main safety rule:

```text
Only the version-like component should differ.
```

New parser behavior should be tested with real old/new filename pairs before creating an automatic rule.

### Stable filenames

Some downloads retain the same vendor filename.

Example:

```text
Existing:
TeamViewer_Setup_x64.exe

New Brave download:
TeamViewer_Setup_x64 (1).exe
```

Cleanup replaces the old canonical file and renames the completed new file back to:

```text
TeamViewer_Setup_x64.exe
```

Because Brave's Downloads page may still point to the removed `(1)` name, the Download Cleanup card provides its own Open button.

## Archive auto-extraction

Some developers deliver installers inside archives.

Example:

```text
Downloaded:
FreeCommanderXE-64_setup957.zip (contains FreeCommanderXE-64_setup.exe)

Extracted and renamed:
FreeCommanderXE-64_setup957.exe
```

Behavior when the extraction setting is enabled:

1. The completed archive must contain exactly one installer (`.exe` or `.msi`). By default it must also be flat: any folder entry or nested path (a ZIP that wraps content in a folder, such as portable apps) disqualifies the archive; it is left untouched. The opt-in "subfolders" setting also accepts archives whose single installer sits inside folder entries.
2. The installer is extracted into the download folder. If only the archive name carries the version (the installer name equals the archive name minus a version-like tail such as `957`), the extracted file is renamed to the archive base name plus the installer's extension. Archives whose installer name already carries the version (`PDFXVE11.zip` → `PDFXVE11.exe`) keep the inner name.
3. The extracted installer inherits the archive's modification and creation time. The archive's modification time is the download time, which keeps sync providers and file managers sorting by download time correctly.
4. The archive is deleted. The audit log records `extracted | <target> | archive=<path>`. If a file with the target name already exists, it is replaced only when it is not newer than the archive; a newer file is kept untouched, the archive stays in place, and an error card is shown.
5. The normal cleanup matching then runs against the extracted installer, so older versions next to it can be cleaned by rules or a card exactly as with regular downloads.
6. The cleanup card's Open button points to the extracted (possibly renamed) installer, since the card is built from the extracted path. Cards show an "Extracted from" note.

Strict mode (default) requires the archive to contain only the installer. A lenient setting in the extension Settings also accepts one installer plus flat companion files (for example a readme); only the installer is extracted. A separate subfolders setting accepts folder-wrapped archives while still requiring a single installer.

Formats and fallback:

- ZIP is handled natively by the C# helper (System.IO.Compression) with no external dependency.
- `.7z` and `.rar` archives are handled through an installed 7-Zip (`7z.exe` in the standard Program Files locations), only if the "7-Zip fallback" setting is enabled and 7-Zip exists. 7-Zip listings are parsed structurally (`Folder = +` / `Attributes = D` tokens, blocks after the `----------` separator), never by filename heuristics.
- Failed extractions (corrupt archive, locked file) produce an `archiveError` card so the archive remains visible and untouched; skipped archives produce no card.

Extraction takes precedence over versioned-rule matching of the archive's own filename: once an archive qualifies, the card is built from the extracted installer. Archives that do not qualify (folder-wrapped, multi-file) still participate in normal matching, so existing rules with `.zip` patterns keep working for them.

### Manual extraction rules

Archives that do not qualify for single-installer extraction can be unpacked completely by a manual extraction rule. Rules use the same `<version>`/`<variable>` pattern syntax as cleanup rules and are scoped to one managed folder; `<version>` must still capture a version-like value, while `<variable>` accepts any text.

When a completed archive matches an enabled rule:

1. All entries are extracted into a staging directory on the archive's volume (the system temp directory when it is on the same volume, otherwise a temporary folder next to the archive), so a failed extraction leaves nothing half-written in the download folder.
2. Every top-level file or folder is moved into the download folder. Nested entries keep the timestamps they had inside the archive.
3. Each top-level item inherits the archive's modification and creation time (creation time where the file system allows it), so the extracted set sorts together by download time.
4. The archive is deleted. The audit log records `extracted-all | <items> | archive=<path>`.

A rule can allow replacing existing files. Without it, any name collision aborts the extraction and shows an error card. With it, existing files are overwritten only when they are not newer than the archive, and an existing top-level folder is merged into; files that are no longer part of the archive stay behind. A file newer than the archive always aborts the rule. `.7z`/`.rar` rules require 7-Zip, otherwise an error card is shown. Rule extraction has its own Settings toggle, independent of the single-installer toggle; single-installer extraction takes precedence when both could apply.

## Rules and settings

Behavior settings and rules are stored in extension storage, not in native-helper `config.json`.

The Settings page (opened from the Download Cleanup window) supports:

- viewing, enabling, disabling, and deleting rules;
- editing the managed folders list, including a per-folder checkbox for whether subdirectories are included (default: included);
- archive extraction settings (single-installer extraction, lenient companions, 7-Zip fallback, subfolder-wrapped installers, manual extraction rules);
- exporting the rules and settings to a JSON file and importing them again on another computer (the import also accepts a full DevTools storage dump from an older extension version). On import, entries whose folders do not exist on the current computer can be skipped; the default-on option uses a filesystem check by the native helper.

Rule types currently include:

- stable exact-filename replacement;
- versioned exact-pattern cleanup;
- complete archive extraction for a matching pattern.

## Project layout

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
│   ├── install-native-host.sh    (Linux: same for ~/.local/share and
│   │                               ~/.config/<browser> manifests)
│   ├── uninstall-native-host.ps1 (Windows: removes the local deployment)
│   └── uninstall-native-host.sh  (Linux: same)
│
└── docs\
```

Build output goes to `published-host\`, which is not committed.

## Key files and responsibilities

| Change needed | Main files to provide in a future chat |
|---|---|
| Cleanup-window layout, buttons, styling | `cleanup.html`, `cleanup.js`, `cleanup.css` |
| Settings page, managed folders, archive settings, rule-management UI | `options.html`, `options.js`, `options.css`, `manifest.json` |
| Download events, queue behavior, rule execution, settings transmission | `service-worker.js` |
| Filename parsing, file matching, deletion, rename, opening files, archive extraction | `native-host\Program.cs` |
| Build target or native-helper dependencies | `DownloadCleanup.Host.csproj` |
| Native host deployment and browser registration | `installer\install-native-host.ps1`, `installer\install-native-host.sh` |
| Managed directories | Extension Settings (per-request `managedDirectories`); fallback `%LOCALAPPDATA%\DownloadCleanup\config.json` (Windows) or `~/.config/DownloadCleanup/config.json` (Linux) |
| Build or installation documentation | `docs\BUILD.md`, `docs\INSTALL.md` |

## Configuration and security boundaries

The managed directories are configured in the extension Settings and sent with every native-messaging request as `managedDirectories`. Each entry is an object:

```json
{ "path": "D:\\Downloads", "includeSubdirectories": true }
```

`includeSubdirectories` defaults to true. When it is false, only files directly inside the folder are managed. When folder entries overlap, the most specific (deepest) matching folder wins entirely, including for denying: a nested folder with subdirectories excluded overrides broader entries for everything below it. The helper validates every path against this per-request list.

Fallback: when a request carries no `managedDirectories` field at all (for example an older extension version, or manual testing of the helper), the helper reads its own configuration file:

```text
Windows: %LOCALAPPDATA%\DownloadCleanup\config.json
Linux:   ~/.config/DownloadCleanup/config.json  (XDG_CONFIG_HOME respected)
```

Entries there are plain path strings and always include subdirectories. Example:

```json
{
  "ManagedDirectories": [
    "D:\\Downloads",
    "D:\\Bootable"
  ]
}
```

An explicitly sent list — including an empty one — always replaces the fallback, so removing all folders in the extension Settings leaves nothing managed.

The helper must refuse actions outside the effective directories.

The extension's `manifest.json` contains a `key` field, so the unpacked extension ID is pinned: it is identical on every machine and browser:

```text
kapodfmhkhfpnphneadfnnbdjbfahbep
```

The native helper is authorized only for this extension ID through the native messaging manifest that the installers generate in the machine-local deployment directory:

```text
Windows: %LOCALAPPDATA%\DownloadCleanup\com.downloadcleanup.host.json
Linux:   ~/.config/<browser>/NativeMessagingHosts/com.downloadcleanup.host.json
```

The published single-file helper doubles as the end-user installer: `DownloadCleanup.Host.exe install` (Windows) or `DownloadCleanup.Host install` (Linux) deploys the embedded extension and the host itself locally and registers every Chromium-based browser; `uninstall` removes it again.

The Brave Native Messaging registration is under:

```text
HKCU\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.downloadcleanup.host
```

Firefox uses its own manifest with `allowed_extensions` and registers under:

```text
Windows: HKCU\Software\Mozilla\NativeMessagingHosts\com.downloadcleanup.host
Linux:   ~/.mozilla/native-messaging-hosts/com.downloadcleanup.host.json
```

The Firefox add-on ID is declared as `browser_specific_settings.gecko.id` in `extension\manifest.json` (`download-cleanup@bro-account.github.io`); the host installer reads it from there.

## Development workflow

- Change extension files, then reload in `brave://extensions` (Chromium-based) or `about:debugging` (Firefox).
- Change native-helper files, then rebuild with `dotnet publish` (the installers rebuild automatically when an SDK is present and the source is newer than the published binary).
- After host changes, rerun `installer\install-native-host.ps1` (or `.sh`) on each machine to refresh the local deployment; nothing per-machine is ever edited inside the synced project folder.
- Change `config.json`, then download a new file; no extension reload is required.
- Test new matching behavior with known old/new file pairs before relying on automation.

## Current known limitations

- No retrospective scan of existing files or download history.
- Filename matching is intentionally conservative.
- Some filename formats may require general parser improvements.
- Files with multiple independently changing fields may not match safely.
- On Windows, opening files uses the shell association; on Linux it requires `xdg-open` (xdg-utils).
- The extension part is browser-agnostic Chromium; the native helper supports Windows (x64) and Linux (x64/arm64). macOS is not supported.
- Only ZIP is supported without 7-Zip installed; `.7z`/`.rar` need 7-Zip and the corresponding setting.
- Archive extraction only applies to archives with a single installer; multi-file archives are never touched, and folder-wrapped archives only with the opt-in subfolders setting.
- Renaming only bridges a version-like tail between installer name and archive name; purely alphabetic differences are never renamed.
- Permanent Firefox installation requires the signed add-on from addons.mozilla.org; a temporary add-on loaded through `about:debugging` disappears when Firefox restarts.

## Suggested future-chat prompt

> I am continuing a Windows and Brave project named Download Cleanup. It is a Manifest V3 extension plus a C# Native Messaging helper. The project cleans older files in configured synced download folders after Brave completes a download. It uses direct deletion, supports stable-name replacement for `(1)` downloads, has user-managed automatic rules, and deliberately avoids retrospective scans. Please read `PROJECT-SUMMARY.md`. I will provide the source files relevant to the requested change based on the file-responsibility table.
