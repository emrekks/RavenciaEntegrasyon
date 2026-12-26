#!/usr/bin/env bash
# Saves the simulator's screen (macOS only): bash scripts/simulator-picture.sh <simulator udid> <file.png>
# simctl waits without a limit for a simulator that cannot draw: on a slow runner that used up the whole step. So each try has a
# minute, and there are two; the first often ends when the page has settled.
set -Eeuo pipefail

device="$1" file="$2"
for try in 1 2; do
  # macOS has no timeout(1). The alarm outlives exec and ends simctl.
  if perl -e 'alarm shift; exec @ARGV or die "$!\n"' 60 xcrun simctl io "$device" screenshot "$file"; then exit 0; fi
  echo "Try $try: no picture for $(basename "$file") within a minute." >&2
  top -l 2 -s 2 -n 8 -o cpu -stats command,cpu,mem | tail -n 20 >&2 || true
done
exit 1
