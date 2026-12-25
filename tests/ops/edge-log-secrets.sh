#!/usr/bin/env bash
# The built edge image keeps the request secrets (host token, CSRF token, idempotency keys, query string) out of every log line, the error log of a 502 included (Validate's
# image-edge job; needs Docker):
#   bash tests/ops/edge-log-secrets.sh <image>
# The image runs with its own Caddyfile against an API that refuses connections; only the 45 s wait for it is cut to 1 s.
set -Eeuo pipefail

image="$1"
sentinel="edge-log-sentinel-$$"
container=""
trap '[[ -z "$container" ]] || docker rm -f "$container" > /dev/null' EXIT

check() {
  if ! "${@:2}"; then echo "FAILED: $1" >&2; exit 1; fi
  echo "ok: $1"
}
lacks() { ! grep -qF -- "$1" <<< "$2"; }

container="$(docker run -d -p 127.0.0.1::8090 --add-host api:127.0.0.1 -e MARKETPLACEHUB_SITE_ADDRESS=http://:8090 --entrypoint sh "$image" \
  -c 'sed "s/lb_try_duration 45s/lb_try_duration 1s/" /etc/caddy/Caddyfile > /tmp/Caddyfile && exec caddy run --config /tmp/Caddyfile --adapter caddyfile')"
address="http://$(docker port "$container" 8090/tcp | head -n 1)"
curl -sS -o /dev/null --retry 20 --retry-delay 1 --retry-all-errors "$address/robots.txt" || { docker logs "$container" >&2; exit 1; }
for path in /internal/alert-settings /api/v1/auth/me; do
  status="$(curl -sS -o /dev/null -w '%{http_code}' -H "X-Ravencia-Host-Token: $sentinel" -H "X-Csrf-Token: $sentinel" -H "Idempotency-Key: $sentinel" \
    -H "X-Idempotency-Key: $sentinel" -H "X-Edge-Log-Check: kept" "$address$path?q=$sentinel")"
  check "$path answers 502 while the API is down" test "$status" = 502
done
docker stop "$container" > /dev/null
logs="$(docker logs "$container" 2>&1)"
errors="$(grep -F '"logger":"http.log.error' <<< "$logs" || true)"
access="$(grep -F '"logger":"http.log.access' <<< "$logs" | grep -F '"status":502' || true)"

# Without these lines the last check would prove nothing.
check "both requests are in the error log, with their other headers" test "$(grep -cF '"X-Edge-Log-Check":["kept"]' <<< "$errors")" = 2
check "both requests are in the access log, with their other headers" test "$(grep -cF '"X-Edge-Log-Check":["kept"]' <<< "$access")" = 2
check "no log line has a request secret" lacks "$sentinel" "$logs"
