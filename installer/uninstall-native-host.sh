#!/usr/bin/env bash
# Download Cleanup — native host uninstaller (Linux)
#
# Removes the native messaging host registration and the local deployment
# created by install-native-host.sh or "DownloadCleanup.Host install".
# User data (~/.config/DownloadCleanup/config.json and the audit log) is
# kept.
#
# Usage:
#   ./uninstall-native-host.sh
#
# Afterwards remove the Download Cleanup extension on the browser's
# extensions page.

set -euo pipefail

HOST_NAME="com.downloadcleanup.host"

DATA_BASE="${XDG_DATA_HOME:-$HOME/.local/share}"
TARGET_DIR="$DATA_BASE/DownloadCleanup"

BROWSER_ROOTS=(
  "$HOME/.config/chromium"
  "$HOME/.config/BraveSoftware/Brave-Browser"
  "$HOME/.config/google-chrome"
  "$HOME/.config/microsoft-edge"
)

for BROWSER_ROOT in "${BROWSER_ROOTS[@]}"; do
  MANIFEST="$BROWSER_ROOT/NativeMessagingHosts/$HOST_NAME.json"

  if [ -f "$MANIFEST" ]; then
    rm -f "$MANIFEST"
    echo "Removed registration: $MANIFEST"
  fi
done

FIREFOX_MANIFEST="$HOME/.mozilla/native-messaging-hosts/$HOST_NAME.json"

if [ -f "$FIREFOX_MANIFEST" ]; then
  rm -f "$FIREFOX_MANIFEST"
  echo "Removed registration: $FIREFOX_MANIFEST"
fi

rm -f \
  "$TARGET_DIR/DownloadCleanup.Host" \
  "$TARGET_DIR/DownloadCleanup.Host.uninstalled" \
  "$TARGET_DIR/DownloadCleanup.Host.exe" \
  "$TARGET_DIR/DownloadCleanup.Host.exe.uninstalled"

if [ -d "$TARGET_DIR/extension" ]; then
  rm -rf "$TARGET_DIR/extension"
  echo "Removed extension copy: $TARGET_DIR/extension"
fi

CONFIG_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/DownloadCleanup"

echo ""
echo "Kept (user data): $CONFIG_DIR (config.json, audit.log)"
echo "Next step: remove the Download Cleanup extension on the browser's"
echo "extensions page."
