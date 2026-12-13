#!/usr/bin/env bash
# deploy/scripts/install-crowdsec.sh modes (audits SEC-004 / OPS-011): a run without an option changes neither the
# simulation nor the blocklist setting; --enforce-ssh bans on the SSH scenarios only; --enforce bans on everything;
# --simulate goes back. Runs against stubs: sudo writes under a scratch root and logs, cscli answers a scenario list.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

script="$repository_root/deploy/scripts/install-crowdsec.sh"
echo "crowdsec modes"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/root"
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
printf '%s\n' "$*" >> "$STUB_LOG"
case "$1" in
  test) test "$2" "$STUB_ROOT$3" ;;
  tee) mkdir -p "$(dirname "$STUB_ROOT$2")"; cat > "$STUB_ROOT$2" ;;
  touch) mkdir -p "$(dirname "$STUB_ROOT$2")"; touch "$STUB_ROOT$2" ;;
  rm) shift; [[ "$1" == -f ]] && shift; for path in "$@"; do rm -f "$STUB_ROOT$path"; done ;;
  # install -m MODE SOURCE TARGET copies under the scratch root, unless the target is the one STUB_INSTALL_FAILS names.
  install) if [[ "$2" == -m && "$5" != "${STUB_INSTALL_FAILS:-}" ]]; then mkdir -p "$(dirname "$STUB_ROOT$5")"; cp "$4" "$STUB_ROOT$5"; fi ;;
  cmp) cmp "$2" "$3" "$STUB_ROOT$4" ;;
  cscli)
    case "$*" in
      *"scenarios list -o json"*) printf '%s\n' "$STUB_SCENARIOS" ;;
      *"bouncers list -o json"*) echo '[{"name":"bouncer"}]' ;;
    esac
    ;;
  *) : ;;
esac
EOF
printf '#!/usr/bin/env bash\nexit 0\n' > "$work/bin/curl"
printf '#!/usr/bin/env bash\necho "install ok installed"\n' > "$work/bin/dpkg-query"
printf '#!/usr/bin/env bash\ncat >/dev/null\nexit 0\n' > "$work/bin/jq"
chmod +x "$work/bin/"*

scenarios='{"scenarios":[{"name":"crowdsecurity/ssh-bf","belongs_to_collections":["crowdsecurity/sshd"]},{"name":"crowdsecurity/ssh-slow-bf"},{"name":"crowdsecurity/http-probing"}]}'
run() {
  : > "$work/log"
  PATH="$work/bin:$PATH" STUB_LOG="$work/log" STUB_ROOT="$work/root" STUB_SCENARIOS="${STUB_SCENARIOS_OVERRIDE:-$scenarios}" \
    RAVENCIA_CROWDSEC_SKIP_TIMER_INSTALL=1 bash "$script" "$@" >"$work/out" 2>&1
}
simulation() { cat "$work/root/etc/crowdsec/simulation.yaml" 2>/dev/null || echo "(none)"; }
marker() { if [[ -e "$work/root/etc/crowdsec/$1" ]]; then echo present; else echo absent; fi; }

status=0; run --unknown || status=$?
assert_eq "2" "$status" "an unknown option is refused"

status=0; run || status=$?
assert_eq "0" "$status" "a run without an option succeeds ($(tail -n 3 "$work/out"))"
assert_eq "(none)" "$(simulation)" "without an option and a marker the simulation is not touched (live stays in simulation)"
assert_contains "$(cat "$work/log")" "install -m 0644 $repository_root/deploy/scripts/../crowdsec/config.yaml.local /etc/crowdsec/config.yaml.local" "the community blocklist stays off"
assert_contains "$(cat "$work/log")" "install -m 0644 $repository_root/deploy/scripts/../crowdsec/ravencia-marketplace-pictures-whitelist.yaml /etc/crowdsec/parsers/s02-enrich/ravencia-marketplace-pictures-whitelist.yaml" "every run installs the marketplace pictures whitelist"
assert_not_contains "$(cat "$work/log")" "cscli simulation enable" "no simulation switch runs"
assert_not_contains "$(cat "$work/log")" "cscli simulation disable" "no simulation switch runs either way"
assert_not_contains "$(cat "$work/log")" "tee /etc/crowdsec/simulation.yaml" "the simulation file is not written"

status=0; run --enforce-ssh || status=$?
assert_eq "0" "$status" "--enforce-ssh succeeds ($(tail -n 3 "$work/out"))"
assert_eq $'simulation: true\nexclusions:\n  - crowdsecurity/ssh-bf\n  - crowdsecurity/ssh-slow-bf' "$(simulation)" "only the SSH scenarios are taken out of the simulation"
assert_eq "present" "$(marker ravencia-enforced-ssh)" "the SSH marker is left"
assert_contains "$(cat "$work/log")" "install -m 0644 $repository_root/deploy/scripts/../crowdsec/config.yaml.local /etc/crowdsec/config.yaml.local" "the community blocklist stays off with SSH enforcing"

rm -f "$work/root/etc/crowdsec/simulation.yaml"
status=0; run || status=$?
assert_eq "0" "$status" "a later run without an option succeeds"
assert_contains "$(simulation)" "  - crowdsecurity/ssh-bf" "the SSH marker keeps SSH enforcing on a later run"

status=0; STUB_SCENARIOS_OVERRIDE='{"scenarios":[{"name":"crowdsecurity/http-probing"}]}' run --enforce-ssh || status=$?
assert_eq "1" "$status" "--enforce-ssh without SSH scenarios stops"
assert_contains "$(simulation)" "  - crowdsecurity/ssh-bf" "and leaves the simulation file as it was"

# The HTTP scenarios never start banning without the marketplace pictures whitelist installed as in the repository.
pictures=/etc/crowdsec/parsers/s02-enrich/ravencia-marketplace-pictures-whitelist.yaml
cp "$work/root/etc/crowdsec/simulation.yaml" "$work/simulation.before"
rm -f "$work/root$pictures"
status=0; STUB_INSTALL_FAILS="$pictures" run --enforce || status=$?
assert_eq "1" "$status" "--enforce without the pictures whitelist stops"
assert_contains "$(cat "$work/out")" "marketplace pictures whitelist" "and says why"
assert_eq "$(cat "$work/simulation.before")" "$(simulation)" "and leaves the simulation file as it was"
assert_eq "absent" "$(marker ravencia-enforced)" "and leaves no enforce marker"

status=0; run --enforce || status=$?
assert_eq "0" "$status" "--enforce succeeds"
assert_eq "$(cat "$repository_root/deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml")" "$(cat "$work/root$pictures")" "--enforce installs the pictures whitelist itself"
assert_eq $'simulation: false\nexclusions: []' "$(simulation)" "--enforce turns the global simulation off without exceptions"
assert_eq "present" "$(marker ravencia-enforced)" "the enforce marker is left"
assert_eq "absent" "$(marker ravencia-enforced-ssh)" "the SSH marker is dropped"
assert_contains "$(cat "$work/log")" "rm -f /etc/crowdsec/config.yaml.local" "the community blocklist is pulled"

printf 'simulation: false\nexclusions: []\n' > "$work/root/etc/crowdsec/simulation.yaml"
status=0; run || status=$?
assert_eq "0" "$status" "a run after --enforce succeeds"
assert_contains "$(cat "$work/log")" "rm -f /etc/crowdsec/config.yaml.local" "the enforce marker keeps the blocklist on"
assert_eq $'simulation: false\nexclusions: []' "$(simulation)" "and does not touch the simulation"

status=0; run --simulate || status=$?
assert_eq "0" "$status" "--simulate succeeds"
assert_eq $'simulation: true\nexclusions: []' "$(simulation)" "--simulate turns everything back to simulation"
assert_eq "absent" "$(marker ravencia-enforced)" "the enforce marker is removed"
assert_eq "absent" "$(marker ravencia-enforced-ssh)" "the SSH marker is removed"
assert_contains "$(cat "$work/log")" "install -m 0644 $repository_root/deploy/scripts/../crowdsec/config.yaml.local /etc/crowdsec/config.yaml.local" "the community blocklist is off again"

finish "crowdsec modes"
