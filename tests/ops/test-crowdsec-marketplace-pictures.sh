#!/usr/bin/env bash
# deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml: the marketplaces' fetches of the product pictures (no
# cookie) are dropped from the HTTP scenarios on exactly the picture address, answered 2xx/304, GET/HEAD; every near miss
# stays visible. The regex is RE2 written as POSIX ERE, so grep -E evaluates it as CrowdSec does.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
whitelist="$repository_root/deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml"
echo "crowdsec marketplace pictures whitelist"

# The "http_path matches '<regex>'" literal, with the expr string escape "\\" turned back into "\".
mapfile -t regexes < <(grep -oE "http_path matches '[^']+'" "$whitelist" | sed -E "s/^http_path matches '//; s/'\$//; s/\\\\\\\\/\\\\/g")
assert_eq 1 "${#regexes[@]}" "one path rule"
rule="${regexes[0]}"
assert_eq 1 "$(grep -cF "evt.Meta.http_verb in ['GET', 'HEAD']" "$whitelist")" "GET and HEAD only"
assert_eq 1 "$(grep -cF "evt.Meta.http_status matches '^(2[0-9][0-9]|304)\$'" "$whitelist")" "a 2xx or 304 answer only"
assert_not_contains "$(cat "$whitelist")" "http_status == '404'" "no 404 is dropped"
assert_not_contains "$(cat "$whitelist")" "source_ip" "no rule is by IP"
assert_contains "$(cat "$repository_root/deploy/scripts/install-crowdsec.sh")" 'pictures_whitelist=ravencia-marketplace-pictures-whitelist.yaml' "install-crowdsec.sh installs this file"

status_rule="$(grep -oE "http_status matches '[^']+'" "$whitelist" | sed -E "s/^http_status matches '//; s/'\$//")"
for status in 200 206 304; do
  if grep -qE -- "$status_rule" <<<"$status"; then pass "status $status may be dropped"; else fail "status $status not accepted"; fi
done
for status in 301 400 401 403 404 405 429 500; do
  if grep -qE -- "$status_rule" <<<"$status"; then fail "status $status accepted"; else pass "status $status stays visible"; fi
done

id=01a26b8c-1d3f-7833-bce7-0859c96a9ad1
pictures=(
  "/api/v1/public/product-media/$id/content"
  "/api/v1/public/product-media/$id/content.jpg"
  "/api/v1/public/product-media/$id/content.png"
  "/api/v1/public/product-media/$id/content.jpg?redacted"
  "/api/v1/public/product-media/$id/content-1800.jpg"
  "/api/v1/public/product-media/$id/content-1800.jpg?redacted"
)
for path in "${pictures[@]}"; do
  if grep -qE -- "$rule" <<<"$path"; then pass "picture: $path"; else fail "picture not whitelisted: $path"; fi
done
near_misses=(
  "/api/v1/public/product-media/x/content"
  "/api/v1/public/product-media/$id/content.gif"
  "/api/v1/public/product-media/$id/content.jpg.php"
  "/api/v1/public/product-media/$id/content-1800.png"
  "/api/v1/public/product-media/$id/content-1801.jpg"
  "/api/v1/public/product-media/$id/content-1800.jpg.php"
  "/api/v1/public/product-media/$id/content.jpg-1800.jpg"
  "/api/v1/public/product-media/$id/content/../../invoice-documents/t/content"
  "/api/v1/public/product-media/$id/other"
  "/api/v1/public/product-media/${id^^}/content"
  "/api/v1/public/invoice-documents/$id/content"
  "/api/v1/public/manual-invoice-documents/$id/invoice.pdf"
  "/api/v1/files/product-media/$id/content"
  "/api/v1/public/product-media/$id/content%2e%2e"
  "/x/api/v1/public/product-media/$id/content"
)
for path in "${near_misses[@]}"; do
  if grep -qE -- "$rule" <<<"$path"; then fail "near miss whitelisted: $path"; else pass "stays visible: $path"; fi
done

finish "crowdsec marketplace pictures whitelist"
