#!/usr/bin/env bash
# Signs the release archive for App Store Connect (.github/workflows/ios.yml, macOS only):
#   KEY_ID=… ISSUER_ID=… TEAM_ID=… KEY_FILE=<.p8> bash scripts/sign-for-app-store.sh <archive> <folder>
# <folder>/App.ipa, which the upload takes, is there only when its signature passed the checks: Xcode's own export, or with
# TEMPORARY_CERTIFICATE=true that export signed again with a certificate of this run.
# The log is public: what xcodebuild, codesign and security say is printed through apple-log.mjs only.
set -Eeuo pipefail

archive="$1"
folder="$2"
scripts="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
bundle="com.ravencia.panel"
mkdir -p "$folder"
stop() { echo "::error::$1"; exit 1; }
safe() { node "$scripts/apple-log.mjs" "$1"; }

for extension in "$archive"/Products/Applications/App.app/PlugIns/*.appex; do
  if [[ -e "$extension" ]]; then stop "App extensions are not signed by this script yet: $(basename "$extension")."; fi
done

options="$folder/export-options.plist"
plutil -create xml1 "$options"
plutil -insert method -string app-store-connect "$options"
plutil -insert destination -string export "$options"
plutil -insert signingStyle -string automatic "$options"
plutil -insert teamID -string "$TEAM_ID" "$options"
plutil -insert manageAppVersionAndBuildNumber -bool NO "$options"

# verify: prints the findings about the exported app; the first reason against it is in $reason.
app="$folder/export/ipa/Payload/App.app"
verify() {
  local check log="$folder/verify.log"
  reason="the check did not finish"
  for check in check-distribution-signature check-entitlements; do
    if ! bash "$scripts/$check.sh" "$app" 2>&1 | tee "$log"; then
      reason="$(sed -n 's/^FAILED: //p' "$log" | head -n 1)"
      reason="${reason:-The check itself stopped.}"
      return 1
    fi
  done
}
export TEAM_ID

# A profile carries only what the App ID has switched on; asked first, before anything is signed or made at Apple.
capability="$(node "$scripts/temporary-certificate.mjs" capability "$folder" "$bundle")" ||
  stop "Apple did not say whether $bundle has Associated Domains; what it answered is above. Nothing is uploaded."
[[ "$capability" == on ]] ||
  stop "Associated Domains is off for $bundle: tick it at developer.apple.com > Certificates, IDs & Profiles > Identifiers > $bundle, then start a new run. Nothing is uploaded."

echo "== Xcode's export"
log="$folder/export.log"
if ! xcodebuild -exportArchive -archivePath "$archive" -exportOptionsPlist "$options" -exportPath "$folder/export" \
  -allowProvisioningUpdates -authenticationKeyPath "$KEY_FILE" -authenticationKeyID "$KEY_ID" \
  -authenticationKeyIssuerID "$ISSUER_ID" > "$log" 2>&1; then
  safe errors < "$log"
  if grep -qi "cloud signing permission error" "$log"; then
    stop "The App Store Connect API key may not create the distribution certificate: its role must be Admin."
  fi
  stop "Xcode could not export the archive; its error lines are above, without names."
fi
safe errors < "$log"
unzip -q "$folder"/export/*.ipa -d "$folder/export/ipa"
if verify; then
  cp "$folder"/export/*.ipa "$folder/App.ipa"
  echo "Xcode's own signature passed the checks."
  exit 0
fi

if [[ "${TEMPORARY_CERTIFICATE:-}" != true ]]; then
  stop "Apple would refuse Xcode's signature ($reason) Nothing is uploaded: start a new run with temporary_certificate ticked too."
fi

echo "== Signed again with a certificate of this run"
# Xcode's certificate has its key at Apple, so nothing here can sign with it. delete-signing-keys.sh and the revoke step undo what
# follows. The requirement names the team: codesign writes a name with a letter outside ASCII decomposed, the certificate holds it
# composed, and the signature then fails its own requirement (https://developer.apple.com/forums/thread/843700).
requirement="anchor apple generic and certificate leaf[subject.OU] = \"$TEAM_ID\" and certificate 1[field.1.2.840.113635.100.6.2.1] exists"
made="$folder/certificate"
keychain="$folder/signing.keychain-db"
tool="$folder/tool.log"
# quietly <what for> <command…>: shows what the command says only when it fails.
quietly() {
  local purpose="$1"
  shift
  if ! "$@" > "$tool" 2>&1; then
    safe all < "$tool"
    stop "$purpose failed; what the tool said is above, without names."
  fi
}

node "$scripts/temporary-certificate.mjs" create "$made" "$bundle" || stop "There is no certificate of this run; the reason is above."
security find-certificate -a -p -c "Apple Worldwide Developer Relations Certification Authority" > "$made/present.pem" 2>/dev/null || true
node "$scripts/temporary-certificate.mjs" issuer "$made" ||
  stop "Apple's intermediate certificate is neither on this runner nor to be had from Apple; without it the signature has no chain."

password="$(openssl rand -hex 24)" || stop "No password for the keychain."
[[ ${#password} -eq 48 ]] || stop "No password for the keychain."
security list-keychains -d user > "$folder/keychains"
(umask 077 && security create-keychain -p "$password" "$keychain" > /dev/null 2>&1) || stop "The keychain could not be made."
quietly "Opening the keychain" security unlock-keychain -p "$password" "$keychain"
quietly "Importing the key" security import "$made/key.pem" -k "$keychain" -T /usr/bin/codesign
quietly "Importing the certificate" security import "$made/certificate.cer" -k "$keychain" -T /usr/bin/codesign
quietly "Importing Apple's intermediate certificate" security import "$made/intermediate.cer" -k "$keychain"
quietly "Opening the key to codesign" security set-key-partition-list -S apple-tool:,apple: -s -k "$password" "$keychain"
keychains=("$keychain")
while IFS= read -r line; do
  line="$(sed -E 's/^[[:space:]]*"?//; s/"?[[:space:]]*$//' <<< "$line")"
  if [[ -n "$line" ]]; then keychains+=("$line"); fi
done < "$folder/keychains"
quietly "Adding the keychain" security list-keychains -d user -s "${keychains[@]}"

identity="$(openssl x509 -inform DER -in "$made/certificate.cer" -noout -fingerprint -sha1 | sed 's/.*=//; s/://g')"
[[ "$identity" =~ ^[0-9A-F]{40}$ ]] || stop "The certificate of this run could not be read."
entitlements="$folder/entitlements.plist"
codesign -d --entitlements - --xml "$app" > "$entitlements" 2>/dev/null || stop "The entitlements of the export could not be read."
cp "$made/profile.mobileprovision" "$app/embedded.mobileprovision"
chmod 644 "$app/embedded.mobileprovision"
# The parts first: the app's signature covers theirs.
for part in "$app"/Frameworks/*.framework "$app"/Frameworks/*.dylib; do
  if [[ -e "$part" ]]; then
    quietly "Signing $(basename "$part")" codesign --force --keychain "$keychain" --sign "$identity" -r="designated => $requirement" "$part"
  fi
done
quietly "Signing the app" codesign --force --keychain "$keychain" --sign "$identity" --generate-entitlement-der \
  --entitlements "$entitlements" -r="designated => identifier \"$bundle\" and $requirement" "$app"
verify || stop "The new signature did not pass the checks ($reason) Nothing is uploaded."
(cd "$folder/export/ipa" && zip -qry "$folder/App.ipa" .)
echo "The signature with the certificate of this run passed the checks."
