#!/usr/bin/env bash
# Sandbox smoke test of the deploy/systemd/ravencia-*.service units (CI, ops job, real Ubuntu runner): for every unit, its
# hardening settings ([Service] Protect*, Restrict*, Private*, SystemCall*, NoNewPrivileges, LockPersonality,
# MemoryDenyWriteExecute, CapabilityBoundingSet, ReadWritePaths ..., StateDirectory) are given to a transient unit
# (systemd-run --wait --pipe --collect -p ...) that runs the host commands the units' scripts use (systemd-sandbox-payload.sh:
# tar create/extract, cp, install, chmod, sha256sum, gzip, find, flock, mktemp, a state-directory write, age when present).
# Live finding, 11 Dec 2026: RestrictSUIDSGID=yes made the host tar fail with "Function not implemented"; the static test
# (test-unit-hardening.sh) catches that one class, this one catches any setting that breaks a basic command. When a unit
# fails, a binary search over its settings names the one that breaks it.
#
#   sudo bash tests/ops/systemd-sandbox-smoke.sh
# Without a working systemd-run (a container runner, no systemd as PID 1) the test says SKIPPED loudly (and as a GitHub
# warning annotation) and exits 0: it never passes silently.
# Test hooks: RAVENCIA_SMOKE_UNIT_DIR (unit files), RAVENCIA_SMOKE_SYSTEMD_RUN (the command instead of systemd-run),
# RAVENCIA_SMOKE_NO_SUDO=1 (do not escalate when not root).
set -Eeuo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$here/../.." && pwd -P)"
unit_dir="${RAVENCIA_SMOKE_UNIT_DIR:-$repository_root/deploy/systemd}"
runner="${RAVENCIA_SMOKE_SYSTEMD_RUN:-systemd-run}"
payload="$here/systemd-sandbox-payload.sh"

run_as=()
if (( EUID != 0 )) && [[ -z "${RAVENCIA_SMOKE_NO_SUDO:-}" ]]; then run_as=(sudo -n); fi

summary_lines=()
summarize() {
  [[ -n "${GITHUB_STEP_SUMMARY:-}" ]] || return 0
  { printf '### systemd sandbox smoke test\n\n'; printf '%s\n' "${summary_lines[@]}"; } >> "$GITHUB_STEP_SUMMARY"
}
skip() {
  echo "SKIPPED: the systemd sandbox smoke test did not run: $1"
  summary_lines+=("**SKIPPED**: $1")
  [[ -z "${GITHUB_ACTIONS:-}" ]] || echo "::warning title=systemd sandbox smoke test skipped::$1"
  summarize
  exit 0
}

command -v "$runner" >/dev/null 2>&1 || skip "systemd-run is not installed on this host"
[[ -r "$payload" ]] || { echo "Missing $payload" >&2; exit 1; }

# Runs the payload in a transient unit with the given properties; prints its output, returns its exit status.
run_unit() {
  local args=() property
  for property in "$@"; do args+=(-p "$property"); done
  "${run_as[@]}" "$runner" --wait --pipe --collect --quiet "${args[@]}" bash -s < "$payload" 2>&1
}

# The state directories the units are given (smoke-<name>) are left behind by systemd; remove them on the way out (not with a
# test runner, which creates none).
cleanup() {
  [[ -z "${RAVENCIA_SMOKE_SYSTEMD_RUN:-}" ]] || return 0
  "${run_as[@]}" bash -c 'rm -rf -- /var/lib/smoke-ravencia-*' >/dev/null 2>&1 || true
}
trap cleanup EXIT

probe_status=0
"${run_as[@]}" "$runner" --wait --pipe --collect --quiet true >/dev/null 2>&1 || probe_status=$?
(( probe_status == 0 )) || skip "systemd-run cannot start a transient unit here (exit $probe_status: no systemd as PID 1, or a container runner)"

# The payload itself must pass without any sandbox: otherwise a failure below says nothing about a setting.
baseline_status=0
baseline_output="$(run_unit)" || baseline_status=$?
if (( baseline_status != 0 )); then
  echo "FAIL: the smoke payload fails even without any sandbox setting (exit $baseline_status), fix the payload or the runner:"
  echo "$baseline_output"
  exit 1
fi

# The hardening settings of one unit file, one "Name=value" per line. Paths that do not exist here are dropped from the
# path lists (a missing ReadWritePaths path would stop the unit from starting), and a StateDirectory gets a "smoke-" name so
# the test never touches a real one.
unit_properties() {
  local file="$1" line name value kept path
  while IFS= read -r line; do
    name="${line%%=*}"
    value="${line#*=}"
    case "$name" in
      ReadWritePaths|ReadOnlyPaths|InaccessiblePaths)
        kept=""
        for path in $value; do
          if [[ "$path" == -* || -e "${path#[-+]}" ]]; then kept="$kept $path"; fi
        done
        [[ -n "${kept# }" ]] || continue
        value="${kept# }" ;;
      User|Group)
        # An identity, not a sandbox setting: where the account does not exist (the CI runner has no "ubuntu") the unit could not
        # even start, and the failure would say nothing about hardening. Said out loud, never skipped silently.
        if { [[ "$name" == User ]] && ! id -u "$value" >/dev/null 2>&1; } || { [[ "$name" == Group ]] && ! getent group "$value" >/dev/null 2>&1; }; then
          echo "SKIP ${file##*/}: ${name}=${value} not tried (no such ${name,,} on this host), the unit's other settings are." >&2
          [[ -z "${GITHUB_ACTIONS:-}" ]] || echo "::notice title=systemd sandbox smoke test, setting not tried::${file##*/}: ${name}=${value} (no such ${name,,} on this host)" >&2
          continue
        fi ;;
      StateDirectory)
        kept=""
        for path in $value; do kept="$kept smoke-${path}"; done
        value="${kept# }" ;;
    esac
    printf '%s=%s\n' "$name" "$value"
  done < <(awk '/^\[/ { in_service = ($0 == "[Service]") } in_service && /^(Protect[A-Za-z]*|Restrict[A-Za-z]*|Private[A-Za-z]*|SystemCall[A-Za-z]*|NoNewPrivileges|LockPersonality|MemoryDenyWriteExecute|CapabilityBoundingSet|AmbientCapabilities|ReadWritePaths|ReadOnlyPaths|InaccessiblePaths|StateDirectory|User|Group|UMask|DevicePolicy|RemoveIPC|KeyringMode)=/ { print }' "$file")
}

# Names the setting that breaks the payload: a binary search for the shortest prefix of the settings that still fails (adding
# settings never makes the payload pass), then that setting on its own.
blame() {
  local -a properties=("$@")
  local low=1 high="${#properties[@]}" middle
  (( high > 0 )) || { printf 'none (the unit has no sandbox setting, the failure is not reproducible)'; return 0; }
  while (( low < high )); do
    middle=$(( (low + high) / 2 ))
    if run_unit "${properties[@]:0:middle}" >/dev/null; then low=$(( middle + 1 )); else high="$middle"; fi
  done
  local culprit="${properties[low-1]}" alone="together with the settings before it"
  if ! run_unit "$culprit" >/dev/null; then alone="on its own"; fi
  printf '%s (fails %s)' "$culprit" "$alone"
}

failures=0
checked=0
for unit in "$unit_dir"/ravencia-*.service; do
  [[ -e "$unit" ]] || continue
  name="${unit##*/}"
  mapfile -t properties < <(unit_properties "$unit")
  checked=$(( checked + 1 ))
  status=0
  output="$(run_unit "${properties[@]}")" || status=$?
  if (( status == 0 )); then
    echo "ok   $name (${#properties[@]} settings)"
    summary_lines+=("- ok: $name (${#properties[@]} settings)")
    continue
  fi
  failures=$(( failures + 1 ))
  culprit="$(blame "${properties[@]}")"
  echo "FAIL $name: a basic host command fails under its sandbox. Setting that breaks it: $culprit"
  if [[ -z "$output" ]]; then output="(no output at all: the payload never ran, the unit did not start, e.g. an identity or path its settings name does not exist here)"; fi
  printf '     %s\n' "${output//$'\n'/$'\n'     }"
  summary_lines+=("- **FAIL**: $name, broken by \`$culprit\`")
done

(( checked > 0 )) || { echo "FAIL: no ravencia-*.service unit found in $unit_dir" >&2; exit 1; }
summarize
if (( failures > 0 )); then
  echo "$failures of $checked units fail the sandbox smoke test."
  exit 1
fi
echo "All $checked units pass the sandbox smoke test."
