# Download Cleanup — native host installer (Windows)
#
# Deploys the native messaging host into a LOCAL directory and registers it
# for Brave, Google Chrome, Chromium, and Microsoft Edge. Nothing inside the
# synced project folder is modified, so this script is safe to run on every
# machine that shares the project through a sync provider.
#
# Run it again after every project update to refresh the local deployment.
#
# Usage:
#   .\install-native-host.ps1                      (prompts for the extension ID)
#   .\install-native-host.ps1 -ExtensionId <id>    (non-interactive)
#   .\install-native-host.ps1 -Build               (force a host rebuild first)
#
# The extension ID is shown by brave://extensions / chrome://extensions in
# developer mode after loading the unpacked extension folder.

param(
    [string]$ExtensionId = "",
    [switch]$Build
)

$hostName = "com.downloadcleanup.host"

# extension\manifest.json contains a "key" field; Chromium derives the
# unpacked extension ID from it, so this ID is the same on every machine
# and browser.
$pinnedExtensionId = "kapodfmhkhfpnphneadfnnbdjbfahbep"

$projectRoot = Split-Path -Parent $PSScriptRoot
$sourceExe = Join-Path $projectRoot "published-host\DownloadCleanup.Host.exe"
$programCs = Join-Path $projectRoot "native-host\Program.cs"
$extensionManifestPath = Join-Path $projectRoot "extension\manifest.json"
$targetDir = Join-Path $env:LOCALAPPDATA "DownloadCleanup"
$targetExe = Join-Path $targetDir "DownloadCleanup.Host.exe"
$targetManifest = Join-Path $targetDir "$hostName.json"
$targetFirefoxManifest = Join-Path $targetDir "$hostName.firefox.json"

$firefoxExtensionId = ""
if (Test-Path $extensionManifestPath) {
    $extensionManifest = Get-Content $extensionManifestPath -Raw |
        ConvertFrom-Json
    $firefoxExtensionId =
        $extensionManifest.browser_specific_settings.gecko.id
}

if ([string]::IsNullOrWhiteSpace($firefoxExtensionId)) {
    Write-Warning "No Firefox extension ID found in extension\manifest.json; skipping Firefox registration."
}

# --- Extension ID -----------------------------------------------------------

$existingId = ""

if (Test-Path $targetManifest) {
    try {
        $existingManifest = Get-Content $targetManifest -Raw |
            ConvertFrom-Json
        $existingId = ($existingManifest.allowed_origins |
            Select-Object -First 1) -replace "^chrome-extension://", "" -replace "/$", ""
    } catch {
        $existingId = ""
    }
}

if ([string]::IsNullOrWhiteSpace($ExtensionId)) {
    if ($existingId) {
        Write-Host "Current extension ID: $existingId"
        $ExtensionId = Read-Host "Extension ID (press Enter to keep the current one)"
    } else {
        $ExtensionId = Read-Host "Extension ID (press Enter to use the pinned unpacked ID $pinnedExtensionId)"
    }

    if ([string]::IsNullOrWhiteSpace($ExtensionId)) {
        $ExtensionId = if ($existingId) { $existingId } else { $pinnedExtensionId }
    }
}

if ($ExtensionId -notmatch "^[a-p]{32}$") {
    throw "The extension ID must be 32 characters from a-p, as shown by the browser's extension page."
}

# --- Host binary ------------------------------------------------------------

$ErrorActionPreference = "Stop"

$dotnetExecutable = $null

# A user-local SDK (for example %LOCALAPPDATA%\Microsoft\dotnet from
# dotnet-install.ps1) is sufficient. It is often not first on PATH because a
# machine-wide runtime-only dotnet.exe shadows it, so probe both locations.
$dotnetCandidates = @("dotnet")

if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
    $dotnetCandidates += Join-Path $env:DOTNET_ROOT "dotnet.exe"
}

$dotnetCandidates += Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
$dotnetCandidates += Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"

foreach ($candidate in $dotnetCandidates) {
    $command = Get-Command $candidate -ErrorAction SilentlyContinue

    if (-not $command) {
        continue
    }

    $sdkList = @(& $command.Source --list-sdks 2>$null)

    if ($sdkList.Count -gt 0) {
        $dotnetExecutable = $command.Source
        break
    }
}

$hasSdk = $null -ne $dotnetExecutable

$sourceMissing = -not (Test-Path $sourceExe)
$sourceStale = $false

if (-not $sourceMissing) {
    $exeTime = (Get-Item $sourceExe).LastWriteTime

    # The host embeds the extension and depends on the project file, so each
    # of them counts as a build input when deciding whether it is stale.
    $buildInputs = @(
        $programCs,
        (Join-Path $projectRoot "native-host\DownloadCleanup.Host.csproj")
    ) + @(
        Get-ChildItem (Join-Path $projectRoot "extension") -Recurse -File |
            ForEach-Object FullName
    )

    foreach ($inputPath in $buildInputs) {
        if ((Test-Path $inputPath) -and
            (Get-Item $inputPath).LastWriteTime -gt $exeTime) {
            $sourceStale = $true
            break
        }
    }
}

if ($Build -and -not $hasSdk) {
    Write-Warning "-Build was requested, but no .NET SDK was found. Using the existing binary."
}

if (($sourceMissing -or $sourceStale -or $Build) -and $hasSdk) {
    if ($sourceMissing) {
        Write-Host "Published host binary not found; building it."
    } elseif ($sourceStale) {
        Write-Host "Source files are newer than the published binary; rebuilding the host."
    }

    Push-Location (Join-Path $projectRoot "native-host")

    try {
        & $dotnetExecutable publish -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -o (Join-Path $projectRoot "published-host") |
            Out-Null

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }
    } finally {
        Pop-Location
    }

    $sourceStale = $false
}

if (-not (Test-Path $sourceExe)) {
    throw "Host binary not found: $sourceExe`nBuild it on a machine with the .NET SDK (see docs\INSTALL.md) and let it sync, then rerun this script."
}

if ($sourceStale) {
    Write-Warning "The published binary is older than the source files and no .NET SDK is available here. Deploying the existing binary; run 'dotnet publish' on a machine with the SDK and sync to update it."
}

# --- Local deployment -------------------------------------------------------

New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

try {
    Copy-Item $sourceExe $targetExe -Force
} catch {
    throw "Could not overwrite $targetExe.`nClose the browser (the host may be running) and rerun this script."
}

$manifest = [ordered]@{
    name = $hostName
    description = "Download Cleanup native filesystem helper"
    path = $targetExe
    type = "stdio"
    allowed_origins = @("chrome-extension://$ExtensionId/")
}

$manifestJson = $manifest | ConvertTo-Json

# Write without a BOM: some Chromium builds reject manifests with one.
[System.IO.File]::WriteAllText(
    $targetManifest,
    $manifestJson,
    (New-Object System.Text.UTF8Encoding($false))
)

Write-Host "Deployed host binary:"
Write-Host "  $targetExe"
Write-Host "Generated native messaging manifest:"
Write-Host "  $targetManifest"

if ($firefoxExtensionId) {
    $firefoxManifest = [ordered]@{
        name = $hostName
        description = "Download Cleanup native filesystem helper"
        path = $targetExe
        type = "stdio"
        allowed_extensions = @($firefoxExtensionId)
    }

    [System.IO.File]::WriteAllText(
        $targetFirefoxManifest,
        ($firefoxManifest | ConvertTo-Json),
        (New-Object System.Text.UTF8Encoding($false))
    )

    Write-Host "Generated Firefox native messaging manifest:"
    Write-Host "  $targetFirefoxManifest"
}

# --- Browser registration ---------------------------------------------------

$registryPaths = @(
    "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Chromium\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostName"
)

foreach ($registryPath in $registryPaths) {
    New-Item -Path $registryPath -Force | Out-Null
    Set-ItemProperty -Path $registryPath -Name "(Default)" -Value $targetManifest

    Write-Host "Registered: $registryPath"
}

if ($firefoxExtensionId) {
    $firefoxRegistryPath =
        "HKCU:\Software\Mozilla\NativeMessagingHosts\$hostName"

    New-Item -Path $firefoxRegistryPath -Force | Out-Null
    Set-ItemProperty -Path $firefoxRegistryPath -Name "(Default)" `
        -Value $targetFirefoxManifest

    Write-Host "Registered: $firefoxRegistryPath"
}

# config.json and audit.log in the same folder are managed by the host
# itself and are intentionally left untouched.

Write-Host ""
Write-Host "Extension ID: $ExtensionId"
Write-Host ""
Write-Host "Next steps:"
Write-Host "  1. Reload the extension in the browser (brave://extensions)."
Write-Host "  2. Open Download Cleanup Settings and confirm the managed folders"
Write-Host "     and archive extraction settings for this machine."
Write-Host ""
Write-Host "Rerun this script after every project update to refresh the deployment."
