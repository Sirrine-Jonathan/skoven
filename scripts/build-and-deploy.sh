#!/usr/bin/env bash
# Skoven — Build development APK and deploy to connected Quest 3
#
# Usage:
#   ./scripts/build-and-deploy.sh          # build + deploy
#   ./scripts/build-and-deploy.sh --build  # build only, no deploy
#   ./scripts/build-and-deploy.sh --deploy # deploy last build, no rebuild
#
# Requirements:
#   - Unity 6000.6.3f1 installed via Unity Hub
#   - Quest 3 connected via USB or Wi-Fi with ADB debugging enabled
#   - adb available on PATH (bundled with Unity Android Player)

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
UNITY="/Applications/Unity/Hub/Editor/6000.6.3f1/Unity.app/Contents/MacOS/Unity"
PROJECT_PATH="$REPO_ROOT/unity"
BUILD_DIR="$REPO_ROOT/builds"
APK_PATH="$BUILD_DIR/Skoven-dev.apk"
PACKAGE="com.sirrine.skoven"
ACTIVITY="com.unity3d.player.UnityPlayerGameActivity"
DEVICE="${QUEST_SERIAL:-2G0YC1ZFCN01JN}"

# ADB bundled with Unity (fallback to system adb)
ADB_UNITY="/Applications/Unity/Hub/Editor/6000.6.3f1/PlaybackEngines/AndroidPlayer/SDK/platform-tools/adb"
ADB=$(command -v adb 2>/dev/null || echo "$ADB_UNITY")

BUILD=true
DEPLOY=true

for arg in "$@"; do
  case "$arg" in
    --build)  DEPLOY=false ;;
    --deploy) BUILD=false ;;
  esac
done

mkdir -p "$BUILD_DIR"

echo "=== Git Provenance ==="
echo "  Branch: $(git -C "$REPO_ROOT" branch --show-current)"
echo "  Commit: $(git -C "$REPO_ROOT" rev-parse HEAD)"

# ── Build ──────────────────────────────────────────────────────────────────
if [ "$BUILD" = true ]; then
  echo ""
  echo "▶ Building Skoven development APK..."
  echo "  Project: $PROJECT_PATH"
  echo "  Output:  $APK_PATH"
  echo ""

  BUILD_EXIT=0
  "$UNITY" \
    -quit \
    -batchmode \
    -nographics \
    -projectPath "$PROJECT_PATH" \
    -buildTarget Android \
    -executeMethod SkovenBuild.BuildDevelopmentApk \
    -customBuildPath "$APK_PATH" \
    -logFile "$BUILD_DIR/build.log" || BUILD_EXIT=$?

  if [ $BUILD_EXIT -ne 0 ]; then
    echo ""
    echo "✗ Build failed (exit $BUILD_EXIT). Last 40 lines of build log:"
    echo "──────────────────────────────────────────────"
    tail -40 "$BUILD_DIR/build.log"
    echo "──────────────────────────────────────────────"
    echo "  Full log: $BUILD_DIR/build.log"
    exit $BUILD_EXIT
  fi

  echo "✓ Build succeeded: $APK_PATH"
  ls -lh "$APK_PATH"
  echo "  Local SHA-256: $(shasum -a 256 "$APK_PATH" | awk '{print $1}')"
  # Also keep Builds/Skoven.apk synced for install.sh compatibility
  mkdir -p "$REPO_ROOT/Builds"
  cp "$APK_PATH" "$REPO_ROOT/Builds/Skoven.apk"
fi

# ── Deploy ─────────────────────────────────────────────────────────────────
if [ "$DEPLOY" = true ]; then
  echo ""
  echo "▶ Deploying to Quest 3 ($DEVICE)..."

  # Confirm device is connected
  if ! "$ADB" -s "$DEVICE" get-state 2>/dev/null | grep -q "device"; then
    echo "✗ Device $DEVICE not found. Check USB/Wi-Fi ADB connection and try again."
    exit 1
  fi

  # Enable USB reverse tethering for Companion Server on port 8765
  "$ADB" -s "$DEVICE" reverse tcp:8765 tcp:8765 || true
  echo "✓ Configured adb reverse tcp:8765 tcp:8765"

  # Install (replace existing)
  "$ADB" -s "$DEVICE" install -r "$APK_PATH"

  echo "✓ Installed $PACKAGE on device $DEVICE"
  echo ""
  echo "▶ Launching app..."
  "$ADB" -s "$DEVICE" shell am force-stop "$PACKAGE" || true
  "$ADB" -s "$DEVICE" shell am start -n "$PACKAGE/$ACTIVITY"

  sleep 2

  echo ""
  echo "=== Cryptographic On-Device Provenance ==="
  LOCAL_SHA=$(shasum -a 256 "$APK_PATH" | awk '{print $1}')
  REMOTE_PATH=$("$ADB" -s "$DEVICE" shell pm path "$PACKAGE" | sed 's/package://' | tr -d '\r')
  REMOTE_SHA=$("$ADB" -s "$DEVICE" shell sha256sum "$REMOTE_PATH" | awk '{print $1}')
  UPDATE_INFO=$("$ADB" -s "$DEVICE" shell dumpsys package "$PACKAGE" | grep -E "versionCode|versionName|lastUpdateTime" | tr '\n' ' ')
  ACTIVE_PID=$("$ADB" -s "$DEVICE" shell pidof "$PACKAGE" | tr -d '\r' || true)

  echo "  Local SHA-256:     $LOCAL_SHA"
  echo "  On-Device SHA-256: $REMOTE_SHA"
  echo "  Package Info:      $UPDATE_INFO"
  echo "  Active PID:        ${ACTIVE_PID:-starting}"
  echo "=========================================="
fi
