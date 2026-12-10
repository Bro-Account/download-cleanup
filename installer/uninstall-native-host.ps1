# Download Cleanup — native host uninstaller (Windows)
#
# Removes the native messaging host registration and the local deployment
# created by install-native-host.ps1 or "DownloadCleanup.Host.exe install".
# User data (config.json, audit.log) is kept.
#
# Usage:
#   .\uninstall-native-host.ps1
#
# Afterwards remove the Download Cleanup extension on the browser's
# extensions page (brave://extensions / chrome://extensions).

$hostName = "com.downloadcleanup.host"
$targetDir = Join-Path $env:LOCALAPPDATA "DownloadCleanup"

$registryPaths = @(
    "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Chromium\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Mozilla\NativeMessagingHosts\$hostName"
)

foreach ($registryPath in $registryPaths) {
    if (Test-Path $registryPath) {
        Remove-Item $registryPath -Recurse -Force
        Write-Host "Removed registration: $registryPath"
    }
}

foreach ($fileName in @(
        "$hostName.json",
        "$hostName.firefox.json",
        "DownloadCleanup.Host.exe",
        "DownloadCleanup.Host.exe.uninstalled"
    )) {
    $path = Join-Path $targetDir $fileName

    if (Test-Path $path) {
        Remove-Item $path -Force
        Write-Host "Removed file: $path"
    }
}

$extensionDirectory = Join-Path $targetDir "extension"

if (Test-Path $extensionDirectory) {
    Remove-Item $extensionDirectory -Recurse -Force
    Write-Host "Removed extension copy: $extensionDirectory"
}

Write-Host ""
Write-Host "Kept (user data): config.json, audit.log in $targetDir"
Write-Host "Next step: remove the Download Cleanup extension on the"
Write-Host "browser's extensions page (brave://extensions)."
