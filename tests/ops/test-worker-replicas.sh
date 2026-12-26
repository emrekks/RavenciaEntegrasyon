#!/usr/bin/env bash
# Second worker, slice A7: the switch MARKETPLACEHUB_WORKER_REPLICAS (production.env, default 1) reaches both the worker service's
# scale and the worker's own setting Worker:Replicas (WorkerReplicas.cs, which splits the pool and the dispatcher slots), and the
# deploy's wait for the worker (lib.sh wait_for_worker_health) waits for every copy compose lists. docker and compose are shell functions here.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck disable=SC2034 # read by lib.sh
sudo_cmd=()
# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
echo "worker replicas"

base="$repository_root/deploy/compose/compose.yaml"
compose_text="$(cat "$base")"
# shellcheck disable=SC2016
assert_contains "$compose_text" 'Worker__Replicas: "${MARKETPLACEHUB_WORKER_REPLICAS:-1}"' "the worker's setting, default 1"
# shellcheck disable=SC2016
assert_contains "$compose_text" 'scale: ${MARKETPLACEHUB_WORKER_REPLICAS:-1}' "the worker service's scale reads the same variable"
# The setting sits in the shared x-app environment (before services:), so the production override's worker environment keeps it.
services_line="$(grep -n '^services:' "$base" | head -n 1 | cut -d: -f1)"
setting_line="$(grep -n 'Worker__Replicas' "$base" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$setting_line" -lt "$services_line" ] && echo yes || echo no)" "Worker__Replicas is in the shared environment"
# The scale line belongs to the worker service (between "  worker:" and the next service).
worker_line="$(grep -n '^  worker:' "$base" | head -n 1 | cut -d: -f1)"
scale_line="$(grep -n 'scale: .{MARKETPLACEHUB_WORKER_REPLICAS' "$base" | head -n 1 | cut -d: -f1)"
next_service="$(awk -v from="$worker_line" 'NR > from && /^  [a-z][a-z0-9-]*:[[:space:]]*$/ { print NR; exit }' "$base")"
assert_eq "yes" "$([ "$scale_line" -gt "$worker_line" ] && [ "$scale_line" -lt "$next_service" ] && echo yes || echo no)" "scale is set on the worker service"
assert_not_contains "$(sed -n "${worker_line},${next_service}p" "$base")" "container_name" "the worker copies keep Compose's numbered names"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Worker/WorkerReplicas.cs")" 'public const string Key = "Worker:Replicas";' "the code reads the key compose sets"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
# shellcheck disable=SC2034 # read by lib.sh
environment_file="$work/production.env"
echo 'MARKETPLACEHUB_WORKER_REPLICAS=2' > "$environment_file"
# "<id> <health>" lines: the worker copies compose lists.
state="$work/workers"
# shellcheck disable=SC2317,SC2329 # called by lib.sh
docker() {
  case "$1" in
    inspect) awk -v id="${*: -1}" '$1 == id { print $2; found = 1 } END { exit !found }' "$state" ;;
    ps) awk '{ print $1 }' "$state" ;;
    *) echo "unexpected docker call: $*" >&2; return 98 ;;
  esac
}
# shellcheck disable=SC2317,SC2329 # the compose prefix lib.sh calls ("${compose[@]}" ps -q worker)
fake_compose() { [[ "$*" == "ps -q worker" ]] || { echo "unexpected compose call: $*" >&2; return 98; }; awk '{ print $1 }' "$state"; }
# shellcheck disable=SC2034 # read by lib.sh
compose=(fake_compose)
# shellcheck disable=SC2317,SC2329 # lib.sh sleeps between tries
sleep() { :; }

printf 'w1 healthy\n' > "$state"
assert_eq "healthy" "$(workers_health w1)" "one healthy copy"
printf 'w1 healthy\nw2 healthy\n' > "$state"
assert_eq "healthy" "$(workers_health w1 w2)" "two healthy copies"
printf 'w1 healthy\nw2 starting\n' > "$state"
assert_eq "starting" "$(workers_health w1 w2)" "the first copy that is not healthy is reported"
assert_eq "w1 w2" "$(running_service_containers worker | paste -sd' ' -)" "running_service_containers lists every copy"

printf 'w1 healthy\nw2 healthy\n' > "$state"
status=0; wait_for_worker_health 2 2>/dev/null || status=$?
assert_eq "0" "$status" "the deploy goes on once both copies are healthy"
printf 'w1 healthy\nw2 unhealthy\n' > "$state"
status=0; message="$(wait_for_worker_health 2 2>&1)" || status=$?
assert_eq "1" "$status" "one unhealthy copy fails the wait"
assert_contains "$message" "Worker is not healthy: unhealthy" "and says which state"
# Two are asked for and one runs (a stopped copy is not in compose's list): the healthy one does not hide it.
printf 'w1 healthy\n' > "$state"
status=0; message="$(wait_for_worker_health 2 2>&1)" || status=$?
assert_eq "1:Worker copies running: 1 of 2." "$status:$message" "two asked for, one there: the wait fails"
status=0; MARKETPLACEHUB_WORKER_REPLICAS=1 wait_for_worker_health 2 2>/dev/null || status=$?
assert_eq "1" "$status" "the shell's own value is not asked, as compose does not get it"
# The second copy comes up between two tries: it is listed again and the deploy goes on.
# shellcheck disable=SC2317,SC2329 # lib.sh sleeps between tries
sleep() { printf 'w1 healthy\nw2 healthy\n' > "$state"; }
status=0; wait_for_worker_health 2 2>/dev/null || status=$?
assert_eq "0" "$status" "a second copy that comes up late is waited for"
# shellcheck disable=SC2317,SC2329 # lib.sh sleeps between tries
sleep() { :; }
# One asked for, or a number that cannot be read (a bad value, no file): one healthy copy is enough, as before.
printf 'w1 healthy\n' > "$state"
for setting in 'MARKETPLACEHUB_WORKER_REPLICAS=1' 'MARKETPLACEHUB_WORKER_REPLICAS=two' 'OTHER=2'; do
  echo "$setting" > "$environment_file"
  status=0; wait_for_worker_health 2 2>/dev/null || status=$?
  assert_eq "0" "$status" "one healthy copy with $setting"
done
rm -f -- "$environment_file"
status=0; wait_for_worker_health 2 2>/dev/null || status=$?
assert_eq "0" "$status" "one healthy copy without the settings file"
echo 'MARKETPLACEHUB_WORKER_REPLICAS=2' > "$environment_file"
# A copy compose listed that is gone when it is inspected (docker inspect fails): the healthy one does not hide it.
printf 'w1 healthy\n' > "$state"
assert_eq "missing" "$(workers_health w1 w2)" "a listed copy that is gone is reported as missing"
# shellcheck disable=SC2317,SC2329 # called by lib.sh
listed_two() { printf 'w1\nw2\n'; }
# shellcheck disable=SC2034 # read by lib.sh
compose=(listed_two)
status=0; message="$(wait_for_worker_health 2 2>&1)" || status=$?
assert_eq "1:Worker is not healthy: missing" "$status:$message" "a listed copy that is gone fails the wait"
# shellcheck disable=SC2034 # read by lib.sh
compose=(fake_compose)
: > "$state"
status=0; message="$(wait_for_worker_health 2 2>&1)" || status=$?
assert_eq "1:Worker container was not created." "$status:$message" "no copy at all"

finish "worker replicas"
