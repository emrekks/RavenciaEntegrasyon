#!/usr/bin/env bash
# deploy/scripts/install-apns-key.sh and the way its three values reach api and worker (compose.production.yaml, lib.sh), on a throwaway
# directory with keys made here. sudo runs the command, chown is recorded.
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
[[ "${1:-}" != -n ]] || shift
exec "$@"
STUB
cat > "$work/bin/chown" <<'STUB'
#!/usr/bin/env bash
echo "$*" >> "$STUB_CHOWN_LOG"
STUB
chmod +x "$work/bin/sudo" "$work/bin/chown"
export STUB_CHOWN_LOG="$work/chown.log"
: > "$STUB_CHOWN_LOG"
run() { PATH="$work/bin:$PATH" RAVENCIA_REPOSITORY_ROOT="$work/repo" bash "$repository_root/deploy/scripts/install-apns-key.sh" "$@" 2>&1; }
state() { (cd "$secrets" && sha256sum -- *); }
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
assert_eq "$before" "$(state)" "a refused run changes nothing"

# Installed, repeated, replaced.
assert_eq "installed ABCDE12345" "$(run "$work/first.p8" ABCDE12345 TEAM567890)" "prints only the Key ID"
assert_eq "$(cat "$work/first.p8")" "$(cat "$secrets/apns_key.txt")" "the key file holds the key"
assert_contains "$(cat "$STUB_CHOWN_LOG")" "root:1654 $secrets/apns_key.txt.new" "the key file is root's, readable by the app's group"
assert_eq "$(printf '%s\n' MARKETPLACEHUB_SITE_ADDRESS=https://panel.example "$kept_line" MARKETPLACEHUB_APNS_KEY_ID=ABCDE12345 MARKETPLACEHUB_APNS_TEAM_ID=TEAM567890)" \
  "$(cat "$secrets/production.env")" "production.env keeps its lines and gets the two ids"
if [[ "$(uname -s)" == Linux ]]; then
  assert_eq "640 600" "$(stat -c %a "$secrets/apns_key.txt" "$secrets/production.env" | paste -sd' ')" "the modes are owner-only (and the app's group for the key)"
fi
: > "$STUB_CHOWN_LOG"
assert_eq "installed ABCDE12345" "$(run "$work/first.p8" ABCDE12345 TEAM567890)" "a second run says the same"
assert_eq "" "$(cat "$STUB_CHOWN_LOG")" "a second run with the same values writes nothing"
assert_eq "installed FGHIJ12345" "$(sed 's/$/\r/' "$work/second.p8" | run - FGHIJ12345 TEAM567890)" "the key is taken from stdin, Windows line ends too"
assert_eq "$(cat "$work/second.p8")" "$(cat "$secrets/apns_key.txt")" "the new key replaced the old one"
assert_eq "1" "$(grep -c '^MARKETPLACEHUB_APNS_KEY_ID=' "$secrets/production.env")" "one Key ID line after a replacement"
assert_not_contains "$(bash -c 'export SHELLOPTS; set -x; "$@"' _ env "PATH=$work/bin:$PATH" "RAVENCIA_REPOSITORY_ROOT=$work/repo" bash "$repository_root/deploy/scripts/install-apns-key.sh" "$work/first.p8" ABCDE12345 TEAM567890 2>&1)" \
  "$(sed -n 2p "$work/first.p8")" "a traced shell shows no key"

# Removed, twice; the placeholder keeps Compose's file there.
assert_eq "removed ABCDE12345" "$(run --remove)" "--remove names the Key ID"
assert_eq "removed" "$(run --remove)" "a second --remove finds nothing"
assert_eq "not-configured" "$(cat "$secrets/apns_key.txt")" "the key file holds the placeholder"
assert_not_contains "$(cat "$secrets/production.env")" "APNS" "the ids are gone"
assert_contains "$(cat "$secrets/production.env")" "$kept_line" "the other lines stay"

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
assert_contains "$production" "Push__Apns__PrivateKeyPath: /run/secrets/apns_key" "the key is handed over as a file"
assert_contains "$production" "apns_key: { file: ../secrets/apns_key.txt }" "the secret is the file the script writes"
assert_eq "2" "$(grep -c '^    secrets: \[.*, apns_key\]$' "$repository_root/deploy/compose/compose.production.yaml")" "api and worker mount it, migrate does not"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Push/ApnsKey.cs")" 'NotInstalled = "not-configured"' "the app knows the placeholder"

finish "install-apns-key"
