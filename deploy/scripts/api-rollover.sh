#!/usr/bin/env bash
# OPS-006 (VERITABANI-DAGITIM-4): the release step of fast-deploy.sh, which sources this file after the migration ran and
# lends it its `compose` and `sudo_cmd` arrays (docs/RUNBOOK-GERI-ALMA.md section 10, docs/CI-CD-DEPLOY.md).
#
# api_rollover <app image>: the new api container starts next to the running one (Compose scale +1: --no-recreate keeps
# the running one as it is, --no-deps does not run the finished migrate again). Caddy needs no change for it: its upstream
# api:8080 is resolved for every new upstream connection, Docker's DNS names every running api container (an exited one
# leaves the list at once) and Go dials the addresses in turn, so a copy that refuses connections (still starting, or
# stopping) is passed over without a wait. Once Docker reports the new copy healthy, the old one is stopped with
# compose.yaml's 45 s grace (requests under way finish) and removed. A new copy that does not start, runs another image or
# never gets healthy is removed and the old one keeps serving; the release then fails as before. Containers are found by
# their Compose labels, never by the -1 name.
# Settings (the tests set the waits to zero): API_ROLLOVER_HEALTH_ATTEMPTS (60), API_ROLLOVER_HEALTH_INTERVAL (2 s),
# API_ROLLOVER_SETTLE (1 s between the new copy's health and the old copy's stop), API_ROLLOVER_STOP_TIME (45 s, the
# stop_grace_period of api in compose.yaml).
#
# compose and sudo_cmd are assigned by the sourcing script:
# shellcheck disable=SC2154

# Running api containers (one id per line); extra docker ps arguments come first.
api_container_ids() {
  "${sudo_cmd[@]}" docker ps -q "$@" \
    --filter label=com.docker.compose.project=marketplacehub \
    --filter label=com.docker.compose.service=api
}

# Api containers that exist but do not run (a rollover that could not remove one, one stopped by hand). Compose counts
# them in the scale below and would start such an old container again instead of creating a new one.
api_stopped_container_ids() {
  api_container_ids -a --filter status=created --filter status=exited --filter status=dead
}

# The running api containers that are not in the given list (one id per line).
api_new_container_ids() {
  local known="$1" id
  while IFS= read -r id; do
    [[ -n "$id" ]] || continue
    grep -qxF -- "$id" <<<"$known" || printf '%s\n' "$id"
  done < <(api_container_ids)
}

api_remove_containers() {
  local id
  for id in "$@"; do
    "${sudo_cmd[@]}" docker rm -f "$id" >/dev/null || echo "Could not remove api container $id." >&2
  done
}

# Removes what a rollover started: the running api containers not in the given list and every stopped api container (the
# stopped ones of before were removed first, so a stopped one now is a new copy that exited).
api_remove_new_containers() {
  local -a ids=()
  mapfile -t ids < <(api_new_container_ids "$1"; api_stopped_container_ids)
  api_remove_containers "${ids[@]}"
}

# 0: the new api serves and the old ones are gone. 1: the new one did not start, ran another image or never got healthy;
# it was removed and the old one still serves (nothing else was touched).
api_rollover() {
  local expected_image="${1:-}"
  local attempts="${API_ROLLOVER_HEALTH_ATTEMPTS:-60}" interval="${API_ROLLOVER_HEALTH_INTERVAL:-2}"
  local settle="${API_ROLLOVER_SETTLE:-1}" stop_time="${API_ROLLOVER_STOP_TIME:-45}"
  local old_list new_id image state="" attempt healthy=false
  local -a stopped=() old_ids=() new_ids=()
  mapfile -t stopped < <(api_stopped_container_ids)
  if ((${#stopped[@]})); then
    echo "Removing the stopped api container(s) ${stopped[*]} first."
    api_remove_containers "${stopped[@]}"
  fi
  old_list="$(api_container_ids)"
  mapfile -t old_ids < <(grep . <<<"$old_list" || true)
  if ((${#old_ids[@]} == 0)); then
    echo "No api container is running; starting it the ordinary way."
    "${compose[@]}" up -d --no-build --no-deps api
    return
  fi
  echo "Starting the new api next to ${old_ids[*]}."
  if ! "${compose[@]}" up -d --no-build --no-deps --no-recreate --scale "api=$((${#old_ids[@]} + 1))" api; then
    echo "The new api container could not be started; the running one keeps serving." >&2
    api_remove_new_containers "$old_list"
    return 1
  fi
  mapfile -t new_ids < <(api_new_container_ids "$old_list")
  if ((${#new_ids[@]} != 1)); then
    echo "Expected one new running api container, found ${#new_ids[@]}; the running one keeps serving." >&2
    api_remove_new_containers "$old_list"
    return 1
  fi
  new_id="${new_ids[0]}"
  image="$("${sudo_cmd[@]}" docker inspect -f '{{.Config.Image}}' "$new_id" 2>/dev/null || true)"
  if [[ -n "$expected_image" && "$image" != "$expected_image" ]]; then
    echo "The new api container $new_id runs '${image:-unknown}', not $expected_image; it was removed and the running one keeps serving." >&2
    api_remove_new_containers "$old_list"
    return 1
  fi
  for ((attempt = 1; attempt <= attempts; attempt++)); do
    state="$("${sudo_cmd[@]}" docker inspect -f '{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{end}}' "$new_id" 2>/dev/null || echo missing)"
    case "$state" in
      "running healthy") healthy=true; break ;;
      "running unhealthy" | exited* | dead* | missing) break ;;
    esac
    sleep "$interval"
  done
  if [[ "$healthy" != true ]]; then
    echo "The new api container $new_id did not become healthy ($state); it was removed and the running one keeps serving." >&2
    "${sudo_cmd[@]}" docker logs --tail 40 "$new_id" >&2 || true
    api_remove_new_containers "$old_list"
    return 1
  fi
  sleep "$settle"
  "${sudo_cmd[@]}" docker stop --time "$stop_time" "${old_ids[@]}" >/dev/null \
    || { echo "The previous api container(s) could not be stopped; both copies are running." >&2; return 1; }
  "${sudo_cmd[@]}" docker rm "${old_ids[@]}" >/dev/null || echo "The stopped api container(s) could not be removed." >&2
  echo "The api now runs as $new_id; the previous container stopped after its requests finished."
}

# release_up <web-only|rollover|stop-start> <app image>: the containers a release replaces.
#   web-only    caddy alone (--no-deps): api, worker and the migration stay as they are.
#   rollover    api_rollover, then worker, then caddy, each in a Compose call of its own with --no-deps. One `up` stops
#               every container it replaces before it starts any of them, so worker and caddy in one call kept the site
#               down while the old worker handed its jobs back; without --no-deps the migrate that already ran ran again
#               before caddy started (live 19 Dec 2026: old caddy stopped 14:12:50Z, the new one served at 14:13:14Z).
#   stop-start  the release before OPS-006, one call `up -d --no-build api worker caddy` (MARKETPLACEHUB_API_ROLLOVER=false).
# Returns the status of the first step that failed; a failed api_rollover leaves worker and caddy untouched.
release_up() {
  local path="$1" app_image="${2:-}"
  case "$path" in
    web-only) "${compose[@]}" up -d --no-build --no-deps caddy ;;
    rollover)
      api_rollover "$app_image" || return
      "${compose[@]}" up -d --no-build --no-deps worker || return
      "${compose[@]}" up -d --no-build --no-deps caddy
      ;;
    stop-start) "${compose[@]}" up -d --no-build api worker caddy ;;
    *) echo "Unknown release path '$path'." >&2; return 2 ;;
  esac
}
