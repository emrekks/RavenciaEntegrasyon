#!/usr/bin/env bash
# Starts the app simulator-screenshots.sh installed once more and saves <name>.png and the app's log (macOS only):
# once the log has the line WAIT_FOR names (default: a page has loaded) and the page has had time to draw.
#   [WAIT_FOR=<log line>] [SIMCTL_CHILD_PANEL_SCRIPT=<script for the page>] bash scripts/simulator-relaunch.sh <simulator udid> <output folder> <name> [<app argument>...]
set -Eeuo pipefail

device="$1" out="$2" name="$3"
shift 3
scripts="$(dirname -- "${BASH_SOURCE[0]}")" log="$out/$name.log"
# No field takes the focus here, so no keyboard comes: with it on screen the next start took two minutes. The sign-in picture has it.
still="$(cat "$scripts/simulator-still.js")HTMLElement.prototype.focus = () => {};"
export SIMCTL_CHILD_PANEL_SCRIPT="$still${SIMCTL_CHILD_PANEL_SCRIPT:-}"
: > "$log"
xcrun simctl launch --terminate-running-process --console-pty "$device" com.ravencia.panel "$@" < /dev/null > "$log" 2>&1 &
trap 'kill %1 2>/dev/null || true' EXIT
expected="${WAIT_FOR:-WebView loaded}" deadline=$((SECONDS + 150))
until grep -qF -- "$expected" "$log"; do
  if ((SECONDS >= deadline)); then
    echo "$name: no \"$expected\" in the app's log within 150 seconds:" >&2
    tail -n 40 "$log" >&2
    bash "$scripts/simulator-picture.sh" "$device" "$out/$name-failed.png" || true
    exit 1
  fi
  sleep 1
done
sleep 12 # the page's own drawing and the script's effect
bash "$scripts/simulator-picture.sh" "$device" "$out/$name.png"
if grep -F "ERROR MESSAGE" "$log"; then
  echo "$name: the app refused what the page asked of it." >&2
  exit 1
fi
