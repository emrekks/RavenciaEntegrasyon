#!/usr/bin/env bash
# deploy/scripts/lib.sh: scripts find a service's container by its Compose labels, never by the marketplacehub-<service>-1
# name, and while a full release runs two api copies (OPS-006, deploy/scripts/api-rollover.sh; the new one is named
# marketplacehub-api-<n>) they take the newest running copy, whatever order docker ps prints. Also a guard: nothing under
# deploy/ or .claude/skills/ names an api container by its number except a journalctl query that also asks for the Compose
# service field. docker is a shell function over a state file.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck disable=SC2034 # read by lib.sh
sudo_cmd=()
# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"

echo "service containers"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
# State: one "<id> <service> <state> <created> <image>" line per container, in the order docker ps prints them.
state="$work/containers"
calls="$work/calls"

# shellcheck disable=SC2317,SC2329 # called by lib.sh
docker() {
  echo "docker $*" >> "$calls"
  local arg service="" all=false format id
  case "$1" in
    ps)
      for arg in "$@"; do
        case "$arg" in
          -a|-aq) all=true ;;
          label=com.docker.compose.service=*) service="${arg#label=com.docker.compose.service=}" ;;
        esac
      done
      awk -v service="$service" -v all="$all" '$2 == service && (all == "true" || $3 == "running") { print $1 }' "$state" ;;
    inspect)
      format="$3"
      shift 3
      for id in "$@"; do
        awk -v id="$id" -v format="$format" '$1 == id {
          if (format ~ /Created/) print $4 " " $1
          else if (format ~ /Config.Image/) print $5
          else if (format ~ /config-hash/) print "hash-" $1
          else print "sha256:" $5 }' "$state"
      done ;;
    *) echo "unexpected docker call: $*" >&2; return 98 ;;
  esac
}
containers() { printf '%s\n' "$@" > "$state"; : > "$calls"; }

containers "api-1 api running 2026-12-19T10:00:00.5Z img-old" "worker-1 worker running 2026-12-19T10:00:00Z img-old"
assert_eq "api-1" "$(running_service_container api)" "one api copy: it is the one"
assert_not_contains "$(cat "$calls")" "{{.Created}}" "one copy needs no creation-time lookup"
assert_eq "img-old" "$(running_service_image api)" "its image"

echo "-- two api copies (a rollover under way), the old one listed first"
containers "api-1 api running 2026-12-19T10:00:00.5Z img-old" "api-2 api running 2026-12-19T10:05:00.123Z img-new" \
  "worker-1 worker running 2026-12-19T10:00:00Z img-old"
assert_eq "api-2" "$(running_service_container api)" "the newest running copy is taken"
assert_eq "img-new" "$(running_service_image api)" "running_service_image names the new copy's image"
assert_eq "sha256:img-new" "$(running_service_image_id api)" "running_service_image_id too"
assert_eq "hash-api-2" "$(running_service_config_hash api)" "running_service_config_hash too"
assert_eq "worker-1" "$(running_service_container worker)" "the single worker is not affected"

containers "api-2 api running 2026-12-19T10:05:00.123Z img-new" "api-1 api running 2026-12-19T10:00:00.5Z img-old"
assert_eq "api-2" "$(running_service_container api)" "the same copy when docker ps lists the new one first"

echo "-- creation times within one second (Docker drops trailing zeros of the fraction)"
containers "api-3 api running 2026-12-19T10:05:00.14667494Z img-a" "api-4 api running 2026-12-19T10:05:00.1466749Z img-b"
assert_eq "api-3" "$(running_service_container api)" ".14667494 is later than .1466749"
containers "api-5 api running 2026-12-19T10:05:00.5Z img-a" "api-6 api running 2026-12-19T10:05:00Z img-b"
assert_eq "api-5" "$(running_service_container api)" "a time without a fraction is the start of its second"
containers "api-7 api running 2026-12-19T09:59:59.999999999Z img-a" "api-8 api running 2026-12-19T10:00:00Z img-b"
assert_eq "api-8" "$(running_service_container api)" "the next second is later than any fraction of the one before"

echo "-- stopped copies"
containers "api-1 api running 2026-12-19T10:00:00Z img-old" "api-2 api exited 2026-12-19T10:05:00Z img-new"
assert_eq "api-1" "$(running_service_container api)" "a newer copy that exited is not taken"
containers "api-2 api exited 2026-12-19T10:05:00Z img-new"
assert_eq "" "$(running_service_container api)" "no running copy: empty"
status=0
image="$(running_service_image api)" || status=$?
assert_eq "0:" "$status:$image" "running_service_image: empty and no failure"

echo "-- no script names an api container by its number"
named="$(grep -rnE 'marketplacehub-api-[0-9]' "$repository_root/deploy" "$repository_root/.claude/skills" 2>/dev/null \
  | grep -v 'COM_DOCKER_COMPOSE_SERVICE=api' || true)"
assert_eq "" "$named" "deploy/ and .claude/skills/ name marketplacehub-api-<n> only in journal queries that also ask for the service field"
commands="$(grep -rnE 'docker (exec|logs|inspect|restart|stop|start|kill|cp|top|stats)[^|;]*marketplacehub-api-[0-9]' \
  "$repository_root/deploy" "$repository_root/.claude/skills" "$repository_root/docs" 2>/dev/null || true)"
assert_eq "" "$commands" "no docker command, in scripts or docs, targets an api container by its number"
assert_not_contains "$(cat "$repository_root/deploy/scripts/healthwatch.sh")" "| sed -n 1p" "healthwatch.sh takes the newest container, not the first docker ps prints"
assert_not_contains "$(cat "$repository_root/deploy/scripts/monthly-restore-drill.sh")" "service=api | sed -n 1p" "monthly-restore-drill.sh takes the newest running api"

finish "service containers"
