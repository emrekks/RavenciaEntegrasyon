#!/usr/bin/env bash
# Stops unless App Store Connect can accept the app's signature (.github/workflows/ios.yml, macOS only):
#   TEAM_ID=<team> bash scripts/check-distribution-signature.sh <path of App.app>
# The log is public, so the name on the certificate (the account holder's) never goes into it.
set -Eeuo pipefail

app="$1"
bundle="com.ravencia.panel"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failed=0
fail() { echo "FAILED: $1"; failed=1; }

parts=("$app")
for part in "$app"/Frameworks/*.framework "$app"/Frameworks/*.dylib; do
  if [[ -e "$part" ]]; then parts+=("$part"); fi
done

for part in "${parts[@]}"; do
  name="$(basename "$part")"
  echo "== $name"
  codesign -dvvv "$part" > "$work/signature" 2>&1 || true
  grep -E '^(Authority|TeamIdentifier|Signature|CodeDirectory)[= ]' "$work/signature" |
    sed -E 's/^(Authority=Apple [A-Za-z]+: ).* (\([^()]*\))$/\1(name hidden) \2/' || true
  grep -q '^Authority=Apple Distribution: ' "$work/signature" || fail "$name is not signed with an Apple Distribution certificate."
  if grep -q '^Signature=adhoc' "$work/signature"; then fail "$name is signed ad hoc."; fi
  grep -qxF "TeamIdentifier=$TEAM_ID" "$work/signature" || fail "$name is not signed by the team."

  if codesign --verify --strict "$part" > "$work/verify" 2>&1; then
    echo "codesign --verify --strict: valid."
  else
    fail "$name: codesign --verify says: $(sed 's/^.*: //' "$work/verify" | tr '\n' ';')"
  fi
  # App Store Connect also holds the signature against the requirement written in it, byte by byte (error 90035); the codesign of
  # macOS does not mind a name that is written composed in one and decomposed in the other.
  codesign -d -r- "$part" > "$work/requirement" 2>/dev/null || true
  rm -f "$work"/codesign*
  (cd "$work" && codesign -d --extract-certificates "$part" 2>/dev/null) || true
  node - "$work/requirement" "$work/codesign0" <<'JS' 2>/dev/null || fail "$name: the name in the requirement is not, byte by byte, the one on the certificate, or could not be read."
const { X509Certificate } = require('node:crypto')
const { readFileSync } = require('node:fs')
const requirement = readFileSync(process.argv[2], 'utf8')
const subject = /subject\.CN\] = (?:"((?:[^"\\]|\\.)*)"|0x([0-9a-fA-F]+))/
console.log('Requirement: ' + requirement.trim().replace(subject, 'subject.CN] = (name hidden)'))
const written = subject.exec(requirement)
if (!requirement.includes('designated => ')) process.exit(1)
const held = /^CN=(.*)$/m.exec(new X509Certificate(readFileSync(process.argv[3])).subject)?.[1]
const form = text => (/^[\x00-\x7f]*$/.test(text) ? 'ASCII only' : text === text.normalize('NFC') ? 'composed (NFC)' : 'decomposed (NFD)')
if (!held) process.exit(1)
console.log(`Name on the certificate: ${form(held)}.`)
if (written) {
  const name = written[2] ? Buffer.from(written[2], 'hex').toString('utf8') : written[1]
  console.log(`Name in the requirement: ${form(name)}; same bytes: ${name === held}; same letters: ${name.normalize('NFC') === held.normalize('NFC')}.`)
  if (name !== held) process.exit(1)
} else if (requirement.includes('subject.CN')) {
  process.exit(1)
}
JS
done

codesign --verify --deep --strict "$app" > /dev/null 2>&1 || fail "The app does not pass codesign --verify --deep --strict."

echo "== Provisioning profile"
security cms -D -i "$app/embedded.mobileprovision" -o "$work/profile.plist" || fail "The app has no readable provisioning profile."
value() { plutil -extract "$1" raw -o - "$work/profile.plist" 2>/dev/null || true; }
for key in Name TeamIdentifier.0 ExpirationDate Entitlements.application-identifier Entitlements.get-task-allow Entitlements.aps-environment; do
  echo "$key: $(value "$key")"
done
devices="$(value ProvisionedDevices)$(value ProvisionsAllDevices)"
echo "Names devices or a whole company: $([[ -n "$devices" ]] && echo yes || echo no)"
[[ "$(value Entitlements.application-identifier)" == "$TEAM_ID.$bundle" ]] || fail "The profile is not for $bundle."
# Only an App Store profile names no devices and is not for the whole of a company.
[[ -z "$devices" && "$(value Entitlements.get-task-allow)" == false ]] || fail "The profile is not an App Store profile."

exit "$failed"
