#!/usr/bin/env bash
# Audit OPS-017: the health watch (deploy/scripts/healthwatch.sh) reports an edge TLS certificate that ends within
# RAVENCIA_CERT_ALERT_DAYS (default 14), through lib.sh tls_certificate_problem. The certificates here are real ones made
# with openssl and read through the RAVENCIA_TLS_CERT_FILE test hook, so the verdict comes from openssl itself.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "tls expiry alert"

# shellcheck disable=SC2016 # literal text of healthwatch.sh
assert_contains "$(cat "$repository_root/deploy/scripts/healthwatch.sh")" 'tls_certificate_problem "$site_address"' "healthwatch.sh asks for the certificate verdict"
# shellcheck disable=SC2016 # literal text of healthwatch.sh
assert_contains "$(cat "$repository_root/deploy/scripts/healthwatch.sh")" 'problems+=("$tls_problem")' "a certificate problem joins the alert's problem list"

if ! command -v openssl >/dev/null 2>&1; then
  echo "  skip openssl is not installed here; the verdict cases run where it is (CI)"
  finish "tls expiry alert"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
make_certificate() { # $1 = name, $2 = days valid (relative paths: a Windows openssl does not read MSYS paths)
  (cd "$work" && MSYS2_ARG_CONV_EXCL="*" openssl req -x509 -newkey rsa:2048 -nodes -subj "/CN=panel.example.test" -days "$2" \
    -keyout "$1.key" -out "$1.pem" >/dev/null 2>&1)
}
make_certificate d90 90
make_certificate d40 40

# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
site=https://panel.example.test
now="$(date -u +%s)"
verdict() { # $1 = certificate file, $2 = days after now at which the check runs, $3 = limit days (optional), $4 = site
  RAVENCIA_TLS_NOW="$((now + $2 * 86400))" RAVENCIA_TLS_CERT_FILE="$1" tls_certificate_problem "${4:-$site}" ${3:+"$3"}
}

# A 90-day certificate: Caddy renews at 30 days left; the alarm comes at 14 (the default limit is below a quarter, 22).
soon="$(verdict "$work/d90.pem" 80)"
assert_contains "$soon" "TLS certificate of panel.example.test ends in" "a 90-day certificate with 10 days left is a problem"
assert_contains "$soon" "limit 14 days" "the default limit is 14 days"
assert_eq "" "$(verdict "$work/d90.pem" 70)" "a 90-day certificate with 20 days left is fine"
assert_eq "" "$(verdict "$work/d90.pem" 0)" "a fresh certificate is fine"
assert_eq "" "$(verdict "$work/d90.pem" 80 5)" "10 days left is fine for a 5-day limit"
assert_contains "$(verdict "$work/d90.pem" 70 30)" "limit 22 days" "a larger limit is capped at a quarter of the life (22 days)"
# A 40-day certificate (like the 45-day ones): a quarter is 10 days, below the 14-day default.
assert_contains "$(verdict "$work/d40.pem" 32)" "limit 10 days" "a 40-day certificate alarms at a quarter of its life, 10 days"
assert_eq "" "$(verdict "$work/d40.pem" 28)" "a 40-day certificate with 12 days left is fine"
assert_eq "" "$(verdict "$work/d90.pem" 80 14 http://panel.example.test)" "an address that is not https is not checked"
assert_eq "" "$(verdict "$work/missing.pem" 80)" "an unreadable certificate is not a certificate problem"
printf 'not a certificate\n' > "$work/garbage.pem"
assert_eq "" "$(verdict "$work/garbage.pem" 80)" "an unparsable answer is not a certificate problem"
assert_not_contains "$soon" ";" "the problem text has no semicolon (the alert joins problems with one)"

finish "tls expiry alert"
