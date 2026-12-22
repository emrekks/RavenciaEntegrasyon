#!/usr/bin/env bash
# The signing of the iOS app (mobile/scripts/, .github/workflows/ios.yml) without a Mac: no name reaches the public log, which package
# is uploaded and when nothing is, and what is left in the Apple account. Apple's tools and its API are stubs; every name is made up.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
scripts="$repository_root/mobile/scripts"
echo "iOS signing"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
composed=$'J\xc3\xb6rg \xc3\x87elikbilek'
decomposed=$'Jo\xcc\x88rg C\xcc\xa7elikbilek'

assert_no_name() {
  local part found=""
  for part in zelda quux "o'brien" örg elikbilek $'\xc3\xb6' $'\xcc\x88' $'\xc3\x87' $'\xcc\xa7'; do
    if [[ "${1,,}" == *"$part"* ]]; then found="$part"; fi
  done
  if [[ -n "$found" ]]; then fail "$2 (shows '$found')"; elif [[ -z "${3:-}" ]]; then pass "$2"; fi
}

# --- apple-log.mjs: every form a name is known to take, in each mode.
lines="$work/lines"
while IFS= read -r form; do
  for name in "Zelda Quux" "ZELDA QUUX" "Zelda O'Brien" "Zelda (Quux) Quux" "$composed" "$decomposed"; do
    printf '%s\n' "${form//@/$name}" >> "$lines"
  done
done <<'FORMS'
Authority=Apple Distribution: @ (AB12CD34EF)
Authority=iPhone Distribution: @ (AB12CD34EF)
Authority=Apple Development: @ (AB12CD34EF)
Authority=Developer ID Application: @ (AB12CD34EF)
Authority=@
Warning: unable to build chain to self-signed root for signer "Apple Distribution: @ (AB12CD34EF)"
Apple Distribution: @ (AB12CD34EF): ambiguous (matches "Apple Distribution: @ (AB12CD34EF)" in a.keychain)
error: exportArchive Team "@" does not have permission to create "iOS App Store" provisioning profiles.
error: exportArchive Team @ (AB12CD34EF) has no devices
error: exportArchive Team '@' has no devices
error: No signing certificate "iPhone Distribution: @" found
error: No account for @ was found
error: broken "@
Error Domain=IDEDistributionErrorDomain Code=1 UserInfo={NSLocalizedDescription=No Account for Team “@”.}
error: designated => anchor apple generic and certificate leaf[subject.CN] = "Apple Distribution: @ (AB12CD34EF)" and x
error: designated => certificate leaf[subject.O] = "@" and x
error: designated => certificate leaf[subject.CN] = Zelda and x
FORMS
safe() { node "$scripts/apple-log.mjs" "$1" <<< "$2"; }
for mode in signature errors all; do
  while IFS= read -r line; do
    assert_no_name "$line" "$mode: a made-up name survives" quiet
  done < <(node "$scripts/apple-log.mjs" "$mode" < "$lines")
  pass "$mode: $(wc -l < "$lines" | tr -d ' ') lines with names checked"
done
assert_eq "$(wc -l < "$lines")" "$(node "$scripts/apple-log.mjs" all < "$lines" | wc -l)" "all prints every line, masked"
assert_not_contains "$(safe all 'designated => certificate leaf[subject.CN] = 0x4a6f72672051757578 and x')" 4a6f "a hexadecimal name is hidden"
assert_eq "Authority=Apple Distribution: (name hidden)" "$(safe signature 'Authority=Apple Distribution: Zelda Quux (AB12CD34EF)')" "the kind of certificate stays"
assert_eq "Authority=Apple Root CA" "$(safe signature 'Authority=Apple Root CA')" "Apple's own authority stays"
assert_eq "Signature=adhoc" "$(safe signature 'Signature=adhoc')" "an ad hoc signature stays visible"
assert_eq 'error: exportArchive No profiles for "com.ravencia.panel" were found' "$(safe errors "error: exportArchive No profiles for 'com.ravencia.panel' were found")" "an error still says what is wrong"
assert_eq "error: exportArchive Cloud signing permission error" "$(safe errors 'error: exportArchive Cloud signing permission error')" "the permission error stays readable"
assert_contains "$(safe errors 'error: exportArchive Team "Zelda Quux" does not have permission to create "iOS App Store" provisioning profiles.')" 'does not have permission to create "iOS App Store" provisioning profiles' "the team error keeps its reason"
assert_eq "" "$(safe errors 'note: something about Zelda')" "a line that is no error is not printed"

# --- sign-for-app-store.sh, with Apple's tools as stubs.
bin="$work/bin"
mkdir -p "$bin"
stub() { cat > "$bin/$1"; chmod +x "$bin/$1"; }
stub plutil <<'STUB'
#!/usr/bin/env bash
exit 0
STUB
stub xcodebuild <<'STUB'
#!/usr/bin/env bash
if [[ -n "${STUB_EXPORT_FAILS:-}" ]]; then echo 'error: exportArchive Team "Zelda Quux" does not have permission to create "iOS App Store" provisioning profiles.'; exit 70; fi
while (($#)); do if [[ "$1" == -exportPath ]]; then out="$2"; fi; shift; done
mkdir -p "$out"; echo plain > "$out/App.ipa"; echo 'signing as Apple Distribution: Zelda Quux (AB12CD34EF)'; echo '** EXPORT SUCCEEDED **'
STUB
stub unzip <<'STUB'
#!/usr/bin/env bash
mkdir -p "$4/Payload/App.app"
[[ -n "${STUB_NO_FRAMEWORK:-}" ]] || mkdir -p "$4/Payload/App.app/Frameworks/Lib.framework"
STUB
stub zip <<'STUB'
#!/usr/bin/env bash
echo again > "$2"
STUB
stub openssl <<'STUB'
#!/usr/bin/env bash
if [[ "$1" == rand ]]; then [[ -z "${STUB_RAND_FAILS:-}" ]] || exit 1; printf '%048d\n' 7; else echo "sha1 Fingerprint=$(printf 'AB:%.0s' {1..19})AB"; fi
STUB
stub security <<'STUB'
#!/usr/bin/env bash
echo "security $*" >> "$STUB_CALLS"
case "$1" in
  list-keychains) [[ " $* " == *" -s "* ]] || printf '    "/Users/runner/login.keychain-db"\n    "/Users/runner/other one.keychain-db"\n' ;;
  create-keychain) : > "${!#}" ;;
  delete-keychain) rm -f "$2" ;;
esac
STUB
stub codesign <<'STUB'
#!/usr/bin/env bash
echo "codesign $*" >> "$STUB_CALLS"
if [[ "$1" == --force ]]; then
  echo 'Warning: unable to build chain to self-signed root for signer "Apple Distribution: Zelda Quux (AB12CD34EF)"' >&2
  [[ -z "${STUB_CODESIGN_FAILS:-}" ]] || exit 1
  touch "$STUB_SIGNED"
fi
STUB
# The script with its neighbours replaced: the checks answer as told, the certificate is not asked of Apple.
mkdir -p "$work/scripts"
cp "$scripts/sign-for-app-store.sh" "$scripts/apple-log.mjs" "$scripts/delete-signing-keys.sh" "$work/scripts/"
cat > "$work/scripts/check-distribution-signature.sh" <<'STUB'
if [[ -n "${STUB_PLAIN_PASSES:-}" || ( -e "$STUB_SIGNED" && -z "${STUB_AGAIN_FAILS:-}" ) ]]; then exit 0; fi
[[ -n "${STUB_CHECK_DIES:-}" ]] || echo "FAILED: App.app: the name differs."
exit 1
STUB
# shellcheck disable=SC2016
echo 'if [[ -n "${STUB_NO_ENTITLEMENT:-}" ]]; then echo "FAILED: No entitlement."; exit 1; fi' > "$work/scripts/check-entitlements.sh"
cat > "$work/scripts/temporary-certificate.mjs" <<'STUB'
import { appendFileSync, mkdirSync, writeFileSync } from 'node:fs'
const [action, folder] = process.argv.slice(2)
appendFileSync(process.env.STUB_CALLS, `certificate ${action}\n`)
if (action === 'capability') { console.log(process.env.STUB_NO_CAPABILITY ? 'off' : 'on'); process.exit(process.env.STUB_NO_ANSWER ? 1 : 0) }
if (action === 'issuer') process.exit(process.env.STUB_NO_ISSUER ? 1 : 0)
mkdirSync(folder, { recursive: true })
for (const name of ['key.pem', 'certificate.cer', 'profile.mobileprovision']) writeFileSync(`${folder}/${name}`, name)
STUB

# sign <case> [VAR=value…]: sets $output, $code, $calls and $package.
sign() {
  local folder="$work/$1"
  shift
  mkdir -p "$folder/archive"
  code=0
  output="$(env PATH="$bin:$PATH" STUB_CALLS="$folder/calls" STUB_SIGNED="$folder/resigned" KEY_ID=k ISSUER_ID=i TEAM_ID=AB12CD34EF KEY_FILE=f "$@" \
    bash "$work/scripts/sign-for-app-store.sh" "$folder/archive" "$folder/signed" 2>&1)" || code=$?
  calls="$(cat "$folder/calls" 2>/dev/null || true)"
  package="$(cat "$folder/signed/App.ipa" 2>/dev/null || echo none)"
  assert_no_name "$output" "no name in the log: ${folder##*/}"
}
errors() { grep -c '^::error::' <<< "$output" || true; }

sign plain STUB_PLAIN_PASSES=1 TEMPORARY_CERTIFICATE=true
assert_eq "0 plain" "$code $package" "Xcode's export is taken when it passes"
assert_not_contains "$calls" "certificate create" "and no certificate is made, even when allowed"
sign unticked TEMPORARY_CERTIFICATE=false
assert_eq "1 none 1" "$code $package $(errors)" "without the box: red, no package, one error"
assert_contains "$output" "temporary_certificate ticked" "the error names the box"
assert_not_contains "$calls" "certificate create" "without the box no certificate is made"
sign again TEMPORARY_CERTIFICATE=true
assert_eq "0 again" "$code $package" "with the box the app is signed again"
assert_contains "$calls" 'login.keychain-db /Users/runner/other one.keychain-db' "the search list keeps what it had"
deleted="$(PATH="$bin:$PATH" STUB_CALLS="$work/again/deleted" bash "$work/scripts/delete-signing-keys.sh" "$work/again/signed" "$work/again/private")"
assert_eq "The keys are deleted." "$deleted" "the keys are deleted"
assert_contains "$(cat "$work/again/deleted")" "delete-keychain $work/again/signed/signing.keychain-db" "the keychain is deleted by security"
assert_contains "$(cat "$work/again/deleted")" "list-keychains -d user -s /Users/runner/login.keychain-db /Users/runner/other one.keychain-db" "the search list is put back"
assert_no_dir "$work/again/signed/certificate" "the key files are gone"
sign without-framework TEMPORARY_CERTIFICATE=true STUB_NO_FRAMEWORK=1
assert_eq "0 again" "$code $package" "an app without a framework is signed too"
for failure in STUB_NO_ISSUER STUB_RAND_FAILS STUB_CODESIGN_FAILS STUB_AGAIN_FAILS STUB_EXPORT_FAILS; do
  sign "$failure" TEMPORARY_CERTIFICATE=true "$failure=1"
  assert_eq "1 none 1" "$code $package $(errors)" "$failure: red, no package, one error"
done
assert_contains "$output" "does not have permission to create" "a failed export says why"
sign STUB_CHECK_DIES STUB_CHECK_DIES=1
assert_contains "$output" "(The check itself stopped.)" "a check that dies without a finding still gives a reason"
sign STUB_NO_ENTITLEMENT TEMPORARY_CERTIFICATE=true STUB_NO_ENTITLEMENT=1
assert_eq "1 none 1" "$code $package $(errors)" "an app without the entitlements is not uploaded"
assert_contains "$output" "did not pass the checks (No entitlement.)" "and the error says so"
for failure in STUB_NO_ANSWER STUB_NO_CAPABILITY; do
  sign "$failure" STUB_PLAIN_PASSES=1 TEMPORARY_CERTIFICATE=true "$failure=1"
  assert_eq "1 none 1" "$code $package $(errors)" "$failure: red, no package, one error"
  assert_eq "certificate capability" "$calls" "$failure: nothing is signed or made at Apple"
done
assert_contains "$output" "Associated Domains is off for com.ravencia.panel" "the error names the capability"
mkdir -p "$work/extension/archive/Products/Applications/App.app/PlugIns/Share.appex"
sign extension STUB_PLAIN_PASSES=1
assert_eq "1 none" "$code $package" "an app extension stops the job"
assert_contains "$output" "extensions are not signed by this script yet" "and the error says so"

# --- check-distribution-signature.sh itself, on real certificates; codesign, security and plutil answer from files.
authority="$work/authority"
mkdir -p "$authority"
# issue <name of the issuer> <file> <subject>: a certificate of that issuer; an issuer is made on first use.
issue() {
  (
    cd "$authority"
    export MSYS_NO_PATHCONV=1
    if [[ ! -e "$1.pem" ]]; then
      openssl req -x509 -newkey rsa:2048 -nodes -keyout "$1.key" -out "$1.pem" -days 30 -subj "/CN=Issuer $1" 2> /dev/null
    fi
    openssl req -new -newkey rsa:2048 -nodes -keyout "$2.key" -out "$2.csr" -subj "$3" 2> /dev/null
    openssl x509 -req -in "$2.csr" -CA "$1.pem" -CAkey "$1.key" -CAcreateserial -days 30 -outform DER -out "$2.cer" 2> /dev/null
  )
}
issue first signer "/CN=Apple Distribution: Zelda Quux (AB12CD34EF)/OU=AB12CD34EF"
issue second stranger "/CN=Apple Distribution: Zelda Quux (AB12CD34EF)/OU=AB12CD34EF"
export STUB_TEXTS="$work/texts"
mkdir -p "$STUB_TEXTS" "$work/checked/App.app/Frameworks/Lib.framework" "$work/tools"
touch "$work/checked/App.app/embedded.mobileprovision"
cat > "$work/tools/codesign" <<'STUB'
#!/usr/bin/env bash
case "$*" in
  "-dvvv "*) cat "$STUB_TEXTS/signature" >&2 ;;
  "-d -r- "*) cat "$STUB_TEXTS/requirement" ;;
  "-d --extract-certificates "*) cp "$STUB_TEXTS/signer.cer" codesign0 ;;
  "--verify "*) if [[ -e "$STUB_TEXTS/invalid" ]]; then cat "$STUB_TEXTS/invalid" >&2; exit 1; fi ;;
  *) echo "unexpected: codesign $*" >&2; exit 64 ;;
esac
STUB
cat > "$work/tools/security" <<'STUB'
#!/usr/bin/env bash
[[ "$1 $2 $3 $5" == "cms -D -i -o" ]] || exit 64
cp "$STUB_TEXTS/profile" "$6"
STUB
# The profile as "key=value" lines.
cat > "$work/tools/plutil" <<'STUB'
#!/usr/bin/env bash
[[ "$1 $3 $4 $5" == "-extract raw -o -" ]] || exit 64
while IFS= read -r line; do if [[ "$line" == "$2="* ]]; then printf '%s\n' "${line#*=}"; exit 0; fi; done < "$6"
exit 1
STUB
chmod +x "$work/tools/"*
# good: an app App Store Connect takes.
good() {
  rm -f "$STUB_TEXTS/invalid"
  cp "$authority/signer.cer" "$STUB_TEXTS/signer.cer"
  printf '%s\n' 'Authority=Apple Distribution: Zelda Quux (AB12CD34EF)' 'Authority=Apple Root CA' 'TeamIdentifier=AB12CD34EF' > "$STUB_TEXTS/signature"
  echo 'designated => anchor apple generic and certificate leaf[subject.CN] = "Apple Distribution: Zelda Quux (AB12CD34EF)"' > "$STUB_TEXTS/requirement"
  printf '%s\n' 'Name=Zelda Quux App Store' Entitlements.get-task-allow=false Entitlements.aps-environment=production \
    Entitlements.application-identifier=AB12CD34EF.com.ravencia.panel "DeveloperCertificates.0=$(base64 < "$authority/stranger.cer" | tr -d '\r\n')" \
    "DeveloperCertificates.1=$(base64 < "$authority/signer.cer" | tr -d '\r\n')" > "$STUB_TEXTS/profile"
}
# check <what it is> [expected finding]: without a finding the app has to pass.
check() {
  code=0
  output="$(PATH="$work/tools:$PATH" TEAM_ID=AB12CD34EF bash "$scripts/check-distribution-signature.sh" "$work/checked/App.app" 2>&1)" || code=$?
  if (($# == 1)); then assert_eq "0 0" "$code $(grep -c '^FAILED' <<< "$output" || true)" "$1 passes"; else
    assert_eq 1 "$code" "$1 is refused"
    assert_contains "$output" "FAILED: $2" "$1: the finding names it"
  fi
  assert_no_name "$output" "$1: no name in the log"
}
# change <file> <from> <to>
change() { sed -i "s/$2/$3/" "$STUB_TEXTS/$1"; }
good; check "a good signature"
assert_contains "$output" "Name in the requirement: ASCII only; same bytes: true" "the requirement was compared with the certificate"
good; sed -i '/^DeveloperCertificates.1=/d' "$STUB_TEXTS/profile"; check "a profile without the signer" "The profile does not hold the certificate that signed the app."
good; change requirement Quux Quuz; check "a requirement with another name" "App.app: the name in the requirement is not"
good; change signature 'Apple Distribution' 'Apple Development'; check "a development certificate" "App.app is not signed with an Apple Distribution certificate."
good; change signature '=AB12CD34EF' '=ZZ12CD34EF'; check "another team" "App.app is not signed by the team."
good; echo "App.app: signer Apple Distribution: Zelda Quux (AB12CD34EF) is not trusted" > "$STUB_TEXTS/invalid"; check "a signature codesign refuses" "App.app: codesign --verify says"
good; echo ProvisionedDevices=1 >> "$STUB_TEXTS/profile"; check "a profile with devices" "The profile is not an App Store profile."
good; change profile com.ravencia.panel com.ravencia.other; check "a profile of another app" "The profile is not for com.ravencia.panel."
good; change profile aps-environment=production aps-environment=development; check "a profile for development push" "The profile does not allow production push"

# --- check-entitlements.sh, with what codesign and security print about an app.
entitled="$work/entitled/App.app"
mkdir -p "$entitled" "$work/entitled/bin"
# shellcheck disable=SC2016
printf '#!/usr/bin/env bash\ncat "$STUB_TEXTS/signature"\n' > "$work/entitled/bin/codesign"
# shellcheck disable=SC2016
printf '#!/usr/bin/env bash\ncat "$STUB_TEXTS/profile"\n' > "$work/entitled/bin/security"
chmod +x "$work/entitled/bin/"*
push='<key>aps-environment</key><string>production</string>'
domains='<key>com.apple.developer.associated-domains</key>'
panel="$domains<array><string>webcredentials:panel.ravencia.com</string></array>"
# entitlements <signature> [profile]
entitlements() {
  rm -f "$entitled/embedded.mobileprovision"
  printf '%s' "$1" > "$STUB_TEXTS/signature"
  if (($# > 1)); then touch "$entitled/embedded.mobileprovision"; printf '%s' "$2" > "$STUB_TEXTS/profile"; fi
  code=0
  output="$(PATH="$work/entitled/bin:$PATH" bash "$scripts/check-entitlements.sh" "$entitled" 2>&1)" || code=$?
}
entitlements "$push$panel"
assert_eq 0 "$code" "an archive with both entitlements passes"
entitlements "$push"$'\n\t'"$panel" "$domains"$'\n\t<string>*</string>'
assert_eq 0 "$code" "an exported app whose profile allows them passes"
entitlements "$push$panel" "$push"
assert_eq "1 FAILED: The provisioning profile does not allow Associated Domains." "$code $output" "a profile without the capability is refused"
entitlements "$push"
assert_eq "1 FAILED: The app's signature does not name webcredentials:panel.ravencia.com." "$code $output" "a signature without the domain is refused"
entitlements "${push/production/development}$panel"
assert_eq "1 FAILED: The app's signature has no production push entitlement." "$code $output" "a development push entitlement is refused"
assert_contains "$(tr -d '[:space:]' < "$repository_root/mobile/ios/App/App/App.entitlements")" "$panel" "the app asks for the panel's saved passwords"

# --- temporary-certificate.mjs against a stub of App Store Connect: the answers are "METHOD path-start status body" lines, each used
# once; the last one of a kind stays.
cat > "$work/fetch.mjs" <<'STUB'
import { appendFileSync, readFileSync } from 'node:fs'
const answers = readFileSync(process.env.STUB_ANSWERS, 'utf8').split('\n').filter(Boolean).map(line => /^(\S+) (\S+) (\d+) ?(.*)$/.exec(line).slice(1))
globalThis.setTimeout = run => { queueMicrotask(run); return 0 }
globalThis.fetch = async (url, { method = 'GET' }) => {
  const path = url.replace(/^.*\/v1\//, '')
  appendFileSync(process.env.STUB_ANSWERS + '.calls', `${method} ${path}\n`)
  const fits = answers.filter(([verb, start]) => verb === method && path.startsWith(start))
  if (fits.length === 0) throw new Error(`no answer for ${method} ${path}`)
  if (fits.length > 1) answers.splice(answers.indexOf(fits[0]), 1)
  return new Response(process.env.STUB_FILE ? readFileSync(process.env.STUB_FILE) : fits[0][3] || null, { status: Number(fits[0][2]) })
}
STUB
node -e "process.stdout.write(require('node:crypto').generateKeyPairSync('ec', { namedCurve: 'P-256' }).privateKey.export({ type: 'pkcs8', format: 'pem' }))" > "$work/api.p8"
# account <capability|create|issuer|revoke> <folder>, with the answers on stdin.
account() {
  local folder="$work/$2" stub="$work/fetch.mjs"
  cat > "$folder.answers"
  if command -v cygpath > /dev/null; then stub="/$(cygpath -m "$stub")"; fi
  code=0
  output="$(STUB_ANSWERS="$folder.answers" KEY_ID=k ISSUER_ID=i KEY_FILE="$work/api.p8" GITHUB_RUN_ID=5 GITHUB_RUN_ATTEMPT=2 \
    node --import "file://$stub" "$scripts/temporary-certificate.mjs" "$1" "$folder" com.ravencia.panel 2>&1)" || code=$?
  calls="$(cat "$folder.answers.calls" 2>/dev/null || true)"
}
certificate() { printf '{"id":"%s","attributes":{"certificateType":"DISTRIBUTION","certificateContent":"QQ=="}}' "$1"; }
account create full <<< "GET certificates 200 {\"data\":[$(certificate C1),$(certificate C2),$(certificate C3)]}"
assert_eq 1 "$code" "at the limit nothing is made"
assert_contains "$output" "C1, C2, C3" "the limit message lists the certificates"
assert_not_contains "$calls" POST "at the limit Apple is asked for nothing"
account create made <<ANSWERS
GET certificates 200 {"data":[$(certificate C1)]}
POST certificates 201 {"data":$(certificate C9)}
GET bundleIds 200 {"data":[{"id":"B1","attributes":{"identifier":"com.ravencia.panel"}}]}
POST profiles 201 {"data":{"id":"P9","attributes":{"name":"Ravencia iOS 5-2","profileContent":"QQ=="}}}
ANSWERS
assert_eq 0 "$code" "a certificate and a profile are made"
assert_contains "$output" "::warning::Distribution certificates already in the account, perhaps left by an earlier run: C1." "a leftover certificate is shown"
for answer in 'on ASSOCIATED_DOMAINS' 'off PUSH_NOTIFICATIONS'; do
  account capability "asked-${answer%% *}" <<ANSWERS
GET bundleIds/B1/bundleIdCapabilities 200 {"data":[{"id":"X","attributes":{"capabilityType":"${answer#* }"}}]}
GET bundleIds? 200 {"data":[{"id":"B1","attributes":{"identifier":"com.ravencia.panel"}}]}
ANSWERS
  assert_eq "0 ${answer%% *}" "$code $output" "Associated Domains is ${answer%% *} with ${answer#* }"
done
cp -R "$work/made" "$work/stuck"
account revoke made <<ANSWERS
DELETE certificates/C9 500
DELETE certificates/C9 404
DELETE profiles/P9 204
ANSWERS
assert_eq 0 "$code" "a certificate that is gone at the second try counts as revoked"
assert_contains "$output" "Certificate C9: revoked." "the revoke is reported"
assert_contains "$output" "Profile: deleted." "the profile is deleted"
account revoke stuck <<'ANSWERS'
DELETE certificates/C9 500 {"errors":[{"code":"X","detail":"Team \"Zelda Quux\" is busy"}]}
DELETE profiles/P9 500
ANSWERS
assert_eq 1 "$code" "a failed revoke is red"
assert_contains "$output" "revoke the Distribution certificate created at" "and says what to revoke by hand"
assert_contains "$output" 'Profiles > delete "Ravencia iOS 5-2"' "and which profile to delete"
assert_no_name "$output" "Apple's answer is shown without names"
# issuer <folder> <certificates on the runner> <what Apple sends>
issuer() {
  mkdir -p "$work/$1"
  cp "$authority/signer.cer" "$work/$1/certificate.cer"
  cat "$2" > "$work/$1/present.pem"
  openssl x509 -in "$3" -outform DER -out "$work/$1.der"
  STUB_FILE="$work/$1.der" account issuer "$1" <<< "GET https://www.apple.com/certificateauthority/ 200"
}
issuer present "$authority/first.pem" "$authority/second.pem"
assert_eq "0 " "$code $calls" "the intermediate certificate on the runner is taken, Apple is not asked"
issuer sent "$authority/second.pem" "$authority/first.pem"
assert_eq 0 "$code" "one that did not issue the certificate is passed over for Apple's"
assert_eq "$(openssl x509 -in "$authority/first.pem" -noout -fingerprint)" "$(openssl x509 -inform DER -in "$work/sent/intermediate.cer" -noout -fingerprint)" "and it is the issuer that is kept"
issuer wrong "$authority/second.pem" "$authority/second.pem"
assert_eq 1 "$code" "an intermediate certificate that did not issue it is refused"
assert_contains "$output" "did not issue the certificate of this run" "and the error says so"
assert_no_dir "$work/wrong/intermediate.cer" "and nothing is kept"
account revoke nothing <<< ""
assert_eq "0 No certificate was made." "$code $output" "a run without a certificate has nothing to revoke"

finish "iOS signing"
