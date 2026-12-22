#!/usr/bin/env bash
# Stops unless the app's signature lets it do what iOS ties to entitlements (.github/workflows/ios.yml, macOS only):
#   bash scripts/check-entitlements.sh <path of App.app>
# Without them the build opens, but the phone gets no push token, or iOS does not offer the panel's saved password. An entitlement
# the provisioning profile does not allow keeps the app from installing.
set -Eeuo pipefail

app="$1"
failed=0
fail() { echo "FAILED: $1"; failed=1; }
domains="<key>com.apple.developer.associated-domains</key>"

signed="$(codesign -d --entitlements - --xml "$app" 2>/dev/null | tr -d '[:space:]')" || signed=""
[[ "$signed" == *"<key>aps-environment</key><string>production</string>"* ]] || fail "The app's signature has no production push entitlement."
[[ "$signed" == *"$domains<array><string>webcredentials:panel.ravencia.com</string></array>"* ]] ||
  fail "The app's signature does not name webcredentials:panel.ravencia.com."

# An archive has no profile before the export.
if [[ -e "$app/embedded.mobileprovision" ]]; then
  profile="$(security cms -D -i "$app/embedded.mobileprovision" 2>/dev/null | tr -d '[:space:]')" || profile=""
  [[ "$profile" == *"$domains"* ]] || fail "The provisioning profile does not allow Associated Domains."
fi

if ((failed == 0)); then echo "The entitlements are there: production push and the saved passwords of panel.ravencia.com."; fi
exit "$failed"
