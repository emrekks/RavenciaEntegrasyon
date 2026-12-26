#!/usr/bin/env bash
# Builds the app, boots the iPhone simulator, starts the app fresh and saves screenshots (.github/workflows/ios.yml, macOS only):
#   RAVENCIA_PANEL_URL=<address> bash scripts/simulator-screenshots.sh <simulator udid> <output folder> <page name> [<log line to wait for>]
# Saves <page name>-launch.png right after the start and <page name>.png once a page has loaded after the given log line, with the
# build output and the app's log beside them.
set -Eeuo pipefail

device="$1" out="$2" name="$3" expected="${4:-}"
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
mkdir -p "$out"
log="$out/$name.log" build_log="$out/$name-build.log"

fail() {
  echo "$1" >&2
  tail -n 80 "$2" >&2
  bash scripts/simulator-picture.sh "$device" "$out/$name-failed.png" || true
  exit 1
}

npx cap sync ios
echo "Building; the output is in $build_log"
xcodebuild build -project ios/App/App.xcodeproj -scheme App -configuration Debug \
  -destination "platform=iOS Simulator,id=$device" -derivedDataPath build/simulator CODE_SIGNING_ALLOWED=NO \
  > "$build_log" 2>&1 || fail "The build failed:" "$build_log"

# Booted after the build: a freshly booted simulator indexes for minutes and starves the compiler.
echo "Booting"
xcrun simctl bootstatus "$device" -b
# The sign-in page moves all the time, and the simulator draws without a graphics card on a hosted runner: it fell so far behind that a
# picture took minutes. The panel stands still for a phone with Reduce Motion on.
xcrun simctl spawn "$device" defaults write com.apple.Accessibility ReduceMotionEnabled -bool true
echo "Installing"
xcrun simctl uninstall "$device" com.ravencia.panel || true
xcrun simctl install "$device" build/simulator/Build/Products/Debug-iphonesimulator/App.app

# Debug builds print Capacitor's log to the console; "WebView loaded" is written when a page has finished loading.
echo "Starting"
: > "$log"
xcrun simctl launch --console-pty "$device" com.ravencia.panel < /dev/null > "$log" 2>&1 &
trap 'kill %1 2>/dev/null || true' EXIT

# True once the log has a line with $1 and, after it, one with $2.
logged() {
  awk -v first="$1" -v then="$2" 'index($0, first) { seen = 1 } seen && index($0, then) { found = 1 } END { exit !found }' "$log"
}
wait_for() {
  for _ in $(seq 1 "$3"); do
    if logged "$1" "$2"; then return 0; fi
    sleep 0.5
  done
  return 1
}

sleep 1
bash scripts/simulator-picture.sh "$device" "$out/$name-launch.png"
wait_for "$expected" "WebView loaded" 360 || fail "No page loaded within three minutes:" "$log"
sleep 8 # the page draws itself after its load event
bash scripts/simulator-picture.sh "$device" "$out/$name.png"
