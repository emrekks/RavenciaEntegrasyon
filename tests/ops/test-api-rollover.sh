#!/usr/bin/env bash
# OPS-006 (VERITABANI-DAGITIM-4): the release step of fast-deploy.sh (deploy/scripts/api-rollover.sh). api_rollover starts
# the new api next to the old one and stops the old one only once the new one is healthy; release_up runs the steps of
# each release path, with two worker copies as well (MARKETPLACEHUB_WORKER_REPLICAS=2) and up to the verification of
# lib.sh; two deploys at once take turns on the lock of ci-entrypoint.sh. docker and compose are shell functions over a
# state file (no docker, no chmod needed).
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
assert_eq "1" "$(compose_calls | grep -c worker)" "one worker call: Compose replaces every worker copy, old ones first"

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

echo "two workers"

# The release step and then the verification of fast-deploy.sh, over two running worker copies. worker_fleet holds one
# "<id> <image> <health> <looks until healthy>" line per copy. As Compose does, an `up` that names worker replaces every
# copy (none with --no-recreate) and runs as many as --scale worker=<n> says, else compose.yaml's scale (two here).
# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
eval "api_docker() $(declare -f docker | tail -n +2)"
eval "api_compose() $(declare -f fake_compose | tail -n +2)"
worker_fleet="$work/workers"
second_worker="starting 3"

# shellcheck disable=SC2317,SC2329 # called by api-rollover.sh and lib.sh through the compose array
fake_compose() {
  if [[ "$*" == "ps -q worker" ]]; then awk '{ print $1 }' "$worker_fleet"; return; fi
  api_compose "$@" || return
  [[ " $* " == *" up "* && " $* " == *" worker "* && " $* " != *" --no-recreate "* ]] || return 0
  local copies=2
  [[ ! " $* " =~ \ --scale\ worker=([0-9]+)\  ]] || copies="${BASH_REMATCH[1]}"
  echo "worker-new-1 $new_image starting 1" > "$worker_fleet"
  ((copies < 2)) || echo "worker-new-2 $new_image $second_worker" >> "$worker_fleet"
}
# shellcheck disable=SC2317,SC2329 # called by api-rollover.sh and lib.sh as "docker"
docker() {
  local id="${*: -1}"
  if [[ "$1" != inspect || "$id" != worker-* ]]; then api_docker "$@"; return; fi
  echo "docker $*" >> "$calls"
  # Each look at a starting copy brings it one step closer to healthy.
  awk -v id="$id" '$1 == id && $3 == "starting" && --$4 < 0 { $3 = "healthy" } { print }' "$worker_fleet" > "$worker_fleet.new"
  mv -- "$worker_fleet.new" "$worker_fleet"
  awk -v id="$id" '$1 == id { print $3 }' "$worker_fleet"
}
# The parts of verify_stack that ask the site itself, and its waits.
# shellcheck disable=SC2317,SC2329 # called by verify_stack
wait_for_readiness() { return 0; }
# shellcheck disable=SC2317,SC2329 # called by verify_stack
verify_frontend() { echo "frontend checked" >> "$calls"; }
# shellcheck disable=SC2317,SC2329 # called by api-rollover.sh and lib.sh
sleep() { :; }

# two_workers <path> <state of the second new worker>: release_up and verify_stack as fast-deploy.sh chains them.
two_workers() {
  second_worker="$2"
  printf '%s\n' "worker-1 img-old healthy 0" "worker-2 img-old healthy 0" > "$worker_fleet"
  local status
  status="$(release "$1")"
  if [[ "$status" == 0 ]]; then verify_stack panel.example.invalid >> "$work/output" 2>&1 || status=$?; fi
  echo "$status"
}
worker_states() { awk '{ print $1 " " $2 " " $3 }' "$worker_fleet" | paste -sd, -; }

for path in rollover stop-start; do
  status="$(two_workers "$path" "starting 3")"
  assert_eq "0" "$status" "$path: a release over two workers completes"
  assert_eq "worker-new-1 img-new healthy,worker-new-2 img-new healthy" "$(worker_states)" \
    "$path: both workers run the new image and the release waited until the slower one was healthy"
  assert_contains "$(cat "$calls")" "frontend checked" "$path: the site is checked after both workers"

  status="$(two_workers "$path" "unhealthy 0")"
  assert_eq "1" "$status" "$path: a second worker that is not healthy fails the release"
  assert_contains "$(cat "$work/output")" "Worker is not healthy: unhealthy" "$path: and the deploy log says so"
done
status="$(two_workers web-only "unhealthy 0")"
assert_eq "0" "$status" "web-only: the release completes"
assert_eq "worker-1 img-old healthy,worker-2 img-old healthy" "$(worker_states)" "web-only: neither worker is touched"

echo "two deploys at once"

# ci-entrypoint.sh, the deploy key's command, with a fast-deploy.sh that runs until its release file appears. flock is
# the real one; the wrapper only cuts the hour the entrypoint waits to $LOCK_WAIT seconds and notes that it waits.
unset -f docker sleep
export HOME="$work/home" GIT_CONFIG_NOSYSTEM=1
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export DEPLOY_EVENTS="$work/events" DEPLOY_RELEASE="$work/release" LOCK_ASKED="$work/asked"
real_flock="$(command -v flock)"
export real_flock
mkdir -p "$HOME" "$work/bin" "$work/author/deploy/scripts"
cat > "$work/bin/flock" <<'STUB'
#!/usr/bin/env bash
echo asked >> "$LOCK_ASKED"
[[ "$1 $2" == "-w 3600" ]] || { echo "unexpected flock call: $*" >&2; exit 98; }
exec "$real_flock" -w "$LOCK_WAIT" "${@:3}"
STUB
chmod +x "$work/bin/flock"
cat > "$work/author/deploy/scripts/fast-deploy.sh" <<'STUB'
#!/usr/bin/env bash
set -Eeuo pipefail
echo "start $DEPLOY_REVISION" >> "$DEPLOY_EVENTS"
for ((i = 0; i < 600; i++)); do [[ ! -e "$DEPLOY_RELEASE" ]] || break; sleep 0.05; done
echo "end $DEPLOY_REVISION" >> "$DEPLOY_EVENTS"
printf '%s\n' "$DEPLOY_REVISION" > "$HOME/deploy-logs/.last-success"
STUB
author() { git -C "$work/author" "$@"; }
git init --quiet --bare --initial-branch=main "$work/origin.git"
git init --quiet --initial-branch=main "$work/author"
author add --all && author commit --quiet -m a
author push --quiet "$work/origin.git" main
git clone --quiet "$work/origin.git" "$work/checkout"
author commit --quiet --allow-empty -m b
rev_b="$(author rev-parse HEAD)"
author commit --quiet --allow-empty -m c
rev_c="$(author rev-parse HEAD)"
author push --quiet "$work/origin.git" main

ci_deploy() { # $1 = revision, $2 = seconds it waits for the lock
  SSH_ORIGINAL_COMMAND="$1" LOCK_WAIT="$2" PATH="$work/bin:$PATH" RAVENCIA_REPOSITORY_ROOT="$work/checkout" \
    bash "$repository_root/deploy/scripts/ci-entrypoint.sh"
}
# Waits (up to 20 s) until file $1 has $2 lines.
lines_in() { local i; for ((i = 0; i < 400; i++)); do [[ ! -e "$1" ]] || (($(wc -l < "$1") < $2)) || return 0; sleep 0.05; done; return 1; }

ci_deploy "$rev_b" 30 > "$work/first" 2>&1 &
first=$!
lines_in "$DEPLOY_EVENTS" 1 || fail "the first deploy started ($(cat "$work/first"))"

status=0
output="$(ci_deploy "$rev_c" 1 2>&1)" || status=$?
assert_eq "75" "$status" "a deploy that waited its whole time for a running one is refused"
assert_contains "$output" "Another deployment is still running" "and says why"
assert_eq "start $rev_b" "$(cat "$DEPLOY_EVENTS")" "the refused deploy never started"
assert_eq "$rev_b" "$(git -C "$work/checkout" rev-parse HEAD)" "the checkout stays on the revision being deployed"

ci_deploy "$rev_c" 30 > "$work/second" 2>&1 &
second=$!
# The first, the refused and the waiting deploy have asked for the lock; one that ignored it would start within a second.
lines_in "$LOCK_ASKED" 3 || fail "the second deploy asked for the lock ($(cat "$work/second"))"
sleep 1
assert_eq "start $rev_b" "$(cat "$DEPLOY_EVENTS")" "a second deploy waits while the first one runs"
: > "$DEPLOY_RELEASE"
status=0; wait "$first" || status=$?
assert_eq "0" "$status" "the first deploy finishes"
status=0; wait "$second" || status=$?
assert_eq "0" "$status" "the second deploy finishes after it ($(tail -n 1 "$work/second"))"
assert_eq "start $rev_b,end $rev_b,start $rev_c,end $rev_c" "$(paste -sd, "$DEPLOY_EVENTS")" "the deploys ran one after the other"

deploy_text="$(cat "$repository_root/deploy/scripts/fast-deploy.sh")"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'source "$script_dir/api-rollover.sh"' "fast-deploy.sh loads the release step"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'release_up "$release_path" "$app_image" || release_status=$?' "fast-deploy.sh releases through release_up"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'verify_stack "$site_address" || release_status=$?' "and verifies through verify_stack"
# shellcheck disable=SC2016 # the literal lines of fast-deploy.sh
assert_contains "$deploy_text" 'read_env_or MARKETPLACEHUB_API_ROLLOVER true' "the rollover is on unless production.env turns it off"
assert_not_contains "$deploy_text" "release_services=" "fast-deploy.sh keeps no release list of its own"

finish "api rollover"
