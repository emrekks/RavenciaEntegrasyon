#!/usr/bin/env bash
# The built edge image sends the owner's release notes (/owner/release-notes.json) only after the API let the session through, whatever way
# the address is written, and serves the ones for everyone without asking (Validate's image-edge job; needs Docker):
#   bash tests/ops/edge-owner-notes.sh <image>
# The image runs with its own Caddyfile; a second site beside it stands for the API: 204 for the owner's cookie, 403 for any other session,
# 401 without one. EDGE_CADDY=<caddy binary> EDGE_ROOT=<folder served as /srv> runs the checkout's Caddyfile without Docker instead.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
container=""
server=""
work="$(mktemp -d)"
trap '[[ -z "$container" ]] || docker rm -f "$container" > /dev/null; [[ -z "$server" ]] || kill "$server" 2> /dev/null; rm -rf -- "$work"' EXIT

check() {
  if ! "${@:2}"; then echo "FAILED: $1" >&2; exit 1; fi
  echo "ok: $1"
}

read -r -d '' api <<'CADDY' || true
http://:8080 {
  @owner {
    path /api/v1/release-notes/owner
    header Cookie *owner-session*
  }
  @other {
    path /api/v1/release-notes/owner
    header Cookie *
  }
  handle @owner {
    respond 204
  }
  handle @other {
    respond "refused" 403
  }
  handle {
    respond "no session" 401
  }
}
CADDY

if [[ -n "${EDGE_CADDY:-}" ]]; then
  sed -e "s#root \* /srv#root * $EDGE_ROOT#" -e 's/api:8080/127.0.0.1:8080/' "$tests_dir/../../deploy/caddy/${EDGE_FILE:-Caddyfile.production}" > "$work/Caddyfile"
  printf '%s\n' "$api" >> "$work/Caddyfile"
  MARKETPLACEHUB_SITE_ADDRESS=http://:8090 "$EDGE_CADDY" run --config "$work/Caddyfile" --adapter caddyfile > "$work/log" 2>&1 &
  server=$!
  address=http://127.0.0.1:8090
else
  container="$(docker run -d -p 127.0.0.1::8090 --add-host api:127.0.0.1 -e MARKETPLACEHUB_SITE_ADDRESS=http://:8090 -e "FAKE_API=$api" --entrypoint sh "$1" \
    -c '{ cat /etc/caddy/Caddyfile; printf "%s\n" "$FAKE_API"; } > /tmp/Caddyfile && exec caddy run --config /tmp/Caddyfile --adapter caddyfile')"
  address="http://$(docker port "$container" 8090/tcp | head -n 1)"
fi
curl -sS -o /dev/null --retry 20 --retry-delay 1 --retry-all-errors "$address/robots.txt" || { cat "$work/log" 2> /dev/null >&2 || docker logs "$container" >&2; exit 1; }

# status_of <path> [cookie]: the answer's status, its body in $work/body.
status_of() { curl -sS --path-as-is -o "$work/body" -D "$work/head" -w '%{http_code}' ${2:+-H "Cookie: $2"} "$address$1"; }
is_list() { [[ "$(head -c 1 "$work/body")" == '[' ]]; }
not_a_list() { ! is_list; }

check "without a session the owner's notes are refused" test "$(status_of /owner/release-notes.json)" = 401
check "another workspace's session is refused" test "$(status_of /owner/release-notes.json 'session=other')" = 403
check "the refusal carries no note" test "$(cat "$work/body")" = refused
check "the owner's session gets them" test "$(status_of /owner/release-notes.json 'session=owner-session')" = 200
check "as the list" is_list
check "never kept by a cache" grep -qi '^cache-control: no-store' "$work/head"
check "a file that is not there is a 404, not the panel's page" test "$(status_of /owner/none.json 'session=owner-session')" = 404
for path in /Owner/release-notes.json //owner/release-notes.json /./owner/release-notes.json /assets/../owner/release-notes.json /%6fwner/release-notes.json /owner%2frelease-notes.json \
  /owner//release-notes.json '/owner/release-notes.json?x=1' /platforms/%2e%2e/owner/release-notes.json /release-notes.json/../owner/release-notes.json /owner/release-notes.json/; do
  status_of "$path" > "$work/status"
  check "$path without a session shows no note ($(cat "$work/status"))" not_a_list
done
check "the notes for everyone need no session" test "$(status_of /release-notes.json)" = 200
check "and are a list" is_list
check "the old address of every note holds none" test "$(status_of /release-notes-all.json; is_list && echo list)" = 200
