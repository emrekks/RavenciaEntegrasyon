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

assert_contains "$(cat "$repository_root/deploy/scripts/healthwatch.sh")" 'tls_certificate_problem "$site_address"' "healthwatch.sh asks for the certificate verdict"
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
make_certificate soon 3
make_certificate later 90

# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
verdict() { # $1 = certificate file, $2 = site address, $3 = limit days (optional)
  RAVENCIA_TLS_CERT_FILE="$1" tls_certificate_problem "$2" ${3:+"$3"}
}

soon="$(verdict "$work/soon.pem" https://panel.example.test)"
assert_contains "$soon" "TLS certificate of panel.example.test ends in" "a certificate with 3 days left is a problem"
assert_contains "$soon" "limit 14 days" "the default limit is 14 days"
assert_eq "" "$(verdict "$work/later.pem" https://panel.example.test)" "a certificate with 90 days left is fine"
assert_eq "" "$(verdict "$work/soon.pem" https://panel.example.test 2)" "3 days left is fine for a 2-day limit"
assert_contains "$(verdict "$work/later.pem" https://panel.example.test 120)" "limit 120 days" "a larger limit flags a 90-day certificate"
assert_eq "" "$(verdict "$work/soon.pem" http://panel.example.test)" "an address that is not https is not checked"
assert_eq "" "$(verdict "$work/missing.pem" https://panel.example.test)" "an unreadable certificate is not a certificate problem"
printf 'not a certificate\n' > "$work/garbage.pem"
assert_eq "" "$(verdict "$work/garbage.pem" https://panel.example.test)" "an unparsable answer is not a certificate problem"
assert_not_contains "$soon" ";" "the problem text has no semicolon (the alert joins problems with one)"

finish "tls expiry alert"
