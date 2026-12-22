#!/usr/bin/env bash
# The built edge image answers /.well-known/apple-app-site-association as Apple needs it (Validate's image-edge job; needs Docker):
#   bash tests/ops/edge-app-association.sh <image>
# JSON with the Team ID of the environment, no redirect; a 404, never the SPA shell, when there is no usable Team ID.
set -Eeuo pipefail

image="$1"
container=""
trap '[[ -z "$container" ]] || docker rm -f "$container" > /dev/null' EXIT

# ask <team id>: sets $answer to "<status> <content type> <body>".
ask() {
  local address body
  container="$(docker run -d -p 127.0.0.1::8080 -e MARKETPLACEHUB_SITE_ADDRESS=http://:8080 -e MARKETPLACEHUB_APNS_TEAM_ID="$1" "$image")"
  address="http://$(docker port "$container" 8080/tcp | head -n 1)"
  body="$(curl -sS --retry 20 --retry-delay 1 --retry-all-errors -w '\n%{http_code} %{content_type}' "$address/.well-known/apple-app-site-association")" || {
    docker logs "$container" >&2
    exit 1
  }
  answer="$(tail -n 1 <<< "$body") $(sed '$d' <<< "$body")"
  docker rm -f "$container" > /dev/null
  container=""
}
expect() {
  if [[ "$answer" != "$1" ]]; then echo "FAILED: $2: expected '$1', got '$answer'" >&2; exit 1; fi
  echo "ok: $2"
}

ask AB12CD34EF
expect '200 application/json {"webcredentials":{"apps":["AB12CD34EF.com.ravencia.panel"]}}' "the app is named with its Team ID"
ask ""
expect "404  " "without a Team ID there is no file"
ask 'not-a-team"'
expect "404  " "an unusable Team ID is not written"
