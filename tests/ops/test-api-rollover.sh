#!/usr/bin/env bash
# OPS-006 (VERITABANI-DAGITIM-4): the release step of fast-deploy.sh (deploy/scripts/api-rollover.sh). api_rollover starts
# the new api next to the old one and stops the old one only once the new one is healthy; release_up runs the steps of
# each release path. docker and compose are shell functions over a state file (no docker, no chmod needed).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck source=deploy/scripts/api-rollover.sh
source "$repository_root/deploy/scripts/api-rollover.sh"

echo "api rollover"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# State: one "<id> <image> <status> [<health>]" line per api container; calls: every docker and compose call.
fake_containers="$work/containers"
calls="$work/calls"
export API_ROLLOVER_HEALTH_ATTEMPTS=3 API_ROLLOVER_HEALTH_INTERVAL=0 API_ROLLOVER_SETTLE=0
# shellcheck disable=SC2034 # read by api-rollover.sh
sudo_cmd=()
# shellcheck disable=SC2034 # read by api-rollover.sh
compose=(fake_compose)
new_state="running healthy"
new_image="img-new"
compose_fails=""
next_id=2

# shellcheck disable=SC2317,SC2329 # called by api-rollover.sh through the compose array
fake_compose() {
  echo "compose $*" >> "$calls"
  local service="${*: -1}"
  [[ " $compose_fails " != *" $service "* ]] || return 1
  if [[ " $* " == *" --scale api="* ]]; then
    echo "api-$next_id $new_image $new_state" >> "$fake_containers"
    next_id=$((next_id + 1))
    [[ " $compose_fails " != *" scale "* ]]
    return
  fi
  if [[ " $* " == *" --no-deps api " ]]; then echo "api-1 $new_image running healthy" >> "$fake_containers"; fi
  return 0
}

# shellcheck disable=SC2317,SC2329 # called by api-rollover.sh as "docker"
docker() {
  echo "docker $*" >> "$calls"
  local id
  case "$1" in
    ps)
      if [[ " $* " == *" -a "* ]]; then
        awk '$3 == "exited" || $3 == "created" || $3 == "dead" { print $1 }' "$fake_containers"
      else
        awk '$3 == "running" { print $1 }' "$fake_containers"
      fi ;;
    inspect)
      id="${*: -1}"
      grep -q "^$id " "$fake_containers" || return 1
      if [[ "$*" == *Config.Image* ]]; then
        awk -v id="$id" '$1 == id { print $2 }' "$fake_containers"
      else
        awk -v id="$id" '$1 == id { print $3 " " $4 }' "$fake_containers"
      fi ;;
    logs) ;;
    stop)
      for id in "$@"; do
        [[ "$id" == api-* ]] || continue
        awk -v id="$id" '$1 == id { $3 = "exited"; $4 = "" } { print }' "$fake_containers" > "$fake_containers.new"
        mv -- "$fake_containers.new" "$fake_containers"
      done ;;
    rm)
      for id in "$@"; do
        [[ "$id" == api-* ]] || continue
        grep -v "^$id " "$fake_containers" > "$fake_containers.new" || true
        mv -- "$fake_containers.new" "$fake_containers"
      done ;;
    *) echo "unexpected docker call: $*" >&2; return 98 ;;
  esac
}

running() { awk '$3 == "running" { print $1 }' "$fake_containers" | paste -sd' ' -; }
line_of() { grep -n -- "$1" "$calls" | head -n 1 | cut -d: -f1; }

# rollover <state of the new container> [<image of the new container>] [<compose calls that fail>]: one api_rollover
# from a single healthy api-1 serving img-old, expecting img-new.
rollover() {
  new_state="$1" new_image="${2:-img-new}" compose_fails="${3:-}" next_id=2
  echo "api-1 img-old running healthy" > "$fake_containers"
  : > "$calls"
  local status=0
  api_rollover img-new > "$work/output" 2>&1 || status=$?
  echo "$status"
}

status="$(rollover "running healthy")"
assert_eq "0" "$status" "a healthy new api completes the rollover"
assert_eq "api-2" "$(running)" "only the new api is left"
assert_eq "api-2" "$(cut -d' ' -f1 "$fake_containers" | paste -sd' ' -)" "the old api container is removed"
assert_contains "$(cat "$calls")" "compose up -d --no-build --no-deps --no-recreate --scale api=2 api" \
  "the new api starts next to the running one, which is not recreated, and the migrate is not run again"
assert_contains "$(cat "$calls")" "docker stop --time 45 api-1" "the old api gets the 45 s grace"
assert_contains "$(cat "$calls")" "docker rm api-1" "the stopped old api is removed"
if (( $(line_of "docker inspect -f {{.State.Status}}") < $(line_of "docker stop") )); then
  pass "the old api stops only after the new one is healthy"
else
  fail "the old api stops only after the new one is healthy"
fi
assert_not_contains "$(cat "$calls")" "worker" "the rollover never touches the worker"

status="$(rollover "running unhealthy")"
assert_eq "1" "$status" "an unhealthy new api fails the rollover"
assert_eq "api-1" "$(running)" "the old api keeps serving"
assert_not_contains "$(cat "$calls")" "docker stop" "the old api is never stopped"
assert_contains "$(cat "$calls")" "docker rm -f api-2" "the unhealthy new api is removed"
assert_contains "$(cat "$calls")" "docker logs --tail 40 api-2" "its last log lines go to the deploy log"

status="$(rollover "running starting")"
assert_eq "1" "$status" "a new api still starting after the wait fails the rollover"
assert_eq "api-1" "$(running)" "the old api keeps serving after the wait"
assert_eq "3" "$(grep -c "docker inspect -f {{.State.Status}}" "$calls")" "the health is asked API_ROLLOVER_HEALTH_ATTEMPTS times"

status="$(rollover "exited")"
assert_eq "1" "$status" "a new api that exited fails the rollover at once"
assert_eq "0" "$(grep -c "docker inspect -f {{.State.Status}}" "$calls" || true)" "an exited api is not waited for"
assert_contains "$(cat "$calls")" "docker rm -f api-2" "the exited new api is removed"
assert_eq "api-1" "$(cut -d' ' -f1 "$fake_containers" | paste -sd' ' -)" "only the old api is left"
assert_not_contains "$(cat "$calls")" "docker stop" "the old api is not stopped for a copy that exited"

status="$(rollover "running healthy" img-new scale)"
assert_eq "1" "$status" "a failed compose scale-up fails the rollover"
assert_eq "api-1" "$(running)" "a half-created api is removed and the old one serves"

status="$(rollover "running healthy" img-stale)"
assert_eq "1" "$status" "a new api that runs another image fails the rollover"
assert_eq "api-1" "$(running)" "the old api keeps serving when the new one runs another image"
assert_not_contains "$(cat "$calls")" "docker stop" "the old api is not stopped for a copy of another image"
assert_not_contains "$(cat "$calls")" "{{.State.Status}}" "a copy of another image is not waited for"

# A stopped api container left behind (by a rollover that could not remove it, or by hand) would count in Compose's
# scale and be started again instead of a new one: it is removed first and the scale counts the running copies only.
new_state="running healthy" new_image=img-new compose_fails="" next_id=10
printf '%s\n' "api-1 img-old running healthy" "api-9 img-older exited" > "$fake_containers"
: > "$calls"
status=0
api_rollover img-new > "$work/output" 2>&1 || status=$?
assert_eq "0" "$status" "a stopped leftover api does not stop the rollover"
assert_contains "$(cat "$calls")" "docker rm -f api-9" "the stopped leftover api is removed first"
if (( $(line_of "docker rm -f api-9") < $(line_of "--scale") )); then pass "it is removed before the scale-up"; else fail "it is removed before the scale-up"; fi
assert_contains "$(cat "$calls")" "--scale api=2 api" "the scale counts the running api only"
assert_eq "api-10" "$(running)" "only the new api runs"

# Two copies already running (a rollover cut off half-way): one more starts, and both old ones stop.
new_state="running healthy" new_image=img-new compose_fails="" next_id=3
printf '%s\n' "api-1 img-old running healthy" "api-2 img-old running healthy" > "$fake_containers"
: > "$calls"
status=0
api_rollover img-new > "$work/output" 2>&1 || status=$?
assert_eq "0" "$status" "a rollover from two running copies completes"
assert_contains "$(cat "$calls")" "--scale api=3 api" "the third copy starts next to both"
assert_contains "$(cat "$calls")" "docker stop --time 45 api-1 api-2" "both old copies stop"
assert_eq "api-3" "$(running)" "only the new api runs"

: > "$fake_containers"
: > "$calls"
status=0
api_rollover img-new > "$work/output" 2>&1 || status=$?
assert_eq "0" "$status" "with no api running the rollover starts one"
assert_contains "$(cat "$calls")" "compose up -d --no-build --no-deps api" "the ordinary start is used"
assert_not_contains "$(cat "$calls")" "--scale" "no scale-up without a running api"

# The stop grace is the api's own stop_grace_period in compose.yaml.
grace="$(awk '/^  api:$/ { inside = 1; next } inside && /^  [a-z]/ { exit } inside && /stop_grace_period:/ { print $2; exit }' \
  "$repository_root/deploy/compose/compose.yaml")"
assert_eq "45s" "$grace" "compose.yaml gives the api 45 s to stop, the rollover's default"

echo "release paths"

# release <path> [<compose calls that fail>]: release_up from a single healthy api-1.
release() {
  new_state="running healthy" new_image=img-new compose_fails="${2:-}" next_id=2
  echo "api-1 img-old running healthy" > "$fake_containers"
  : > "$calls"
  local status=0
  release_up "$1" img-new > "$work/output" 2>&1 || status=$?
  echo "$status"
}
compose_calls() { grep '^compose ' "$calls" | sed 's/^compose //'; }

status="$(release rollover)"
assert_eq "0" "$status" "the rollover release completes"
assert_eq $'up -d --no-build --no-deps --no-recreate --scale api=2 api\nup -d --no-build --no-deps worker\nup -d --no-build --no-deps caddy' \
  "$(compose_calls)" "api by rollover, then worker, then caddy, each in a call of its own without dependencies"
if (( $(line_of "docker stop") < $(line_of "compose up -d --no-build --no-deps worker") )); then
  pass "the old api is gone before the worker is replaced"
else
  fail "the old api is gone before the worker is replaced"
fi
assert_not_contains "$(compose_calls)" "migrate" "the finished migrate is not run again"
assert_not_contains "$(compose_calls)" "worker caddy" "worker and caddy are never replaced in one call (caddy would wait for the old worker)"
assert_not_contains "$(compose_calls)" "scale worker" "the worker is never scaled"
assert_eq "1" "$(compose_calls | grep -c worker)" "one worker call: Compose replaces the single worker, old one first"

status="$(release rollover scale)"
assert_eq "1" "$status" "a failed rollover fails the release"
assert_not_contains "$(compose_calls)" "worker" "a failed rollover leaves the worker untouched"
assert_not_contains "$(compose_calls)" "caddy" "a failed rollover leaves caddy untouched"
assert_eq "api-1" "$(running)" "a failed rollover leaves the old release serving"

status="$(release rollover worker)"
assert_eq "1" "$status" "a failed worker step fails the release"
assert_not_contains "$(compose_calls)" "caddy" "caddy is not replaced after a failed worker step"

status="$(release web-only)"
assert_eq "0" "$status" "the web-only release completes"
assert_eq "up -d --no-build --no-deps caddy" "$(compose_calls)" "a web-only release replaces caddy alone"
assert_not_contains "$(cat "$calls")" "docker stop" "a web-only release does not touch the api"

status="$(release stop-start)"
assert_eq "0" "$status" "the stop-start release completes"
assert_eq "up -d --no-build api worker caddy" "$(compose_calls)" "MARKETPLACEHUB_API_ROLLOVER=false is the one-call release before OPS-006"
assert_not_contains "$(cat "$calls")" "--scale" "the stop-start release starts no second api"

status="$(release elsewhere)"
assert_eq "2" "$status" "an unknown release path is refused"
assert_eq "" "$(compose_calls)" "an unknown release path changes nothing"

deploy_text="$(cat "$repository_root/deploy/scripts/fast-deploy.sh")"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'source "$script_dir/api-rollover.sh"' "fast-deploy.sh loads the release step"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'release_up "$release_path" "$app_image" || release_status=$?' "fast-deploy.sh releases through release_up"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'read_env_or MARKETPLACEHUB_API_ROLLOVER true' "the rollover is on unless production.env turns it off"
assert_not_contains "$deploy_text" "release_services=" "fast-deploy.sh keeps no release list of its own"

finish "api rollover"
