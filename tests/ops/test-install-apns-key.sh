#!/usr/bin/env bash
# deploy/scripts/install-apns-key.sh and the way its values reach api and worker (compose.production.yaml, lib.sh), on a throwaway
# directory with keys made here. sudo runs the command, chown is recorded; flock is the real one, or a stub where there is none (Git Bash).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# The $ in production.env is text.
# shellcheck disable=SC2016
kept_line='KEEP=a=b $c'
echo "install APNs key"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
secrets="$work/repo/deploy/secrets"
mkdir -p "$work/bin" "$secrets"
cat > "$work/bin/sudo" <<'STUB'
#!/usr/bin/env bash
[[ -z "${STUB_SUDO_REFUSES:-}" ]] || { echo "sudo: a password is required" >&2; exit 1; }
[[ "${1:-}" != -n ]] || shift
exec "$@"
STUB
cat > "$work/bin/chown" <<'STUB'
#!/usr/bin/env bash
echo "$*" >> "$STUB_CHOWN_LOG"
STUB
chmod +x "$work/bin/sudo" "$work/bin/chown"
export STUB_CHOWN_LOG="$work/chown.log"
export RAVENCIA_DEPLOY_LOCK="$work/.lock"
if ! command -v flock >/dev/null; then
  cat > "$work/bin/flock" <<'STUB'
#!/usr/bin/env bash
[[ ! -e "$RAVENCIA_DEPLOY_LOCK.held" ]]
STUB
  chmod +x "$work/bin/flock"
fi
# A deploy holds the lock (descriptor 8 of this shell), then releases it.
hold_lock() { exec 8>"$RAVENCIA_DEPLOY_LOCK"; PATH="$work/bin:$PATH" flock -n 8; : > "$RAVENCIA_DEPLOY_LOCK.held"; }
release_lock() { exec 8>&-; rm -f -- "$RAVENCIA_DEPLOY_LOCK.held"; }
: > "$STUB_CHOWN_LOG"
run() { PATH="$work/bin:$PATH" RAVENCIA_REPOSITORY_ROOT="$work/repo" bash "$repository_root/deploy/scripts/install-apns-key.sh" "$@" 2>&1; }
state() { (cd "$secrets" && sha256sum -- *); }
setting() { sed -n "s/^MARKETPLACEHUB_APNS_$1=//p" "$secrets/production.env"; }
# From the public half alone.
public_fingerprint() { openssl pkey -in "$work/$1" -pubout | openssl pkey -pubin -outform DER | sha256sum | cut -d' ' -f1; }
new_key() { openssl genpkey -algorithm EC -pkeyopt "ec_paramgen_curve:$2" 2>/dev/null | tr -d '\r' > "$work/$1"; }

new_key first.p8 P-256
new_key second.p8 P-256
new_key p384.p8 P-384
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$work/rsa.p8" 2>/dev/null
openssl pkey -in "$work/first.p8" -pubout -out "$work/public.p8"
openssl ec -in "$work/first.p8" -out "$work/sec1.p8" 2>/dev/null
echo "not a key" > "$work/text.p8"
printf '%s\n%s' MARKETPLACEHUB_SITE_ADDRESS=https://panel.example "$kept_line" > "$secrets/production.env"
chmod 0600 "$secrets/production.env"

# Nothing unusable is stored, and the reason names no value.
before="$(state)"
for bad in p384.p8 rsa.p8 public.p8 sec1.p8 text.p8 missing.p8; do
  status=0; output="$(run "$work/$bad" ABCDE12345 TEAM567890)" || status=$?
  assert_eq "1" "$status" "$bad is refused"
  assert_not_contains "$output" "BEGIN" "the refusal of $bad shows nothing of the file"
done
for ids in "abcde12345 TEAM567890" "ABCDE1234 TEAM567890" "ABCDE12345 TEAM56789-" "ABCDE12345 TEAM5678901"; do
  status=0
  # shellcheck disable=SC2086
  run "$work//first.p8" $ids >/dev/null || status=$?
  assert_eq "1" "$status" "ids '$ids' are refused"
done
for arguments in "" "$work/first.p8" "--unknown A B" "--remove now"; do
  status=0
  # shellcheck disable=SC2086
  run $arguments >/dev/null || status=$?
  assert_eq "2" "$status" "arguments '${arguments##*/}' are a usage error"
done
status=0; output="$(STUB_SUDO_REFUSES=1 run "$work/first.p8" ABCDE12345 TEAM567890)" || status=$?
assert_eq "1" "$status" "a user without passwordless sudo is refused"
assert_contains "$output" "cannot use sudo without a password" "the refusal names sudo, not production.env"
hold_lock
for arguments in "$work//first.p8 ABCDE12345 TEAM567890" --remove; do
  status=0
  # shellcheck disable=SC2086
  output="$(run $arguments)" || status=$?
  assert_eq "1" "$status" "refused while a deploy holds the lock"
  assert_eq "A deploy is running; try again when it has finished. Nothing was changed." "$output" "one line says why"
done
release_lock
assert_eq "$before" "$(state)" "a refused run changes nothing"

# Installed, repeated, replaced.
assert_eq "installed ABCDE12345"$'\nescrow is off' "$(run "$work/first.p8" ABCDE12345 TEAM567890)" "prints only the Key ID, and that no escrow is kept here"
assert_eq "$(cat "$work/first.p8")" "$(cat "$secrets/apns_key.txt")" "the key file holds the key"
assert_contains "$(cat "$STUB_CHOWN_LOG")" "root:1654 $secrets/apns_key.txt.new" "the key file is root's, readable by the app's group"
assert_eq "$(printf '%s\n' MARKETPLACEHUB_SITE_ADDRESS=https://panel.example "$kept_line" MARKETPLACEHUB_APNS_KEY_ID=ABCDE12345 MARKETPLACEHUB_APNS_TEAM_ID=TEAM567890 \
  "MARKETPLACEHUB_APNS_KEY_FINGERPRINT=$(public_fingerprint first.p8)")" \
  "$(cat "$secrets/production.env")" "production.env keeps its lines and gets the two ids and the public key's fingerprint"
if [[ "$(uname -s)" == Linux ]]; then
  assert_eq "640 600" "$(stat -c %a "$secrets/apns_key.txt" "$secrets/production.env" | paste -sd' ')" "the modes are owner-only (and the app's group for the key)"
fi
: > "$STUB_CHOWN_LOG"
assert_eq "installed ABCDE12345"$'\nescrow is off' "$(run "$work/first.p8" ABCDE12345 TEAM567890)" "a second run says the same"
assert_eq "" "$(cat "$STUB_CHOWN_LOG")" "a second run with the same values writes nothing"
first_fingerprint="$(setting KEY_FINGERPRINT)"
assert_eq "installed ABCDE12345"$'\nescrow is off' "$(run "$work/second.p8" ABCDE12345 TEAM567890)" "another key under the same Key ID"
assert_eq "$(cat "$work/second.p8")" "$(cat "$secrets/apns_key.txt")" "it replaced the key"
assert_eq "$(public_fingerprint second.p8)" "$(setting KEY_FINGERPRINT)" "it has its own fingerprint, so Compose sees a change"
assert_eq "64" "${#first_fingerprint}" "a fingerprint is a SHA-256"
if [[ "$first_fingerprint" != "$(setting KEY_FINGERPRINT)" ]]; then pass "two keys, two fingerprints"; else fail "two keys, two fingerprints"; fi
run "$work/first.p8" ABCDE12345 TEAM567890 >/dev/null
assert_eq "$first_fingerprint" "$(setting KEY_FINGERPRINT)" "the first key again has the first fingerprint"
assert_eq "installed FGHIJ12345"$'\nescrow is off' "$(sed 's/$/\r/' "$work/second.p8" | run - FGHIJ12345 TEAM567890)" "the key is taken from stdin, Windows line ends too"
assert_eq "$(cat "$work/second.p8")" "$(cat "$secrets/apns_key.txt")" "the new key replaced the old one"
assert_eq "1" "$(grep -c '^MARKETPLACEHUB_APNS_KEY_ID=' "$secrets/production.env")" "one Key ID line after a replacement"
assert_eq "1" "$(grep -c '^MARKETPLACEHUB_APNS_KEY_FINGERPRINT=' "$secrets/production.env")" "one fingerprint line after a replacement"
assert_not_contains "$(bash -c 'export SHELLOPTS; set -x; "$@"' _ env "PATH=$work/bin:$PATH" "RAVENCIA_REPOSITORY_ROOT=$work/repo" bash "$repository_root/deploy/scripts/install-apns-key.sh" "$work/first.p8" ABCDE12345 TEAM567890 2>&1)" \
  "$(sed -n 2p "$work/first.p8")" "a traced shell shows no key"

# Removed, twice; the placeholder keeps Compose's file there.
assert_eq "removed ABCDE12345"$'\nescrow is off' "$(run --remove)" "--remove names the Key ID"
assert_eq "removed"$'\nescrow is off' "$(run --remove)" "a second --remove finds nothing"
assert_eq "not-configured" "$(cat "$secrets/apns_key.txt")" "the key file holds the placeholder"
assert_not_contains "$(cat "$secrets/production.env")" "APNS" "the ids and the fingerprint are gone"
assert_contains "$(cat "$secrets/production.env")" "$kept_line" "the other lines stay"

# The secrets escrow, switched on: both ways end with a fresh one, made by the real secrets-escrow.sh with a stand-in for age.
cat > "$work/bin/fake-age" <<'STUB'
#!/usr/bin/env bash
[[ -z "${STUB_AGE_FAILS:-}" ]] || { echo "age: no worker" >&2; exit 1; }
printf 'age-encryption.org/v1\n'
cat
STUB
cat > "$work/bin/chgrp" <<'STUB'
#!/usr/bin/env bash
STUB
cat > "$work/bin/install" <<'STUB'
#!/usr/bin/env bash
# Without owner, group and mode: no group 1654 here.
arguments=()
while (($#)); do case "$1" in -o|-g|-m) shift 2 ;; *) arguments+=("$1"); shift ;; esac; done
PATH="${PATH#*:}" exec install "${arguments[@]}"
STUB
chmod +x "$work/bin/fake-age" "$work/bin/chgrp" "$work/bin/install"
mkdir -p "$work/backup"
RAVENCIA_EXTRA_RECIPIENT="age1$(printf 'q%.0s' {1..58})"
export RAVENCIA_EXTRA_RECIPIENT RAVENCIA_EXTRA_BACKUP_ROOT="$work/backup" RAVENCIA_EXTRA_ENCRYPT="$work/bin/fake-age"
for name in credential_key.txt dp_certificate.pfx dp_certificate_password.txt; do echo "secret $name" > "$secrets/$name"; done
: > "$secrets/secrets_escrow.enabled"
escrow_check() { PATH="$work/bin:$PATH" RAVENCIA_ESCROW_SECRETS_DIR="$secrets" bash "$repository_root/deploy/backup/secrets-escrow.sh" --check >/dev/null 2>&1 && echo fresh || echo "stale"; }
escrowed() { tail -c +23 "$work/backup/offsite-extra/escrow/ravencia-secrets.tar.age" | tar -xOf - "$1" 2>/dev/null; }
assert_eq "installed ABCDE12345"$'\nescrow refreshed' "$(run "$work/first.p8" ABCDE12345 TEAM567890)" "an install refreshes the escrow"
assert_eq fresh "$(escrow_check)" "the escrow is fresh after an install"
assert_eq "$(cat "$work/first.p8")" "$(escrowed apns_key.txt)" "it holds the installed key"
assert_contains "$(escrowed production.env)" "MARKETPLACEHUB_APNS_KEY_ID=ABCDE12345" "and the changed production.env"
assert_eq "installed ABCDE12345"$'\nescrow is fresh' "$(run "$work/first.p8" ABCDE12345 TEAM567890)" "nothing changed, nothing refreshed"
status=0; output="$(STUB_AGE_FAILS=1 run "$work/second.p8" ABCDE12345 TEAM567890)" || status=$?
assert_eq "3" "$status" "a failed refresh is a failure"
assert_contains "$output" "installed ABCDE12345" "the key is installed all the same"
assert_contains "$output" "The change above is kept, but the secrets escrow was not refreshed" "and the message says both"
assert_not_contains "$output" "$(sed -n 2p "$work/second.p8")" "the message shows no key"
assert_eq "$(cat "$work/second.p8")" "$(cat "$secrets/apns_key.txt")" "the new key stays"
assert_eq "$(public_fingerprint second.p8)" "$(setting KEY_FINGERPRINT)" "its settings stay"
assert_eq "stale" "$(escrow_check)" "the escrow is known to be old"
assert_eq "installed ABCDE12345"$'\nescrow refreshed' "$(run "$work/second.p8" ABCDE12345 TEAM567890)" "the same command again refreshes it"
assert_eq "$(cat "$work/second.p8")" "$(escrowed apns_key.txt)" "with the key that replaced the first under one Key ID"
status=0; STUB_AGE_FAILS=1 run --remove >/dev/null || status=$?
assert_eq "3" "$status" "a removal whose refresh fails says so"
assert_eq "not-configured" "$(cat "$secrets/apns_key.txt")" "and stays removed"
assert_eq "removed"$'\nescrow refreshed' "$(run --remove)" "a removal refreshes the escrow"
assert_eq fresh "$(escrow_check)" "the escrow is fresh after a removal"
assert_eq "" "$(escrowed apns_key.txt || true)" "it holds no key and no placeholder"
rm -f -- "$secrets/secrets_escrow.enabled"

# A deploy on a server without a key makes the placeholder and leaves an installed key alone.
rm -f -- "$secrets/apns_key.txt"
ensure() {
  # shellcheck disable=SC2016
  PATH="$work/bin:$PATH" bash -c 'repository_root="$2"; source "$1"; ensure_apns_key_file' _ "$repository_root/deploy/scripts/lib.sh" "$work/repo"
}
ensure
assert_eq "not-configured" "$(cat "$secrets/apns_key.txt")" "a deploy makes the placeholder"
run "$work/first.p8" ABCDE12345 TEAM567890 >/dev/null
ensure
assert_eq "$(cat "$work/first.p8")" "$(cat "$secrets/apns_key.txt")" "a deploy leaves the installed key"

# What Compose hands over: the ids and the path of the secret file, the key itself in no environment value.
production="$(cat "$repository_root/deploy/compose/compose.production.yaml")"
# shellcheck disable=SC2016
assert_contains "$production" 'Push__Apns__KeyId: "${MARKETPLACEHUB_APNS_KEY_ID:-}"' "the Key ID is optional"
# shellcheck disable=SC2016
assert_contains "$production" 'Push__Apns__TeamId: "${MARKETPLACEHUB_APNS_TEAM_ID:-}"' "the Team ID is optional"
# shellcheck disable=SC2016
assert_contains "$production" 'Push__Apns__KeyFingerprint: "${MARKETPLACEHUB_APNS_KEY_FINGERPRINT:-}"' "a changed key changes the settings of api and worker"
assert_contains "$production" "Push__Apns__PrivateKeyPath: /run/secrets/apns_key" "the key is handed over as a file"
assert_contains "$production" "apns_key: { file: ../secrets/apns_key.txt }" "the secret is the file the script writes"
assert_eq "2" "$(grep -c '^    secrets: \[.*, apns_key\]$' "$repository_root/deploy/compose/compose.production.yaml")" "api and worker mount it, migrate does not"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Push/ApnsKey.cs")" 'NotInstalled = "not-configured"' "the app knows the placeholder"

finish "install-apns-key"
