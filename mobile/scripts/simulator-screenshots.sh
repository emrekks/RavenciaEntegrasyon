#!/usr/bin/env bash
# Builds the app for the booted iPhone simulator, starts it fresh and saves screenshots (.github/workflows/ios.yml, macOS only):
#   RAVENCIA_PANEL_URL=<address> bash scripts/simulator-screenshots.sh <simulator udid> <output folder> <page name> [<log line to wait for>]
# Saves <page name>-launch.png right after the start and <page name>.png once a page has loaded after the given log line.
set -Eeuo pipefail

device="$1" out="$2" name="$3" expected="${4:-}"
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
mkdir -p "$out"

npx cap sync ios
xcodebuild build -quiet -project ios/App/App.xcodeproj -scheme App -configuration Debug \
  -destination "platform=iOS Simulator,id=$device" -derivedDataPath build/simulator CODE_SIGNING_ALLOWED=NO

xcrun simctl uninstall "$device" com.ravencia.panel || true
xcrun simctl install "$device" build/simulator/Build/Products/Debug-iphonesimulator/App.app

# Debug builds print Capacitor's log to the console; "WebView loaded" is written when a page has finished loading.
log="$out/$name.log"
: > "$log"
xcrun simctl launch --console-pty "$device" com.ravencia.panel > "$log" 2>&1 &
console=$!
trap 'kill "$console" 2>/dev/null || true' EXIT
until grep -q "Loading app at" "$log"; do
  kill -0 "$console" 2>/dev/null || { echo "The app did not start:" >&2; cat "$log" >&2; exit 1; }
  sleep 0.2
done
xcrun simctl io "$device" screenshot "$out/$name-launch.png"

for _ in $(seq 1 60); do
  if awk -v expected="$expected" 'index($0, expected) { seen = 1 } seen && /WebView loaded/ { found = 1 } END { exit !found }' "$log"; then
    sleep 8 # the page draws itself after its load event
    xcrun simctl io "$device" screenshot "$out/$name.png"
    exit 0
  fi
  sleep 1
done
xcrun simctl io "$device" screenshot "$out/$name-timeout.png"
echo "No page loaded within a minute:" >&2
cat "$log" >&2
exit 1
