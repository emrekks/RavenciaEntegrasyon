#!/usr/bin/env bash
# Deletes what sign-for-app-store.sh left on the machine: the temporary keychain, its place in the search list and every key file.
#   bash scripts/delete-signing-keys.sh <folder> <folder of the App Store Connect key>
# No -e: each thing is deleted whatever became of the one before.
set -uo pipefail

folder="$1"
status=0
if [[ -f "$folder/keychains" ]]; then
  keychains=()
  while IFS= read -r line; do
    line="$(sed -E 's/^[[:space:]]*"?//; s/"?[[:space:]]*$//' <<< "$line")"
    if [[ -n "$line" ]]; then keychains+=("$line"); fi
  done < "$folder/keychains"
  if ((${#keychains[@]})); then security list-keychains -d user -s "${keychains[@]}" > /dev/null 2>&1 || status=1; fi
fi
keychain="$folder/signing.keychain-db"
if [[ -e "$keychain" ]]; then security delete-keychain "$keychain" > /dev/null 2>&1 || status=1; fi
rm -rf "$2" "$folder/certificate" "$keychain" || status=1
if ((status)); then echo "::error::Not every signing key or keychain setting could be removed from the runner."; else echo "The keys are deleted."; fi
exit "$status"
