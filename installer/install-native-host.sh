#!/usr/bin/env bash
# Download Cleanup — native host installer (Linux)
#
# Deploys the native messaging host into a LOCAL directory and registers it
# for Chromium-based browsers (Chromium, Brave, Google Chrome, Microsoft
# Edge). Nothing inside the synced project folder is modified, so this
# script is safe to run on every machine that shares the project through a
# sync provider.
#
# Run it again after every project update to refresh the local deployment.
#
# Usage:
#   ./install-native-host.sh                  (prompts for the extension ID)
#   ./install-native-host.sh <extension-id>   (non-interactive)
#   ./install-native-host.sh --build          (force a host rebuild first)
#
# The extension ID is shown by the browser's extension page in developer
# mode after loading the unpacked extension folder.

set -euo pipefail

HOST_NAME="com.downloadcleanup.host"

# extension/manifest.json contains a "key" field; Chromium derives the
# unpacked extension ID from it, so this ID is the same on every machine
# and browser.
PINNED_EXTENSION_ID="kapodfmhkhfpnphneadfnnbdjbfahbep"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
PROGRAM_CS="$PROJECT_ROOT/native-host/Program.cs"
PROJECT_FILE="$PROJECT_ROOT/native-host/DownloadCleanup.Host.csproj"

# Firefox identifies extensions by add-on ID instead of origin.
FIREFOX_EXTENSION_ID="$(sed -n 's/.*"id"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' \
  "$PROJECT_ROOT/extension/manifest.json" | head -n 1)"

ARCH="$(uname -m)"
case "$ARCH" in
  aarch64|arm64) RID="linux-arm64" ;;
  x86_64)        RID="linux-x64" ;;
  *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;;
esac

SOURCE_BIN="$PROJECT_ROOT/published-host/$RID/DownloadCleanup.Host"

# XDG convention: programs live in the data directories.
DATA_BASE="${XDG_DATA_HOME:-$HOME/.local/share}"
TARGET_DIR="$DATA_BASE/DownloadCleanup"
TARGET_BIN="$TARGET_DIR/DownloadCleanup.Host"

BUILD_REQUESTED=0
EXTENSION_ID="${1:-}"
if [ "$EXTENSION_ID" = "--build" ]; then
  BUILD_REQUESTED=1
  EXTENSION_ID="${2:-}"
fi

# --- Extension ID -----------------------------------------------------------

existing_id=""
for CANDIDATE in "$HOME/.config"/*"/NativeMessagingHosts/$HOST_NAME.json"; do
  if [ -f "$CANDIDATE" ]; then
    existing_id=$(grep -o 'chrome-extension://[^"]*' "$CANDIDATE" |
      head -n 1 | sed 's|chrome-extension://||; s|/$||')
    break
  fi
done

if [ -z "$EXTENSION_ID" ]; then
  if [ -n "$existing_id" ]; then
    read -r -p "Extension ID (press Enter to keep the current one: $existing_id): " EXTENSION_ID
    if [ -z "$EXTENSION_ID" ]; then
      EXTENSION_ID="$existing_id"
    fi
  else
    read -r -p "Extension ID (press Enter to use the pinned unpacked ID $PINNED_EXTENSION_ID): " EXTENSION_ID
    if [ -z "$EXTENSION_ID" ]; then
      EXTENSION_ID="$PINNED_EXTENSION_ID"
    fi
  fi
fi

if ! [[ "$EXTENSION_ID" =~ ^[a-p]{32}$ ]]; then
  echo "The extension ID must be 32 characters from a-p, as shown by the browser's extension page." >&2
  exit 1
fi

# --- Host binary ------------------------------------------------------------

DOTNET=""
if command -v dotnet >/dev/null 2>&1; then
  DOTNET="dotnet"
elif [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
fi

HAS_SDK=0
if [ -n "$DOTNET" ] && [ "$($DOTNET --list-sdks 2>/dev/null | wc -l)" -gt 0 ]; then
  HAS_SDK=1
fi

if [ "$BUILD_REQUESTED" -eq 1 ] && [ "$HAS_SDK" -eq 0 ]; then
  echo "Warning: --build was requested, but no .NET SDK was found. Using the existing binary." >&2
fi

SOURCE_MISSING=0
SOURCE_STALE=0
if [ ! -f "$SOURCE_BIN" ]; then
  SOURCE_MISSING=1
elif [ -n "$(find "$PROGRAM_CS" "$PROJECT_FILE" "$PROJECT_ROOT/extension" \
  -newer "$SOURCE_BIN" -print -quit 2>/dev/null)" ]; then
  SOURCE_STALE=1
fi

if [ "$SOURCE_MISSING" -eq 1 ] || [ "$SOURCE_STALE" -eq 1 ] || { [ "$BUILD_REQUESTED" -eq 1 ] && [ "$HAS_SDK" -eq 1 ]; }; then
  if [ "$HAS_SDK" -eq 1 ]; then
    if [ "$SOURCE_MISSING" -eq 1 ]; then
      echo "Published host binary not found; building it."
    elif [ "$SOURCE_STALE" -eq 1 ]; then
      echo "Source files are newer than the published binary; rebuilding the host."
    fi

    (cd "$PROJECT_ROOT/native-host" && "$DOTNET" publish -c Release -r "$RID" \
      --self-contained true -p:PublishSingleFile=true \
      -o "$PROJECT_ROOT/published-host/$RID" >/dev/null)

    SOURCE_STALE=0
  fi
fi

if [ ! -f "$SOURCE_BIN" ]; then
  echo "Host binary not found: $SOURCE_BIN" >&2
  echo "Build it on a machine with the .NET SDK (see docs/INSTALL.md) and let it sync, then rerun this script." >&2
  exit 1
fi

if [ "$SOURCE_STALE" -eq 1 ]; then
  echo "Warning: the published binary is older than the source files and no .NET SDK is available here." >&2
  echo "Deploying the existing binary; run 'dotnet publish' on a machine with the SDK and sync to update it." >&2
fi

# --- Local deployment -------------------------------------------------------

mkdir -p "$TARGET_DIR"
cp -f "$SOURCE_BIN" "$TARGET_BIN"
chmod +x "$TARGET_BIN"

# --- Browser registration ----------------------------------------------------

BROWSER_ROOTS=(
  "$HOME/.config/chromium"
  "$HOME/.config/BraveSoftware/Brave-Browser"
  "$HOME/.config/google-chrome"
  "$HOME/.config/microsoft-edge"
)

registered=0

for BROWSER_ROOT in "${BROWSER_ROOTS[@]}"; do
  if [ ! -d "$BROWSER_ROOT" ]; then
    continue
  fi

  TARGET_DIR_MANIFEST="$BROWSER_ROOT/NativeMessagingHosts"
  mkdir -p "$TARGET_DIR_MANIFEST"

  cat > "$TARGET_DIR_MANIFEST/$HOST_NAME.json" <<EOF
{
  "name": "$HOST_NAME",
  "description": "Download Cleanup native filesystem helper",
  "path": "$TARGET_BIN",
  "type": "stdio",
  "allowed_origins": [
    "chrome-extension://$EXTENSION_ID/"
  ]
}
EOF

  echo "Registered: $TARGET_DIR_MANIFEST/$HOST_NAME.json"
  registered=$((registered + 1))
done

if [ "$registered" -eq 0 ]; then
  # No browser has been started yet; fall back to Chromium so a fresh
  # installation still works out of the box.
  TARGET_DIR_MANIFEST="$HOME/.config/chromium/NativeMessagingHosts"
  mkdir -p "$TARGET_DIR_MANIFEST"

  cat > "$TARGET_DIR_MANIFEST/$HOST_NAME.json" <<EOF
{
  "name": "$HOST_NAME",
  "description": "Download Cleanup native filesystem helper",
  "path": "$TARGET_BIN",
  "type": "stdio",
  "allowed_origins": [
    "chrome-extension://$EXTENSION_ID/"
  ]
}
EOF

  echo "No existing browser configuration found; registered for Chromium:"
  echo "  $TARGET_DIR_MANIFEST/$HOST_NAME.json"
fi

# --- Firefox registration ----------------------------------------------------

if [ -z "$FIREFOX_EXTENSION_ID" ]; then
  echo "Warning: no Firefox extension ID found in extension/manifest.json; skipping Firefox registration." >&2
elif [ ! -d "$HOME/.mozilla" ]; then
  echo "Firefox configuration not found; skipped Firefox registration."
else
  FIREFOX_MANIFEST_DIR="$HOME/.mozilla/native-messaging-hosts"
  mkdir -p "$FIREFOX_MANIFEST_DIR"

  cat > "$FIREFOX_MANIFEST_DIR/$HOST_NAME.json" <<EOF
{
  "name": "$HOST_NAME",
  "description": "Download Cleanup native filesystem helper",
  "path": "$TARGET_BIN",
  "type": "stdio",
  "allowed_extensions": [
    "$FIREFOX_EXTENSION_ID"
  ]
}
EOF

  echo "Registered for Firefox: $FIREFOX_MANIFEST_DIR/$HOST_NAME.json"
fi

echo ""
echo "Deployed host binary:"
echo "  $TARGET_BIN"
echo "Extension ID: $EXTENSION_ID"
echo ""
echo "Next steps:"
echo "  1. Reload the extension in the browser."
echo "  2. Open Download Cleanup Settings and confirm the managed folders"
echo "     and archive extraction settings for this machine."
echo ""
echo "Firefox (development, temporary until restart):"
echo "  about:debugging#/runtime/this-firefox -> Load Temporary Add-on"
echo ""
echo "Rerun this script after every project update to refresh the deployment."
