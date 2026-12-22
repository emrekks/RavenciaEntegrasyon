#!/usr/bin/env bash
# Builds the release archive that is signed for the App Store at the export (.github/workflows/ios.yml, macOS only):
#   BUILD_NUMBER=<number> bash scripts/archive.sh <archive path>
# Archived without signing, because that would ask for a development certificate and a registered device on every new runner. The
# export carries over the entitlements of the archived app's signature, so the app gets an ad-hoc signature that has them.
set -Eeuo pipefail

archive="$1"
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
npx cap sync ios
xcodebuild archive -quiet -project ios/App/App.xcodeproj -scheme App -configuration Release \
  -destination "generic/platform=iOS" -archivePath "$archive" CURRENT_PROJECT_VERSION="$BUILD_NUMBER" CODE_SIGNING_ALLOWED=NO

app="$archive/Products/Applications/App.app"
entitlements="$(mktemp)"
trap 'rm -f "$entitlements"' EXIT
# The value of APS_ENVIRONMENT in the Release configuration.
cp ios/App/App/App.entitlements "$entitlements"
plutil -replace aps-environment -string production "$entitlements"

# The parts first: an app with an unsigned framework cannot be signed.
if [[ -d "$app/Frameworks" ]]; then
  find "$app/Frameworks" -maxdepth 1 \( -name '*.framework' -o -name '*.dylib' \) -exec codesign --force --sign - {} +
fi
codesign --force --sign - --entitlements "$entitlements" "$app"
