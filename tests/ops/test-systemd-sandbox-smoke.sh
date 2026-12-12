#!/usr/bin/env bash
# The logic of tests/ops/systemd-sandbox-smoke.sh against a fake systemd-run (the real run is CI's ops job, on a real Ubuntu
# runner): which settings are handed to the transient unit, that a breaking setting is named (alone, and through the binary
# search when only a combination breaks), that a host without a working systemd-run is reported as SKIPPED, and that the
# payload itself notices a tar that fails.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "systemd sandbox smoke test (logic)"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/units"
cat > "$work/units/ravencia-a.service" <<'EOF'
[Unit]
Description=Unit A
Requires=docker.service

[Service]
Type=oneshot
User=root
ExecStart=/bin/true
NoNewPrivileges=yes
RestrictNamespaces=yes
RestrictSUIDSGID=yes
PrivateTmp=yes
StateDirectory=foo
ReadWritePaths=/nonexistent-smoke-path
ProtectSystem=full
EOF
# "root" is not an account on every machine this runs on (Git Bash): the current user stands in, so the setting is passed on.
sed -i "s/^User=root$/User=$(id -un)/" "$work/units/ravencia-a.service"
cat > "$work/units/ravencia-b.service" <<'EOF'
[Service]
ExecStart=/bin/true
ProtectHome=read-only

[Install]
WantedBy=multi-user.target
EOF
# A fake systemd-run: records the -p settings, "true" is the probe, otherwise it fails when a listed setting is present
# (FAKE_BAD: any one of them, FAKE_BAD_ALL: all of them) or when it gets no setting at all (FAKE_FAIL_NO_PROPS).
cat > "$work/bin/systemd-run" <<'EOF'
#!/usr/bin/env bash
props=()
while (($#)); do
  case "$1" in
    -p) props+=("$2"); shift 2 ;;
    --wait|--pipe|--collect|--quiet) shift ;;
    true) exit "${FAKE_PROBE_STATUS:-0}" ;;
    *) shift ;;
  esac
done
cat > /dev/null
printf '%s\n' "${props[*]:-}" >> "$FAKE_LOG"
if [[ -n "${FAKE_FAIL_NO_OUTPUT:-}" && ${#props[@]} -gt 0 ]]; then exit 1; fi
if [[ -n "${FAKE_FAIL_NO_PROPS:-}"&& ${#props[@]} -eq 0 ]]; then echo "SMOKE_FAIL: payload"; exit 1; fi
for property in "${props[@]}"; do
  for bad in ${FAKE_BAD:-}; do
    [[ "$property" == "$bad" ]] && { echo "SMOKE_FAIL: tar create: Function not implemented"; exit 1; }
  done
done
if [[ -n "${FAKE_BAD_ALL:-}" ]]; then
  all=1
  for bad in $FAKE_BAD_ALL; do
    found=0
    for property in "${props[@]}"; do [[ "$property" == "$bad" ]] && found=1; done
    (( found )) || all=0
  done
  (( all )) && { echo "SMOKE_FAIL: tar create: Function not implemented"; exit 1; }
fi
echo SMOKE_OK
EOF
chmod +x "$work/bin/systemd-run"
export FAKE_LOG="$work/runs.log"
smoke() {
  : > "$FAKE_LOG"
  RAVENCIA_SMOKE_NO_SUDO=1 RAVENCIA_SMOKE_UNIT_DIR="${UNIT_DIR:-$work/units}" RAVENCIA_SMOKE_SYSTEMD_RUN="${RUNNER:-$work/bin/systemd-run}" \
    bash "$tests_dir/systemd-sandbox-smoke.sh" 2>&1
}

# 1. Everything passes: both units run, with their settings; a path that does not exist is dropped, a state directory renamed.
status=0; output="$(smoke)" || status=$?
assert_eq "0" "$status" "a passing run exits 0 ($output)"
assert_contains "$output" "ok   ravencia-a.service (7 settings)" "unit A is run with its seven settings"
assert_contains "$output" "ok   ravencia-b.service (1 settings)" "unit B with its one"
assert_contains "$output" "All 2 units pass" "and the run says so"
assert_contains "$(cat "$FAKE_LOG")" "NoNewPrivileges=yes RestrictNamespaces=yes RestrictSUIDSGID=yes PrivateTmp=yes StateDirectory=smoke-foo ProtectSystem=full" "the settings come from the unit file (StateDirectory renamed)"
assert_not_contains "$(cat "$FAKE_LOG")" "ReadWritePaths" "a path that does not exist here is dropped"
assert_not_contains "$(cat "$FAKE_LOG")" "ExecStart" "and nothing but sandbox settings is handed over"

# 2. One setting breaks the payload: it is named, alone.
status=0; output="$(FAKE_BAD="RestrictSUIDSGID=yes" smoke)" || status=$?
assert_eq "1" "$status" "a breaking setting fails the run"
assert_contains "$output" "FAIL ravencia-a.service" "the unit is named"
assert_contains "$output" "Setting that breaks it: RestrictSUIDSGID=yes (fails on its own)" "and the setting, found by the search"
assert_contains "$output" "ok   ravencia-b.service" "the other unit still passes"
assert_contains "$output" "1 of 2 units fail" "with the count"

# 3. Only a combination breaks: the search finds the setting that completes it.
status=0; output="$(FAKE_BAD_ALL="RestrictNamespaces=yes PrivateTmp=yes" smoke)" || status=$?
assert_eq "1" "$status" "a breaking combination fails the run"
assert_contains "$output" "Setting that breaks it: PrivateTmp=yes (fails together with the settings before it)" "the search names the setting that completes it"

# 4. No working systemd-run: loudly SKIPPED, exit 0, and a GitHub annotation on a runner.
status=0; output="$(RUNNER="$work/bin/no-such-systemd-run" smoke)" || status=$?
assert_eq "0" "$status" "no systemd-run does not fail the run"
assert_contains "$output" "SKIPPED: the systemd sandbox smoke test did not run" "but says SKIPPED"
status=0; output="$(FAKE_PROBE_STATUS=1 smoke)" || status=$?
assert_eq "0" "$status" "a systemd-run that cannot start a unit does not fail the run"
assert_contains "$output" "SKIPPED: the systemd sandbox smoke test did not run: systemd-run cannot start a transient unit here" "and says why"
status=0; output="$(GITHUB_ACTIONS=true FAKE_PROBE_STATUS=1 smoke)" || status=$?
assert_contains "$output" "::warning title=systemd sandbox smoke test skipped::" "on a runner the skip is an annotation, not a silent pass"

# 5. A payload that fails without any sandbox is a failure of the test itself.
status=0; output="$(FAKE_FAIL_NO_PROPS=1 smoke)" || status=$?
assert_eq "1" "$status" "a payload failing without a sandbox fails the run"
assert_contains "$output" "fails even without any sandbox setting" "and blames the payload"

# 6. The real unit files: parsed without error, every unit passes a runner that fails on RestrictSUIDSGID=yes (no unit sets it), and a hardening setting reaches the runner.
status=0; output="$(UNIT_DIR="$repository_root/deploy/systemd" FAKE_BAD="RestrictSUIDSGID=yes" smoke)" || status=$?
assert_eq "0" "$status" "no real unit carries the setting the CI run found to break tar"
assert_not_contains "$output" "FAIL ravencia" "so none fails"
for name in ravencia-wal-ship ravencia-healthwatch ravencia-restore-drill ravencia-backup; do
  assert_contains "$output" "ok   $name.service" "$name.service passes with the repository's settings"
done
assert_contains "$(cat "$FAKE_LOG")" "NoNewPrivileges=yes" "real settings reach the runner"
assert_contains "$(cat "$FAKE_LOG")" "StateDirectory=smoke-ravencia-healthwatch" "the health watch's state directory is exercised under a smoke name"

# 7. The payload notices a failing tar (the 11 Dec 2026 failure) and passes on a healthy host.
mkdir -p "$work/badbin"
printf '#!/usr/bin/env bash\necho "tar: x: Cannot stat: Function not implemented" >&2\nexit 2\n' > "$work/badbin/tar"
chmod +x "$work/badbin/tar"
status=0; output="$(PATH="$work/badbin:$PATH" bash "$tests_dir/systemd-sandbox-payload.sh" 2>&1)" || status=$?
assert_eq "1" "$status" "the payload fails when tar fails"
assert_contains "$output" "SMOKE_FAIL: tar create" "and names the tar step"
assert_contains "$output" "Function not implemented" "with tar's own message"
case "$(uname -s)" in
  Linux)
    status=0; output="$(bash "$tests_dir/systemd-sandbox-payload.sh" 2>&1)" || status=$?
    assert_eq "0" "$status" "the payload passes on a healthy Linux host ($output)"
    assert_contains "$output" "SMOKE_OK" "and says so" ;;
  *) echo "  skip the healthy-host payload run (not Linux: modes and tools differ; CI runs it)" ;;
esac

# 8. An identity that does not exist on this host (the CI runner has no "ubuntu", the live host has): User= is not a sandbox
# setting, so it is reported as not tried, loudly, and the unit's other settings are still tried; an account that exists is passed on.
mkdir -p "$work/units-identity"
printf '[Service]\nUser=ravencia-no-such-user-for-smoke\nProtectHome=read-only\n' > "$work/units-identity/ravencia-missing-user.service"
printf '[Service]\nUser=%s\nProtectHome=read-only\n' "$(id -un)" > "$work/units-identity/ravencia-present-user.service"
status=0; output="$(UNIT_DIR="$work/units-identity" smoke)" || status=$?
assert_eq "0" "$status" "a missing account does not fail the unit ($output)"
assert_contains "$output" "SKIP ravencia-missing-user.service: User=ravencia-no-such-user-for-smoke not tried (no such user on this host)" "the setting not tried is named in the output"
assert_contains "$output" "ok   ravencia-missing-user.service (1 settings)" "and the unit's remaining setting is still run"
assert_contains "$output" "ok   ravencia-present-user.service (2 settings)" "an account that exists stays a setting"
assert_not_contains "$(cat "$FAKE_LOG")" "ravencia-no-such-user-for-smoke" "the missing account is not handed to systemd-run"
status=0; output="$(GITHUB_ACTIONS=true UNIT_DIR="$work/units-identity" smoke)" || status=$?
assert_contains "$output" "::notice title=systemd sandbox smoke test, setting not tried::" "on a runner it is also an annotation"
# A failing unit whose payload never ran says so instead of printing nothing.
status=0; output="$(FAKE_FAIL_NO_OUTPUT=1 UNIT_DIR="$work/units-identity" smoke)" || status=$?
assert_contains "$output" "no output at all" "a unit that did not start is explained"

finish "systemd sandbox smoke test (logic)"
