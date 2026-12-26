#!/usr/bin/env bash
# deploy/scripts/rollback.sh against a throwaway checkout: docker is a stub that knows the images and what runs, the
# backup and the site check are replaced.
#   - one release change at a time: a manual rollback waits for the deploy lock, the automatic one inside a deploy has it;
#   - when only web releases lie between the two versions, api and worker keep their containers' image tag, so Compose
#     recreates caddy alone, unless one of them is not healthy.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "rollback"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export HOME="$work/home" WORK="$work"
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1
checkout="$work/checkout"
state="$HOME/deploy-logs"
mkdir -p -- "$state" "$work/bin" "$checkout/deploy/scripts" "$checkout/deploy/secrets"
cp -- "$repository_root"/deploy/scripts/{rollback,lib,release-scope}.sh "$checkout/deploy/scripts/"
cat >> "$checkout/deploy/scripts/lib.sh" <<'EOF'
run_verified_backup() { echo "backup" >> "$WORK/calls"; }
verify_stack() { echo "verify" >> "$WORK/calls"; }
EOF
for name in postgres_password.txt app_db_connection.txt credential_key.txt dp_certificate.pfx dp_certificate_password.txt alert_sync_token.txt apns_key.txt; do
  echo stub > "$checkout/deploy/secrets/$name"
done
printf '%s\n' MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=true MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=true > "$checkout/deploy/secrets/production.env"
echo 'deploy/secrets/' > "$checkout/.gitignore"
git init --quiet --initial-branch=main "$checkout"
commit() { printf '%s\n' "$1" > "$checkout/version.txt"; git -C "$checkout" add --all; git -C "$checkout" commit --quiet -m "$1"; git -C "$checkout" rev-parse HEAD; }
rev_a="$(commit a)"; rev_b="$(commit b)"; rev_c="$(commit c)"
tag() { printf 'manual-%s' "${1:0:12}"; }

cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
exec "$@"
EOF
# $WORK/images: "<name:tag> <id>"; $WORK/running: "<service> <name:tag> <id>". The container id is the service's name.
cat > "$work/bin/docker" <<'EOF'
#!/usr/bin/env bash
case "$1 ${2:-}" in
  "image inspect") awk -v name="${*: -1}" '$1 == name { print $2; found = 1 } END { exit !found }' "$WORK/images" ;;
  "ps -q") [[ "$*" =~ service=([a-z]+) ]] && awk -v s="${BASH_REMATCH[1]}" '$1 == s { print $1 }' "$WORK/running" ;;
  "inspect --format")
    case "$3" in
      *State.Health*) if [[ "$4" == "${UNHEALTHY:-}" ]]; then echo unhealthy; else echo healthy; fi ;;
      *Config.Image*) awk -v s="$4" '$1 == s { print $2 }' "$WORK/running" ;;
      *.Image*) awk -v s="$4" '$1 == s { print $3 }' "$WORK/running" ;;
    esac ;;
  "compose "*)
    [[ "$*" != *" up "* || -z "${LOCK_PROBE:-}" ]] || { if flock --nonblock "$LOCK_PROBE" true 9>&-; then echo free; else echo held; fi > "$WORK/lock-during-up"; }
    [[ "$*" != *" up "* ]] || echo "up app=$MARKETPLACEHUB_APP_IMAGE edge=$MARKETPLACEHUB_EDGE_IMAGE$([[ "$*" != *--force-recreate* ]] || echo " recreate") ${*: -3}" >> "$WORK/calls" ;;
  "build "*)
    while [[ "$1" != -t ]]; do shift; done
    echo "build $2" >> "$WORK/calls"; echo "$2 sha256:built" >> "$WORK/images" ;;
  "tag "*) echo "$3 $(docker image inspect "$2")" >> "$WORK/images" ;;
  *) echo "unexpected docker call: $*" >&2; exit 98 ;;
esac
EOF
chmod +x "$work/bin/"*
rollback() { PATH="$work/bin:$PATH" bash "$checkout/deploy/scripts/rollback.sh" "$@" 2>&1; }

# a is a full release (app image 1), b a web-only one (image 1 again under its own tag), c a full one (image 2).
cat > "$work/images" <<EOF
marketplacehub-app:$(tag "$rev_a") sha256:1
marketplacehub-app:$(tag "$rev_b") sha256:1
marketplacehub-app:$(tag "$rev_c") sha256:2
marketplacehub-edge:$(tag "$rev_a") sha256:e1
marketplacehub-edge:$(tag "$rev_b") sha256:e2
marketplacehub-edge:$(tag "$rev_c") sha256:e3
EOF
serving() { # <app revision> <app image id> <edge revision>
  printf '%s\n' "api marketplacehub-app:$(tag "$1") $2" "worker marketplacehub-app:$(tag "$1") $2" "caddy marketplacehub-edge:$(tag "$3") x" > "$work/running"
  : > "$work/calls"; rm -f -- "$state/.hold"
}

serving "$rev_c" sha256:2 "$rev_c"
status=0; output="$(rollback "$rev_b")" || status=$?
assert_eq 0 "$status" "a rollback to another app image completes ($output)"
assert_eq "backup|up app=marketplacehub-app:$(tag "$rev_b") edge=marketplacehub-edge:$(tag "$rev_b") api worker caddy|verify" \
  "$(paste -sd'|' "$work/calls")" "backup, then the target's app and edge images, then the check"
assert_eq "$rev_c" "$(cat "$state/.hold")" "the replaced revision is held"

# b serves after a web-only release: api and worker still name a's tag. Another web-only release c2 is rolled back to b.
printf 'marketplacehub-app:%s sha256:1\n' "$(tag "$rev_c")" > "$work/images.new"
grep -v "^marketplacehub-app:$(tag "$rev_c")" "$work/images" >> "$work/images.new"; mv -- "$work/images.new" "$work/images"
serving "$rev_a" sha256:1 "$rev_c"
status=0; output="$(rollback "$rev_b" --skip-backup)" || status=$?
assert_eq "0:up app=marketplacehub-app:$(tag "$rev_a") edge=marketplacehub-edge:$(tag "$rev_b") api worker caddy|verify" \
  "$status:$(paste -sd'|' "$work/calls")" "the same app image: api and worker keep their tag, only the edge image changes"
assert_contains "$output" "only caddy changes" "and the output says so"
assert_contains "$(tail -n 1 "$state/releases.tsv")" "marketplacehub-app:$(tag "$rev_b")" "the release record names the target's own pair"

# The same image, but the api or the worker is not healthy: the rollback replaces them.
for service in api worker; do
  serving "$rev_a" sha256:1 "$rev_c"
  status=0; output="$(UNHEALTHY="$service" rollback "$rev_b" --skip-backup)" || status=$?
  assert_eq "0:up app=marketplacehub-app:$(tag "$rev_b") edge=marketplacehub-edge:$(tag "$rev_b") recreate api worker caddy|verify" \
    "$status:$(paste -sd'|' "$work/calls")" "an unhealthy $service is recreated although its image stays the same"
  assert_not_contains "$output" "only caddy changes" "and the output does not claim otherwise"
done

# Images of an older release are gone (only the last three are kept): --build makes only what is missing, and an app image the web
# releases in between left unchanged is the serving one, never a new build that would recreate api and worker.
mkdir -p -- "$checkout/src/MarketplaceHub.Web"
echo d > "$checkout/src/MarketplaceHub.Web/app.ts"; rev_d="$(commit c)"
echo e > "$checkout/src/MarketplaceHub.Web/app.ts"; rev_e="$(commit c)"
cp -- "$work/images" "$work/images.before"
printf '%s\n' "marketplacehub-app:$(tag "$rev_c") sha256:2" "marketplacehub-app:$(tag "$rev_e") sha256:2" "marketplacehub-edge:$(tag "$rev_e") sha256:e5" > "$work/images"
serving "$rev_c" sha256:2 "$rev_e"
status=0; output="$(rollback "$rev_d" --skip-backup)" || status=$?
assert_eq "1:" "$status:$(cat "$work/calls")" "a missing edge image is not built without --build"
for target in "$rev_c" "$rev_d"; do # c has its app image (the api names it), d has none
  serving "$rev_c" sha256:2 "$rev_e"
  status=0; output="$(rollback "$target" --build --skip-backup)" || status=$?
  assert_eq "0:build marketplacehub-edge:$(tag "$target")|up app=marketplacehub-app:$(tag "$rev_c") edge=marketplacehub-edge:$(tag "$target") api worker caddy|verify" \
    "$status:$(paste -sd'|' "$work/calls")" "--build over web releases builds the edge image alone, api and worker keep their tag"
done
grep -v "$(tag "$rev_b")" "$work/images" > "$work/images.new"; mv -- "$work/images.new" "$work/images"
serving "$rev_c" sha256:2 "$rev_e"
status=0; output="$(rollback "$rev_b" --build --skip-backup)" || status=$?
assert_eq "0:build marketplacehub-app:$(tag "$rev_b")|build marketplacehub-edge:$(tag "$rev_b")|up app=marketplacehub-app:$(tag "$rev_b") edge=marketplacehub-edge:$(tag "$rev_b") api worker caddy|verify" \
  "$status:$(paste -sd'|' "$work/calls")" "over a change outside the web app both images are built"
mv -- "$work/images.before" "$work/images"

# --- the deploy lock ------------------------------------------------------
serving "$rev_a" sha256:1 "$rev_c"
exec 7>"$state/.lock"; flock 7
status=0; output="$(RAVENCIA_ROLLBACK_LOCK_WAIT_SECONDS=1 rollback "$rev_b" --skip-backup 7>&-)" || status=$?
assert_eq 75 "$status" "a rollback does not run beside a deploy"
assert_contains "$output" "nothing was rolled back" "and says so"
assert_eq "" "$(cat "$work/calls")" "nothing was touched"
rollback "$rev_b" --skip-backup > "$work/waiting" 7>&- 9>&- &
waiting=$!
for _ in $(seq 1 100); do ! grep -q "waiting up to" "$work/waiting" || break; sleep 0.1; done
assert_eq "" "$(cat "$work/calls")" "a rollback started during a deploy waits"
exec 7>&-
status=0; wait "$waiting" || status=$?
assert_eq "0:2" "$status:$(wc -l < "$work/calls" | tr -d ' ')" "and runs once the deploy has ended ($(cat "$work/waiting"))"

# And a deploy that arrives during the rollback finds the lock taken (ci-entrypoint.sh waits for the same file).
serving "$rev_a" sha256:1 "$rev_c"
status=0; output="$(LOCK_PROBE="$state/.lock" rollback "$rev_b" --skip-backup)" || status=$?
assert_eq "0:held" "$status:$(cat "$work/lock-during-up")" "the rollback holds the deploy lock while it replaces the containers ($output)"
assert_eq free "$(if flock --nonblock "$state/.lock" true; then echo free; else echo held; fi)" "and lets it go at its end"

# With sudo (HOME is root's, so another lock file and another .hold): refused. Only root can show it.
if (( EUID == 0 )); then
  chown nobody -- "$checkout"
  serving "$rev_a" sha256:1 "$rev_c"
  status=0; output="$(rollback "$rev_b" --skip-backup)" || status=$?
  assert_eq "2:" "$status:$(cat "$work/calls")" "a rollback as root over another user's checkout changes nothing"
  assert_contains "$output" "Run this as nobody, without sudo" "and names the user to run it as"
  chown root -- "$checkout"
else
  echo "SKIPPED: the refusal of a rollback run with sudo needs root to show."
fi

# Inside a deploy (fast-deploy.sh's automatic rollback): ci-entrypoint.sh's descriptor 9 holds the lock already.
serving "$rev_a" sha256:1 "$rev_c"
status=0
output="$(exec 9>"$state/.lock"; flock 9; RAVENCIA_ROLLBACK_LOCK_WAIT_SECONDS=1 rollback "$rev_b" --skip-backup)" || status=$?
assert_eq 0 "$status" "the automatic rollback does not wait for its own deploy ($output)"

finish "rollback"
