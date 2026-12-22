#!/usr/bin/env bash
# Signs the release archive for App Store Connect (.github/workflows/ios.yml, macOS only):
#   KEY_ID=… ISSUER_ID=… TEAM_ID=… KEY_FILE=<.p8> bash scripts/sign-for-app-store.sh <archive> <folder>
# Runners are scarce, so one run tries the ways in turn and keeps the first whose signature passes the checks, as
# <folder>/App.ipa; the upload takes only that file. With TEMPORARY_CERTIFICATE=true the last way may make a certificate.
set -Eeuo pipefail

archive="$1"
folder="$2"
scripts="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
bundle="com.ravencia.panel"
mkdir -p "$folder"

options="$folder/export-options.plist"
plutil -create xml1 "$options"
plutil -insert method -string app-store-connect "$options"
plutil -insert destination -string export "$options"
plutil -insert signingStyle -string automatic "$options"
plutil -insert teamID -string "$TEAM_ID" "$options"
plutil -insert manageAppVersionAndBuildNumber -bool NO "$options"

# What App Store Connect needs to be true of every part, without the name on the certificate: codesign writes a name with a
# letter outside ASCII decomposed, the certificate holds it composed, and the signature then fails its own requirement
# (https://developer.apple.com/forums/thread/843700).
team_requirement="anchor apple generic and certificate leaf[subject.OU] = \"$TEAM_ID\" and certificate 1[field.1.2.840.113635.100.6.2.1] exists"

outcomes=()
outcome() { echo "candidate $1"; outcomes+=("candidate $1"); }

# export_archive <archive> <name>: the signed app is in $folder/<name>/ipa/Payload/App.app.
export_archive() {
  local log="$folder/$2.log"
  if ! xcodebuild -exportArchive -archivePath "$1" -exportOptionsPlist "$options" -exportPath "$folder/$2" \
    -allowProvisioningUpdates -authenticationKeyPath "$KEY_FILE" -authenticationKeyID "$KEY_ID" \
    -authenticationKeyIssuerID "$ISSUER_ID" 2>&1 | tee "$log"; then
    if grep -qi "cloud signing permission error" "$log"; then
      echo "::error::The App Store Connect API key may not create the distribution certificate: its role must be Admin."
    fi
    return 1
  fi
  plutil -convert json -o - "$folder/$2/DistributionSummary.plist" | jq -c '.[][] |
    {name, certificate: .certificate.type, profile: .profile.name}, (.embeddedBinaries[]? | {name, certificate: .certificate.type})' || true
  unzip -q "$folder/$2"/*.ipa -d "$folder/$2/ipa"
}

# verify <app>: prints the findings; the reason of a failure is in $reason.
verify() {
  local log="$folder/verify.log"
  reason=""
  if ! TEAM_ID="$TEAM_ID" bash "$scripts/check-distribution-signature.sh" "$1" 2>&1 | tee "$log"; then
    reason="$(sed -n 's/^FAILED: //p' "$log" | head -n 1)"
    return 1
  fi
  bash "$scripts/check-push-entitlement.sh" "$1" || { reason="no production push entitlement"; return 1; }
}

finish() {
  cp "$1" "$folder/App.ipa"
  printf '%s\n' "${outcomes[@]}"
  exit 0
}

echo "::group::Xcode's own signature (the kind Apple refused: shown, never uploaded)"
export_archive "$archive" plain && { verify "$folder/plain/ipa/Payload/App.app" || true; }
echo "::endgroup::"

echo "::group::Candidate A: the archive carries a requirement that names the team"
cp -R "$archive" "$folder/A.xcarchive"
app="$folder/A.xcarchive/Products/Applications/App.app"
for part in "$app"/Frameworks/*.framework; do
  codesign --force --sign - -r="designated => $team_requirement" "$part"
done
codesign --force --sign - --preserve-metadata=entitlements -r="designated => identifier \"$bundle\" and $team_requirement" "$app"
if ! export_archive "$folder/A.xcarchive" A; then
  outcome "A: failed: the export failed"
elif verify "$folder/A/ipa/Payload/App.app"; then
  outcome "A: verified"
  finish "$folder"/A/*.ipa
else
  outcome "A: failed: $reason"
fi
echo "::endgroup::"

if [[ "${TEMPORARY_CERTIFICATE:-}" != true ]]; then
  outcome "B: not tried: temporary_certificate is not ticked"
elif [[ ! -d "$folder/plain/ipa" ]]; then
  outcome "B: failed: there is no exported app to sign again"
else
  echo "::group::Candidate B: signed again with a certificate of this run"
  # The account's cloud certificate has no key here to sign with. The workflow's last step revokes this one.
  sign_again() {
    local app="$folder/plain/ipa/Payload/App.app" made="$folder/certificate" keychain="$folder/signing.keychain-db" password identity part
    node "$scripts/temporary-certificate.mjs" create "$made" "$bundle" || return 1
    password="$(openssl rand -hex 24)"
    (umask 077 && security create-keychain -p "$password" "$keychain") || return 1
    security unlock-keychain -p "$password" "$keychain" || return 1
    security import "$made/key.pem" -k "$keychain" -T /usr/bin/codesign || return 1
    security import "$made/certificate.cer" -k "$keychain" -T /usr/bin/codesign || return 1
    # Apple's intermediate certificate, in case this runner lacks it.
    if curl -fsS --max-time 30 -o "$made/intermediate.cer" https://www.apple.com/certificateauthority/AppleWWDRCAG3.cer; then
      security import "$made/intermediate.cer" -k "$keychain" || true
    fi
    security set-key-partition-list -S apple-tool:,apple: -s -k "$password" "$keychain" > /dev/null || return 1
    security list-keychains -d user -s "$keychain" login.keychain-db || return 1
    identity="$(openssl x509 -inform DER -in "$made/certificate.cer" -noout -fingerprint -sha1 | sed 's/.*=//; s/://g')" || return 1
    codesign -d --entitlements - --xml "$app" > "$folder/entitlements.plist" 2>/dev/null || return 1
    cp "$made/profile.mobileprovision" "$app/embedded.mobileprovision" || return 1
    for part in "$app"/Frameworks/*.framework; do
      codesign --force --keychain "$keychain" --sign "$identity" -r="designated => $team_requirement" "$part" || return 1
    done
    codesign --force --keychain "$keychain" --sign "$identity" --generate-entitlement-der --entitlements "$folder/entitlements.plist" \
      -r="designated => identifier \"$bundle\" and $team_requirement" "$app" || return 1
    (cd "$folder/plain/ipa" && zip -qry "$folder/B.ipa" .) || return 1
  }
  if ! sign_again; then
    outcome "B: failed: the app could not be signed again"
  elif verify "$folder/plain/ipa/Payload/App.app"; then
    outcome "B: verified"
    finish "$folder/B.ipa"
  else
    outcome "B: failed: $reason"
  fi
  echo "::endgroup::"
fi

printf '%s\n' "${outcomes[@]}"
echo "::error::No signature passed the checks; nothing is uploaded."
exit 1
