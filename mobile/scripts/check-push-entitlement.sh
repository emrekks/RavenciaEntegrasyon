#!/usr/bin/env bash
# Stops unless the app is signed for Apple's production push service (.github/workflows/ios.yml, macOS only):
#   bash scripts/check-push-entitlement.sh <path of App.app>
# Without it the build installs and opens, but iOS gives the phone no push token.
set -Eeuo pipefail

value="$(codesign -d --entitlements - --xml "$1" 2>/dev/null | plutil -extract aps-environment raw -o - - 2>/dev/null)" || value="missing"
if [[ "$value" != production ]]; then
  echo "aps-environment is \"$value\" in the signature of $1; it must be \"production\"." >&2
  exit 1
fi
echo "aps-environment is production."
