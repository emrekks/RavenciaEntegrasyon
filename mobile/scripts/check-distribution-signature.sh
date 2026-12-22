#!/usr/bin/env bash
# Stops unless App Store Connect can accept the app's signature (.github/workflows/ios.yml, macOS only):
#   TEAM_ID=<team> bash scripts/check-distribution-signature.sh <path of App.app>
# The log is public: what codesign says is printed through apple-log.mjs only.
set -Eeuo pipefail

app="$1"
bundle="com.ravencia.panel"
scripts="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failed=0
fail() { echo "FAILED: $1"; failed=1; }
safe() { node "$scripts/apple-log.mjs" "$1"; }

parts=("$app")
for part in "$app"/Frameworks/*.framework "$app"/Frameworks/*.dylib; do
  if [[ -e "$part" ]]; then parts+=("$part"); fi
done

for part in "${parts[@]}"; do
  name="$(basename "$part")"
  echo "== $name"
  codesign -dvvv "$part" > "$work/signature" 2>&1 || true
  safe signature < "$work/signature"
  grep -q '^Authority=Apple Distribution: ' "$work/signature" || fail "$name is not signed with an Apple Distribution certificate."
  if grep -q '^Signature=adhoc' "$work/signature"; then fail "$name is signed ad hoc."; fi
  grep -qxF "TeamIdentifier=$TEAM_ID" "$work/signature" || fail "$name is not signed by the team."

  if codesign --verify --strict "$part" > "$work/verify" 2>&1; then
    echo "codesign --verify --strict: valid."
  else
    fail "$name: codesign --verify says: $(sed 's/^.*: //' "$work/verify" | safe all | tr '\n' ';')"
  fi
  # App Store Connect also holds the signature against the requirement written in it, byte by byte (error 90035); the codesign of
  # macOS does not mind a name that is written composed in one and decomposed in the other.
  codesign -d -r- "$part" > "$work/requirement" 2>/dev/null || true
  safe all < "$work/requirement"
  rm -f "$work"/codesign*
  (cd "$work" && codesign -d --extract-certificates "$part" 2>/dev/null) || true
  if [[ "$part" == "$app" && -f "$work/codesign0" ]]; then cp "$work/codesign0" "$work/leaf"; fi
  node - "$work/requirement" "$work/codesign0" <<'JS' 2>/dev/null || fail "$name: the name in the requirement is not, byte by byte, the one on the certificate, or could not be read."
const { X509Certificate } = require('node:crypto')
const { readFileSync } = require('node:fs')
const requirement = readFileSync(process.argv[2], 'utf8')
if (!requirement.includes('designated => ')) process.exit(1)
const held = /^CN=(.*)$/m.exec(new X509Certificate(readFileSync(process.argv[3])).subject)?.[1]
if (!held) process.exit(1)
const form = text => (/^[\x00-\x7f]*$/.test(text) ? 'ASCII only' : text === text.normalize('NFC') ? 'composed (NFC)' : 'decomposed (NFD)')
console.log(`Name on the certificate: ${form(held)}.`)
// Hexadecimal when it is not ASCII, bare when it is one word.
const written = /subject\.CN\]\s*=\s*(?:"((?:[^"\\]|\\.)*)"|0x([0-9a-fA-F]+)|([A-Za-z0-9.]+))/.exec(requirement)
if (written) {
  const name = written[2] ? Buffer.from(written[2], 'hex').toString('utf8') : (written[1] ?? written[3])
  console.log(`Name in the requirement: ${form(name)}; same bytes: ${name === held}; same letters: ${name.normalize('NFC') === held.normalize('NFC')}.`)
  if (name !== held) process.exit(1)
} else if (requirement.includes('subject.CN')) {
  process.exit(1)
}
JS
done

codesign --verify --deep --strict "$app" > /dev/null 2>&1 || fail "The app does not pass codesign --verify --deep --strict."

echo "== Provisioning profile"
security cms -D -i "$app/embedded.mobileprovision" -o "$work/profile.plist" 2>/dev/null || fail "The app has no readable provisioning profile."
value() { plutil -extract "$1" raw -o - "$work/profile.plist" 2>/dev/null || true; }
echo "Name: $(value Name | safe all)"
for key in ExpirationDate Entitlements.get-task-allow Entitlements.aps-environment; do
  echo "$key: $(value "$key")"
done
devices="$(value ProvisionedDevices)$(value ProvisionsAllDevices)"
[[ "$(value Entitlements.application-identifier)" == "$TEAM_ID.$bundle" ]] || fail "The profile is not for $bundle."
# Only an App Store profile names no devices and is not for the whole of a company.
[[ -z "$devices" && "$(value Entitlements.get-task-allow)" == false ]] || fail "The profile is not an App Store profile."
[[ "$(value Entitlements.aps-environment)" == production ]] || fail "The profile does not allow production push notifications."

signer=""
if [[ -f "$work/leaf" ]]; then signer="$(base64 < "$work/leaf" | tr -d '\r\n')"; fi
index=0
allowed=no
while [[ -n "$signer" ]]; do
  certificate="$(value "DeveloperCertificates.$index" | tr -d '\r\n')"
  [[ -n "$certificate" ]] || break
  if [[ "$certificate" == "$signer" ]]; then allowed=yes; break; fi
  index=$((index + 1))
done
echo "The profile holds the certificate that signed the app: $allowed"
[[ "$allowed" == yes ]] || fail "The profile does not hold the certificate that signed the app."

exit "$failed"
