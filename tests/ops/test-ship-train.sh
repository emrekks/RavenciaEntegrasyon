#!/usr/bin/env bash
# .claude/skills/ship/ship.sh train (its local path, SHIP_LOCAL=1): ships that wait for the lock with a validated commit are taken along by the
# ship that gets it: one commit merges origin/main with all of them, one Validate, one push to main, and each ship prints its
# own pushed and live lines. A conflict or a red train Validate disbands the train and each ship goes on alone as before (the
# one that conflicts with main stops with today's line). The ship that holds the local lock also takes the GitHub queue's lock
# before it touches main. The whole script runs here, twice at once, in two worktrees of a throwaway repository whose origin
# is a local bare repository; gh (ship-gh-fake.sh) and ssh are stand-ins on PATH: nothing reaches GitHub or the server.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ship="$repository_root/.claude/skills/ship/ship.sh"
echo "ship train"

work="$(mktemp -d)"
pids=()
cleanup() {
  local pid
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  rm -rf -- "$work"
}
trap cleanup EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1
export SHIP_POLL_SECONDS=1 SHIP_VALIDATE_POLL_SECONDS=1 SHIP_LIVE_TRIES=4 SHIP_LIVE_POLL_SECONDS=1 SHIP_KEEP_SECONDS=1
export SHIP_LOCAL=1 GH_REPO=owner/repo SHIP_API_RETRY_SECONDS=0
export SHIP_QUEUE_POLL_SECONDS=0.2 SHIP_QUEUE_CONFIRM_SECONDS=0.3 SHIP_QUEUE_BEAT_SECONDS=1
export SHIP_TEST_STATE="$work/state" SHIP_TEST_REMOTE="$work/remote.git"
mkdir -p "$work/bin" "$SHIP_TEST_STATE/runs"

# gh: a Validate run is found at once and has passed, unless its branch matches a pattern in $SHIP_TEST_STATE/fail. Every
# run asked for is recorded (branch and sha). The GitHub queue's refs are files. No Deploy run, no rerun.
ln -s "$tests_dir/ship-gh-fake.sh" "$work/bin/gh"
# ssh (ravencia-ro images): the server runs whatever main is now, edge, api and worker alike.
cat > "$work/bin/ssh" <<'STUB'
#!/usr/bin/env bash
short="$(git --git-dir="$SHIP_TEST_REMOTE" rev-parse main)"
short="${short:0:12}"
printf 'marketplacehub-edge:manual-%s\nmarketplacehub-app:manual-%s\nmarketplacehub-app:manual-%s\n' "$short" "$short" "$short"
STUB
chmod +x "$work/bin/ssh"
export RAVENCIA_SSH_HOST=ravencia-ro@203.0.113.9
export PATH="$work/bin:$PATH"

# A repository with two topic worktrees. <a file> <b file>: the file each topic changes (the same file conflicts).
setup() {
  local a_file="$1" b_file="$2"
  rm -rf "$work/remote.git" "$work/repo" "$work/wt-a" "$work/wt-b" "$SHIP_TEST_STATE"
  mkdir -p "$SHIP_TEST_STATE/runs"
  git init --quiet --bare --initial-branch=main "$work/remote.git"
  git init --quiet --initial-branch=main "$work/repo"
  cd "$work/repo"
  git config core.autocrlf false
  mkdir -p deploy/scripts
  cp "$repository_root/deploy/scripts/release-scope.sh" deploy/scripts/
  printf 'one\ntwo\nthree\n' > a.txt
  printf 'one\ntwo\nthree\n' > b.txt
  git add --all
  git commit --quiet -m base
  git remote add origin "$work/remote.git"
  git push --quiet origin main
  git fetch --quiet origin
  base="$(git rev-parse HEAD)"
  git worktree add --quiet -b topic-a "$work/wt-a" main
  sed -i 's/^two$/two a/' "$work/wt-a/$a_file"
  git -C "$work/wt-a" commit --quiet --all -m "topic a"
  git worktree add --quiet -b topic-b "$work/wt-b" main
  sed -i 's/^two$/two b/' "$work/wt-b/$b_file"
  git -C "$work/wt-b" commit --quiet --all -m "topic b"
  sha_a="$(git -C "$work/wt-a" rev-parse HEAD)"
  sha_b="$(git -C "$work/wt-b" rev-parse HEAD)"
  common="$(git rev-parse --path-format=absolute --git-common-dir)"
}

# Both ships wait behind a lock someone else holds, then the lock goes and one of them takes the other along.
waiting() { local n=0 e; for e in "$common"/ship.queue/*; do [[ -f "$e/alive" ]] && n=$((n + 1)); done; echo "$n"; }
run_two() {
  pids=()
  mkdir "$common/ship.lock"
  echo "someone else" > "$common/ship.lock/owner"
  (cd "$work/wt-a" && code=0 && bash "$ship" topic-a > "$work/a.out" 2>&1 || code=$?; echo "$code" > "$work/a.code") &
  pids+=("$!")
  for _ in $(seq 1 60); do [[ "$(waiting)" == 1 ]] && break; sleep 0.5; done
  (cd "$work/wt-b" && code=0 && bash "$ship" topic-b > "$work/b.out" 2>&1 || code=$?; echo "$code" > "$work/b.code") &
  pids+=("$!")
  for _ in $(seq 1 60); do [[ "$(waiting)" == 2 ]] && break; sleep 0.5; done
  assert_eq "2" "$(waiting)" "both ships wait in the queue with a validated commit"
  rm -rf "$common/ship.lock"
  for _ in $(seq 1 120); do [[ -f "$work/a.code" && -f "$work/b.code" ]] && break; sleep 0.5; done
  wait "${pids[@]}" 2>/dev/null || true
  pids=()
  a_out="$(cat "$work/a.out")" b_out="$(cat "$work/b.out")"
  a_code="$(cat "$work/a.code" 2>/dev/null || echo none)" b_code="$(cat "$work/b.code" 2>/dev/null || echo none)"
  rm -f "$work/a.code" "$work/b.code"
  main="$(git --git-dir="$work/remote.git" rev-parse main)"
}
validated_branches() { cat "$SHIP_TEST_STATE"/runs/* | cut -d' ' -f1 | sort | tr '\n' ' '; }

echo "two ships, one train"
setup a.txt b.txt
run_two
assert_eq "0 0" "$a_code $b_code" "both ships end well"
assert_contains "$a_out$b_out" "train: codex/topic-" "one ship takes the other along"
assert_contains "$a_out" "pushed (train: " "ship a says it reached main in the train"
assert_contains "$b_out" "pushed (train: " "ship b says it reached main in the train"
assert_contains "$a_out" "sha=$main" "ship a names the train's commit"
assert_contains "$b_out" "sha=$main" "ship b names the train's commit"
assert_contains "$a_out" "live: marketplacehub-edge:manual-${main:0:12}" "ship a prints its own live line"
assert_contains "$b_out" "live: marketplacehub-edge:manual-${main:0:12}" "ship b prints its own live line"
parents="$(git --git-dir="$work/remote.git" rev-list --parents -n 1 main | cut -d' ' -f2- | tr ' ' '\n' | sort | tr '\n' ' ')"
assert_eq "$(printf '%s\n' "$base" "$sha_a" "$sha_b" | sort | tr '\n' ' ')" "$parents" "one commit on main with main and both topics as parents"
assert_eq "$base" "$(git --git-dir="$work/remote.git" rev-parse main^1)" "main is its first parent: one push, a fast-forward"
assert_eq "two a|two b" "$(git --git-dir="$work/remote.git" show main:a.txt | sed -n 2p)|$(git --git-dir="$work/remote.git" show main:b.txt | sed -n 2p)" "main holds both changes"
runs="$(validated_branches)"
assert_eq "1" "$(grep -o 'codex/train-' <<<"$runs" | wc -l | tr -d ' ')" "one Validate for the train, on its own codex/train-* branch"
assert_eq "3" "$(wc -w <<<"$runs" | tr -d ' ')" "and none for a merge: each topic's own run plus the train's"
assert_eq "" "$(ls "$common/ship.queue" 2>/dev/null)" "the queue is empty afterwards"
if [[ ! -e "$common/ship.lock" ]]; then pass "the lock is free afterwards"; else fail "the lock is still held"; fi
assert_contains "$(cat "$SHIP_TEST_STATE/refs.log")" "+ refs/heads/ship-lock/" "the train's ship took the GitHub lock before main"
assert_eq "" "$(cd "$SHIP_TEST_STATE" && find refs -type f | tr '\n' ' ')" "and gave every GitHub queue ref back"

echo "a conflict disbands the train"
setup a.txt a.txt
run_two
assert_contains "$a_out$b_out" "train disbanded (merging " "the conflicting merge disbands the train"
assert_contains "$a_out$b_out" "train disbanded (merging $(if [[ "$a_out" == *"train: codex/topic-a codex"* ]]; then echo "$sha_b"; else echo "$sha_a"; fi) conflicts): shipping alone" \
  "the ship taken along hears it and goes on alone"
if [[ "$main" == "$sha_a" ]]; then first="$a_out" second="$b_out" codes="$a_code $b_code"; else first="$b_out" second="$a_out" codes="$b_code $a_code"; fi
assert_eq "1" "$(printf '%s\n' "$sha_a" "$sha_b" | grep -cx "$main")" "main is one topic's own commit, pushed alone"
assert_contains "$first" "pushed" "the ship that held the lock ships alone"
assert_contains "$second" "not pushed: merge conflict with main, resolve it and ship again" "the other stops on its conflict with today's line"
assert_eq "0 1" "$codes" "and says so with its exit code"
assert_eq "0" "$(validated_branches | grep -o 'codex/train-topic' | wc -l | tr -d ' ')" "a train that cannot merge is not validated"
assert_eq "1" "$(validated_branches | grep -o 'codex/train-alone-' | wc -l | tr -d ' ')" "the ship alone passes every check on a release branch, the other never got there"

echo "a red train Validate disbands the train"
setup a.txt b.txt
echo 'codex/train-topic*' > "$SHIP_TEST_STATE/fail"
run_two
assert_contains "$a_out$b_out" "train disbanded (the train failed Validate): every ship goes on alone" "the red train disbands"
assert_contains "$a_out$b_out" "train disbanded (the train failed Validate): shipping alone" "the ship taken along goes on alone"
if [[ "$a_out" == *"train: codex/topic-a codex"* ]]; then second_code="$b_code"; else second_code="$a_code"; fi
# The first ship may see the second one's release before its own (the stand-in server runs whatever main is now), so only
# the second ship's exit code is certain.
assert_eq "0" "$second_code" "the second ship reaches main alone after merging main"
assert_eq "2" "$(grep -c '^pushed$' <<<"$a_out
$b_out")" "both ships reach main, each with its own push"
assert_eq "3" "$(git --git-dir="$work/remote.git" rev-list --parents -n 1 main | wc -w | tr -d ' ')" "main ends in the second ship's merge with main"
assert_eq "two a|two b" "$(git --git-dir="$work/remote.git" show main:a.txt | sed -n 2p)|$(git --git-dir="$work/remote.git" show main:b.txt | sed -n 2p)" "main holds both changes"
runs="$(validated_branches)"
assert_eq "1" "$(grep -o 'codex/train-topic' <<<"$runs" | wc -l | tr -d ' ')" "the train was validated once"
assert_eq "2" "$(grep -o 'codex/train-alone-' <<<"$runs" | wc -l | tr -d ' ')" "then each ship alone, in full"
assert_eq "5" "$(wc -w <<<"$runs" | tr -d ' ')" "and nothing else (own runs, train, two alone)"
assert_eq "" "$(git --git-dir="$work/remote.git" for-each-ref --format='%(refname)' 'refs/heads/codex/train-alone-*')" "the release branches are removed"

echo "the real script"
script="$(cat "$ship")"
# shellcheck disable=SC2016 # the literal text of ship.sh
assert_contains "$script" 'git merge-base --is-ancestor origin/main "$train_sha"' "the train reaches main only when main is its ancestor"
# shellcheck disable=SC2016 # the literal text of ship.sh
assert_contains "$script" 'validate "$train_sha" "$train_branch" nofast || { disband' "the train reaches main only after a green Validate"
# shellcheck disable=SC2016 # the literal text of ship.sh
assert_contains "$script" 'validate "$full" "$alone_branch" nofast' "and so does a ship alone, on a codex/train-* branch"
assert_not_contains "$script" "push -f" "nothing is force-pushed"
assert_not_contains "$script" "--force" "nothing is force-pushed"
finish "test-ship-train"
