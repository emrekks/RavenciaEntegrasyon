#!/usr/bin/env bash
# Starts the app simulator-screenshots.sh installed once more and saves <name>.png and the app's log (macOS only):
#   [SIMCTL_CHILD_PANEL_SCRIPT=<script for the page>] bash scripts/simulator-relaunch.sh <simulator udid> <output folder> <name> [<app argument>...]
set -Eeuo pipefail

device="$1" out="$2" name="$3"
shift 3
xcrun simctl launch --terminate-running-process --console-pty "$device" com.ravencia.panel "$@" < /dev/null > "$out/$name.log" 2>&1 &
trap 'kill %1 2>/dev/null || true' EXIT
sleep 20 # the page's load, its own drawing and the script's effect
xcrun simctl io "$device" screenshot "$out/$name.png"
