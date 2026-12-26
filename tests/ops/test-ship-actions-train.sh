#!/usr/bin/env bash
# The Ship workflow's train (.github/ship/train.sh) with real git (a bare origin, one runner clone per Ship run) and a fake
# GitHub (ship-actions-gh-stub.sh): Ship runs waiting in the queue together go to main as one commit, one Validate and one
# push; each ship taken along answers with the train's sha. A conflict drops only that ship, a red train falls back to
# shipping alone (or drops the ship whose own Validate turned red and goes again), and SHIP_TRAIN=0 ships alone.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ship actions train"

work="$(mktemp -d)"
trap 'jobs -p | xargs -r kill 2>/dev/null; rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
ln -s "$tests_dir/ship-actions-gh-stub.sh" "$work/bin/gh"
# Every train is built within the same second, as on a fast runner: the branch name alone must keep the rounds apart.
real_date="$(command -v date)"
cat > "$work/bin/date" <<EOF
#!/usr/bin/env bash
if [[ "\$*" == "-u +%Y%m%d%H%M%S" ]]; then echo 20261221120000; else exec "$real_date" "\$@"; fi
EOF
chmod +x "$work/bin/date"
export PATH="$work/bin:$PATH" GH_REPO=owner/repo SHIP_API_RETRY_SECONDS=0 SHIP_QUEUE_POLL_SECONDS=0.2 SHIP_QUEUE_CONFIRM_SECONDS=0.3 \
  SHIP_TRAIN_CHECK_SECONDS=0 SHIP_TRAIN_POLL_SECONDS=0.2 SHIP_TRAIN_FIND_AGAIN_SECONDS=0.1 SHIP_VALIDATE_POLL_SECONDS=0.2 SHIP_VALIDATE_FIND_TRIES=100
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
unset GITHUB_STEP_SUMMARY GITHUB_OUTPUT SHIP_TRAIN SHIP_TRAIN_DEADLINE SHIP_CANCEL_TOKEN DRY_RUN
queue="$repository_root/.github/ship/queue.sh"
train="$repository_root/.github/ship/train.sh"

s="" vid=800
declare -A sha_of=() vid_of=()

# setup <name>: an origin with one commit on main and a fresh fake GitHub.
setup() {
  s="$work/$1"
  mkdir -p "$s"
  export FAKE_GH_STATE="$s/gh"
  mkdir -p "$FAKE_GH_STATE/runs" "$FAKE_GH_STATE/answers"
  git init --quiet --bare --initial-branch=main "$s/origin.git"
  git clone --quiet "$s/origin.git" "$s/dev" 2>/dev/null
  (cd "$s/dev" && printf 'base\n' > shared.txt && git add shared.txt && git commit --quiet -m base && git push --quiet origin main)
}
answer() { printf '%s\n' "$4" > "$FAKE_GH_STATE/answers/$(printf '%s %s' "$1" "$2" | tr -c 'A-Za-z0-9.-' '_').$3"; }
# set_run <id> <success | failure | in_progress>: a Validate run's state.
set_run() {
  case "$2" in
    in_progress) echo "in_progress 1 Validate" > "$FAKE_GH_STATE/runs/$1" ;;
    *) echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/$1"; echo "$2" > "$FAKE_GH_STATE/runs/$1.conclusion" ;;
  esac
}
# branch <topic> <file> <content> <validate state>: codex/<topic>, one commit ahead of main, and its branch Validate run.
branch() {
  (cd "$s/dev" && git checkout --quiet -B "codex/$1" main && printf '%s\n' "$3" > "$2" && git add "$2" \
    && git commit --quiet -m "change $1" && git push --quiet origin "codex/$1")
  sha_of[$1]="$(git -C "$s/dev" rev-parse "codex/$1")"
  vid=$((vid + 1))
  vid_of[$1]="$vid"
  answer GET "actions/runs?branch=codex/$1&head_sha=${sha_of[$1]}&per_page=10" 1 "{\"workflow_runs\":[{\"id\":$vid,\"name\":\"Validate\"}]}"
  set_run "$vid" "$4"
}
remote() { git --git-dir="$s/origin.git" rev-parse "$1"; }
# blocker: a Ship run that holds the oldest ticket, so the runs started after it queue behind it; unblock ends it.
blocker() {
  echo "in_progress 1 Ship blocker" > "$FAKE_GH_STATE/runs/100"
  (cd "$s/dev" && GITHUB_RUN_ID=100 GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$s/ticket-100" bash "$queue" enter >/dev/null)
}
unblock() { echo "completed 1 Ship blocker" > "$FAKE_GH_STATE/runs/100"; }
# ship_run <run id> <topic> [VAR=value...]: one Ship run's queue step (queue.sh enter, train.sh wait, queue.sh leave) in its
# own clone, in the background: output in out-<id>, step outputs in kv-<id>, exit status in rc-<id>.
ship_run() {
  local id="$1" topic="$2"
  shift 2
  git clone --quiet "$s/origin.git" "$s/runner-$id" 2>/dev/null
  echo "in_progress 1 Ship $topic" > "$FAKE_GH_STATE/runs/$id"
  : > "$s/kv-$id"
  (
    cd "$s/runner-$id"
    status=0
    # shellcheck disable=SC2016 # the inner script expands its own positional arguments
    env GITHUB_RUN_ID="$id" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$s/ticket-$id" GITHUB_OUTPUT="$s/kv-$id" "$@" \
      timeout 300 bash -c 'bash "$1" enter && bash "$2" wait "$3" "codex/$4"' _ "$queue" "$train" "${sha_of[$topic]}" "$topic" \
      > "$s/out-$id" 2>&1 || status=$?
    # What the workflow does between the queue step and "Leave the queue", for a test that defines it.
    if declare -F before_leave >/dev/null; then before_leave "$id" "$topic" > "$s/then-$id" 2>&1; fi
    env GITHUB_RUN_ID="$id" SHIP_TICKET_FILE="$s/ticket-$id" bash "$queue" leave >/dev/null 2>&1
    echo "in_progress 1 Ship $topic (deploy wait)" > "$FAKE_GH_STATE/runs/$id"
    echo "$status" > "$s/rc-$id"
  ) &
  # The next run takes its ticket after this one.
  for _ in $(seq 1 200); do [[ -s "$s/ticket-$id" || -f "$s/rc-$id" ]] && break; sleep 0.05; done
}
kv() { sed -n "s/^$2=//p" "$s/kv-$1" | tail -1; }
out() { cat "$s/out-$1"; }
rc() { cat "$s/rc-$1" 2>/dev/null || echo none; }
parents() { git --git-dir="$s/origin.git" log -1 --format=%P "$1"; }
train_rounds() { wc -l < "$FAKE_GH_STATE/train-branches" 2>/dev/null | tr -d ' ' || echo 0; }
left_refs() { (cd "$FAKE_GH_STATE" && find refs -type f 2>/dev/null | grep -v '^refs/heads/codex/' | sort | tr '\n' ' '); }

# --- a train of three taken along ----------------------------------------------------------------------------------------
setup three
branch a a.txt a success
branch b b.txt b success
branch c c.txt c in_progress   # still running: a train validates it
branch d d.txt d success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
before="$(remote main)"
blocker
ship_run 201 a
ship_run 202 b
ship_run 203 c
ship_run 204 d
unblock
wait
train_sha="$(remote main)"
assert_eq "0 0 0 0" "$(rc 201) $(rc 202) $(rc 203) $(rc 204)" "every run of the train ends well"
assert_eq "train $train_sha" "$(kv 201 mode) $(kv 201 sha)" "the ship that got the lock pushed the train"
assert_eq "$before ${sha_of[a]} ${sha_of[b]} ${sha_of[c]} ${sha_of[d]}" "$(parents "$train_sha")" \
  "one commit with main and every ship's commit as parents (oldest first)"
assert_contains "$(out 201)" "train: codex/a codex/b codex/c codex/d" "it names the ships it takes along"
assert_contains "$(out 201)" "train: sha=$train_sha branch=codex/train-" "the train commit goes to its own branch"
assert_contains "$(out 201)" "validate=0 (success)" "and is validated"
assert_contains "$(out 201)" "pushed (train: codex/a codex/b codex/c codex/d)" "then pushed to main once"
assert_eq 1 "$(train_rounds)" "one Validate for the four ships"
for id in 202 203 204; do
  assert_eq "carried $train_sha" "$(kv "$id" mode) $(kv "$id" sha)" "run $id waits for the train commit's Deploy and live images"
  assert_contains "$(out "$id")" "train: codex/a took this commit along" "run $id says which train took it"
  assert_contains "$(out "$id")" "pushed (train: codex/a codex/b codex/c codex/d)" "run $id prints the push"
  assert_not_contains "$(out "$id")" "validate=" "run $id is not validated again"
done
assert_eq "" "$(git --git-dir="$s/origin.git" for-each-ref --format='%(refname)' 'refs/heads/codex/train-*')" "the train branch is removed"
assert_eq "" "$(left_refs)" "every ticket, lock ref and train mark is gone"

# --- a conflict drops only that ship ---------------------------------------------------------------------------------------
setup conflict
branch a shared.txt "a side" success
branch b shared.txt "b side" success
branch c c.txt c success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
before="$(remote main)"
blocker
ship_run 301 a
ship_run 302 b
ship_run 303 c
unblock
wait
train_sha="$(remote main)"
assert_contains "$(out 301)" "train: codex/b dropped (merging ${sha_of[b]:0:12} conflicts): it ships alone" "the conflicting ship is dropped"
assert_contains "$(out 301)" "pushed (train: codex/a codex/c)" "the others go on as a train"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "without the conflicting commit"
assert_contains "$(out 302)" "train disbanded (merging it conflicts): shipping alone" "the dropped ship hears it ships alone"
assert_eq "alone" "$(kv 302 mode)" "and goes on alone (merge with main, Validate, push) once it holds the lock"
assert_eq "carried $train_sha" "$(kv 303 mode) $(kv 303 sha)" "the third ship rode in the train"

# --- a workflow file whose content a merge makes anew ------------------------------------------------------------------------
# The ship token may not push a workflow content no commit on GitHub holds yet. wf_origin does what GitHub does: once wf_guard is
# called it refuses a commit whose workflow file is none of its parents', with GitHub's words.
ci=.github/workflows/ci.yml
lines() { printf '%s\n' "$1" 2 3 4 5 6 7 8 "$2"; }
wf_origin() {
  setup "$1"
  (cd "$s/dev" && mkdir -p .github/workflows && lines first last > "$ci" && echo old > .github/workflows/old.yml && git add .github \
    && git commit --quiet -m workflows && git push --quiet origin main)
  echo 900 > "$FAKE_GH_STATE/train-validate"
  set_run 900 success
}
wf_guard() {
  cat > "$s/origin.git/hooks/update" <<'EOF'
#!/usr/bin/env bash
[[ "$3" =~ ^0+$ ]] && exit 0
for commit in $(git rev-list "$3" --not --all); do
  for file in $(git ls-tree -r --name-only "$commit" .github/workflows); do
    for parent in $(git log -1 --format=%P "$commit"); do
      [[ "$(git ls-tree "$commit" "$file")" == "$(git ls-tree "$parent" "$file")" ]] && continue 2
    done
    echo "(refusing to allow a Personal Access Token to create or update workflow \`$file\` without \`workflow\` scope)" >&2
    exit 1
  done
done
EOF
  chmod +x "$s/origin.git/hooks/update"
}
# main_moves <file> <content>: another ship's commit on main.
main_moves() { (cd "$s/dev" && git checkout --quiet main && mkdir -p "$(dirname -- "$1")" && printf '%s\n' "$2" > "$1" && git add "$1" && git commit --quiet -m "main moves" && git push --quiet origin main); }

# A ship and main both changed ci.yml: that ship leaves the train, the others go on.
wf_origin wf-member
branch a a.txt a success
branch b "$ci" "$(lines "first of b" last)" success
branch c c.txt c success
main_moves "$ci" "$(lines first "last of main")"
wf_guard
before="$(remote main)"
blocker
ship_run 311 a
ship_run 312 b
ship_run 313 c
unblock
wait
train_sha="$(remote main)"
assert_contains "$(out 311)" "train: codex/b dropped (merging ${sha_of[b]:0:12} changes $ci, which the ship token may not push): it ships alone" \
  "a ship whose merge makes a new workflow content is dropped"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "the others reach main as a train, without it"
assert_eq "train carried $train_sha" "$(kv 311 mode) $(kv 313 mode) $(kv 313 sha)" "(both of them)"
assert_contains "$(out 312)" "train disbanded (merging it changes a workflow file the ship token may not push): shipping alone" "the dropped ship hears why"
assert_eq "alone" "$(kv 312 mode)" "and goes on alone"
status=0
alone="$(cd "$s/runner-312" && bash "$repository_root/.github/ship/ship-actions.sh" merge "${sha_of[b]}" codex/b 2>&1)" || status=$?
assert_eq 1 "$status" "where its merge with main is refused"
assert_contains "$alone" "not pushed: the merge with main changes $ci, which the ship token may not push; merge main into codex/b by hand and ship again" \
  "with the line that says what to do"
assert_eq "$train_sha" "$(remote main)" "main is not touched"

# A ship's own workflow change, and its deletion of a workflow, ride along when main did not change those files; so does the ship
# merged after it. A second ship that changes the same file elsewhere makes a new content: only that one is dropped.
wf_origin wf-own
branch a a.txt a success
branch b "$ci" "$(lines "first of b" last)" success
(cd "$s/dev" && git checkout --quiet main && git rm --quiet .github/workflows/old.yml && git commit --quiet -m "without old.yml" && git tag gone && git reset --quiet --hard origin/main)
branch c c.txt c success
(cd "$s/dev" && git checkout --quiet codex/c && git merge --quiet --no-edit gone && git push --quiet origin codex/c)
sha_of[c]="$(git -C "$s/dev" rev-parse codex/c)"
answer GET "actions/runs?branch=codex/c&head_sha=${sha_of[c]}&per_page=10" 1 "{\"workflow_runs\":[{\"id\":${vid_of[c]},\"name\":\"Validate\"}]}"
branch d "$ci" "$(lines first "last of d")" success
main_moves other.txt other
wf_guard
before="$(remote main)"
blocker
ship_run 321 a
ship_run 322 b
ship_run 323 c
ship_run 324 d
unblock
wait
train_sha="$(remote main)"
assert_eq "$before ${sha_of[a]} ${sha_of[b]} ${sha_of[c]}" "$(parents "$train_sha")" "a workflow content or deletion the ship's own commit holds rides in the train"
assert_eq "$(lines "first of b" last)" "$(git --git-dir="$s/origin.git" show "$train_sha:$ci")" "(main has the ship's workflow)"
assert_eq "" "$(git --git-dir="$s/origin.git" ls-tree "$train_sha" .github/workflows/old.yml)" "(and not the deleted one)"
assert_contains "$(out 321)" "train: codex/d dropped (merging ${sha_of[d]:0:12} changes $ci" "a second ship that changes the same file is dropped"

# wf_branch <topic> <commands>: codex/<topic>, one commit ahead of main made by these commands, its Validate green.
wf_branch() {
  (cd "$s/dev" && git checkout --quiet -B "codex/$1" main && eval "$2" && git add -A && git commit --quiet -m "change $1" && git push --quiet origin "codex/$1")
  sha_of[$1]="$(git -C "$s/dev" rev-parse "codex/$1")"
  vid=$((vid + 1))
  vid_of[$1]="$vid"
  answer GET "actions/runs?branch=codex/$1&head_sha=${sha_of[$1]}&per_page=10" 1 "{\"workflow_runs\":[{\"id\":$vid,\"name\":\"Validate\"}]}"
  set_run "$vid" success
}
# wf_main <commands>: another ship's commit on main, made by these commands.
wf_main() { (cd "$s/dev" && git checkout --quiet main && eval "$1" && git add -A && git commit --quiet -m "main moves" && git push --quiet origin main); }
wf_entry() { git --git-dir="$s/origin.git" ls-tree "$1" "$2" | awk '{ print $1, $3 }'; }
flows=.github/workflows

# A renamed workflow: the ship's own new name rides along, edited or not, while main leaves the file alone. When one side renames it and
# the other changes it, the merge gives the new name a content nobody has: that ship is dropped.
wf_origin wf-rename
wf_main "lines deploy last > $flows/deploy.yml; lines lint last > $flows/lint.yml"
branch a a.txt a success
wf_branch b "git mv $flows/old.yml $flows/older.yml"
wf_branch c "git mv $ci $flows/build.yml"
wf_branch d "git mv $flows/deploy.yml $flows/release.yml; lines 'deploy of d' last > $flows/release.yml"
wf_branch e "lines 'lint of e' last > $flows/lint.yml"
wf_main "lines first 'last of main' > $ci; git mv $flows/lint.yml $flows/check.yml"
wf_guard
before="$(remote main)"
blocker
ship_run 361 a
ship_run 362 b
ship_run 363 c
ship_run 364 d
ship_run 365 e
unblock
wait
train_sha="$(remote main)"
assert_eq "$before ${sha_of[a]} ${sha_of[b]} ${sha_of[d]}" "$(parents "$train_sha")" "a workflow only the ship renamed rides in the train, edited or not"
assert_eq "build.yml no check.yml yes ci.yml yes deploy.yml no lint.yml no old.yml no older.yml yes release.yml yes" \
  "$(for f in build check ci deploy lint old older release; do [[ -n "$(wf_entry "$train_sha" "$flows/$f.yml")" ]] && echo "$f.yml yes" || echo "$f.yml no"; done | paste -sd' ')" "(main has the new names)"
assert_contains "$(out 361)" "train: codex/c dropped (merging ${sha_of[c]:0:12} changes $flows/build.yml" "a rename of a workflow main changed is dropped"
assert_contains "$(out 361)" "train: codex/e dropped (merging ${sha_of[e]:0:12} changes $flows/check.yml" "a change of a workflow main renamed is dropped"

# The mode counts like the content: a workflow only the ship made executable rides along; when the ship changed the mode and main the
# content, or the other way round, the merge has a pair of both that nobody has, and that ship is dropped.
wf_origin wf-mode
wf_main "lines deploy last > $flows/deploy.yml"
branch a a.txt a success
wf_branch b "chmod +x $flows/old.yml"
wf_branch c "chmod +x $ci"
wf_branch d "lines 'deploy of d' last > $flows/deploy.yml"
wf_main "lines first 'last of main' > $ci; chmod +x $flows/deploy.yml"
wf_guard
before="$(remote main)"
blocker
ship_run 371 a
ship_run 372 b
ship_run 373 c
ship_run 374 d
unblock
wait
train_sha="$(remote main)"
assert_eq "$before ${sha_of[a]} ${sha_of[b]}" "$(parents "$train_sha")" "a mode only the ship changed rides in the train"
assert_eq "100755 $(wf_entry "$before" "$flows/old.yml" | cut -d' ' -f2)" "$(wf_entry "$train_sha" "$flows/old.yml")" "(main has the new mode, the content is the same)"
assert_contains "$(out 371)" "train: codex/c dropped (merging ${sha_of[c]:0:12} changes $ci" "a mode changed where main changed the content is dropped"
assert_contains "$(out 371)" "train: codex/d dropped (merging ${sha_of[d]:0:12} changes $flows/deploy.yml" "a content changed where main changed the mode is dropped"

# Only main changed the workflow.
wf_origin wf-main
branch a a.txt a success
branch b b.txt b success
main_moves "$ci" "$(lines first "last of main")"
wf_guard
before="$(remote main)"
blocker
ship_run 331 a
ship_run 332 b
unblock
wait
assert_eq "$before ${sha_of[a]} ${sha_of[b]}" "$(parents "$(remote main)")" "a workflow only main changed drops nobody"

# The ship that holds the lock has the new content itself: it lets the others go and goes on alone, still holding the lock, through the
# workflow's next steps (merge, Validate, push main). GitHub's answer to its merge decides, so a token that may push workflows needs no
# change here. The ship behind it neither passes it nor takes the lock before it left.
before_leave() { # <run id> <topic>
  [[ "$(kv "$1" mode)" == alone ]] || return 0
  local merged steps="$repository_root/.github/ship/ship-actions.sh"
  export GITHUB_RUN_ID="$1" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$s/ticket-$1"
  sleep 1
  bash "$queue" held && echo "lock held by $1"
  echo "locks: $(find "$FAKE_GH_STATE/refs/heads/ship-lock" -type f | wc -l | tr -d ' ')"
  [[ "$1" == *1 ]] && echo "behind: rc $(rc "${1%1}2") boarded $(find "$FAKE_GH_STATE/refs/heads/ship-train" -path '*boarded*' -type f | wc -l | tr -d ' ')"
  : > "$s/merge-$1"
  GITHUB_OUTPUT="$s/merge-$1" bash "$steps" merge "${sha_of[$2]}" "codex/$2" || return 0
  merged="$(sed -n 's/^sha=//p' "$s/merge-$1")"
  set_run "95${1: -1}" success
  answer GET "actions/runs?branch=codex/$2&head_sha=$merged&per_page=10" 1 "{\"workflow_runs\":[{\"id\":95${1: -1},\"name\":\"Validate\"}]}"
  bash "$steps" validate "$merged" "codex/$2" && bash "$steps" push-main "$merged"
}
holder_case() { # holder_case <name> <run id of the first ship> <guard: refuse | accept>
  wf_origin "$1"
  branch a "$ci" "$(lines "first of a" last)" success
  branch b b.txt b success
  main_moves "$ci" "$(lines first "last of main")"
  [[ "$3" == accept ]] || wf_guard
  before="$(remote main)"
  blocker
  ship_run "$2" a
  ship_run "$(($2 + 1))" b
  unblock
  wait
  assert_eq "0 alone" "$(rc "$2") $(kv "$2" mode)" "the ship that holds the lock goes on alone"
  assert_contains "$(out "$2")" "train: this ship's merge with main changes $ci; it goes on alone" "and says why"
  assert_not_contains "$(out "$2")" "this ship stops" "(it does not say that it stops)"
  assert_contains "$(cat "$s/then-$2")" "lock held by $2
locks: 1
behind: rc none boarded 0" "it alone holds the lock while it merges; the ship behind still waits, free for the next train"
  assert_contains "$(out "$(($2 + 1))")" "ship lock: held by this run" "the ship behind gets the lock after it"
  assert_eq "" "$(left_refs)" "every ticket, lock ref and train mark is gone"
}
holder_case wf-holder-refused 341 refuse
assert_contains "$(cat "$s/then-341")" "not pushed: the merge with main changes $ci, which the ship token may not push; merge main into codex/a by hand and ship again" \
  "a token that may not push workflows: it stops with the line that says what to do"
assert_eq "${sha_of[a]}" "$(remote codex/a)" "its branch is not pushed"
assert_contains "$(cat "$s/then-342")" "pushed" "the ship behind reaches main"
assert_eq "${sha_of[b]} $before" "$(parents "$(remote main)")" "(main holds only that one)"
holder_case wf-holder-accepted 351 accept
assert_not_contains "$(cat "$s/then-351")" "not pushed" "a token that may push workflows: it ships"
assert_eq "$(lines "first of a" "last of main")" "$(git --git-dir="$s/origin.git" show "main:$ci")" "main has both changes of the workflow"
# Main moved twice, once for each ship: the first one's merge, then the second one's on top of it.
first="$(sed -n 's/^sha=//p' "$s/merge-351")"
second="$(sed -n 's/^sha=//p' "$s/merge-352")"
assert_eq "$second" "$(remote main)" "the ship behind is pushed last"
assert_eq "${sha_of[b]} $first" "$(parents "$second")" "on top of the first one's merge"
assert_eq "${sha_of[a]} $before" "$(parents "$first")" "which stood on the main both had seen"
unset -f before_leave

# --- a red train falls back to shipping alone ------------------------------------------------------------------------------
setup red
branch a a.txt a success
branch b b.txt b success
branch c c.txt c success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 failure
before="$(remote main)"
blocker
ship_run 401 a
ship_run 402 b
ship_run 403 c
unblock
wait
assert_contains "$(out 401)" "validate=1 (failure)" "the train's Validate is red"
assert_contains "$(out 401)" "train disbanded (the train failed Validate): every ship goes on alone" "no ship's own Validate is red: the train disbands"
assert_eq "alone alone alone" "$(kv 401 mode) $(kv 402 mode) $(kv 403 mode)" "every ship goes on alone"
assert_contains "$(out 402)" "train disbanded (the train failed Validate): shipping alone" "a ship taken along hears it"
assert_eq "$before" "$(remote main)" "nothing reached main"
assert_eq 1 "$(train_rounds)" "and no second train is tried"
assert_eq "" "$(git --git-dir="$s/origin.git" for-each-ref --format='%(refname)' 'refs/heads/codex/train-*')" "the train branch is removed"

# --- a ship whose own Validate turns red is dropped and the train goes again ------------------------------------------------
setup bisect
branch a a.txt a success
branch b b.txt b in_progress
branch c c.txt c success
printf '900\n901\n' > "$FAKE_GH_STATE/train-validate"
set_run 900 failure
set_run 901 success
before="$(remote main)"
# b's branch Validate turns red once the first train is being validated.
( for _ in $(seq 1 600); do [[ -s "$FAKE_GH_STATE/train-branches" ]] && break; sleep 0.1; done; set_run "${vid_of[b]}" failure ) &
blocker
ship_run 501 a
ship_run 502 b
ship_run 503 c
unblock
wait
train_sha="$(remote main)"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "the second train carries the other ships, not the red one"
assert_eq 2 "$(train_rounds)" "two Validate rounds"
assert_eq 2 "$(sort -u "$FAKE_GH_STATE/train-branches" | wc -l | tr -d ' ')" "each round on a branch of its own (a rebuilt train never reuses the dropped one's)"
if grep -qE '^codex/train-[0-9]{14}-501-1$' "$FAKE_GH_STATE/train-branches" && grep -qE '^codex/train-[0-9]{14}-501-2$' "$FAKE_GH_STATE/train-branches"; then
  pass "the train branch names the run and the round"
else
  fail "the train branch names the run and the round (got: $(tr '\n' ' ' < "$FAKE_GH_STATE/train-branches"))"
fi
if grep -qE "train: codex/b (dropped \(its own Validate is red\): it ships alone|stopped; the train goes on without it)" "$s/out-501"; then
  pass "the red ship is dropped from the train"
else
  fail "the red ship is dropped from the train (got: $(out 501 | tr '\n' '|'))"
fi
assert_eq "1" "$(rc 502)" "the red ship stops"
assert_contains "$(out 502)" "validate=1 (failure)" "with its Validate's result line"
assert_eq "train carried $train_sha" "$(kv 501 mode) $(kv 503 mode) $(kv 503 sha)" "the others reach main in the second train"

# --- a train that is red early ----------------------------------------------------------------------------------------------
# The first job of the train's Validate that failed for good ends the wait: its run is cancelled, and the branch Validates of its ships
# name the guilty one, as after a run that ended red.
# red_early <job>: the train's run 900 goes on with that job failed; its log can be read.
red_early() {
  main_moves "$ci" "$(cat "$repository_root/$ci")"
  printf '900\n901\n' > "$FAKE_GH_STATE/train-validate"
  set_run 900 in_progress
  set_run 901 success
  answer GET "actions/runs/900/jobs?per_page=100" 1 "{\"jobs\":[{\"id\":1,\"run_id\":900,\"name\":\"frontend\",\"status\":\"in_progress\",\"conclusion\":null,\"run_attempt\":1},{\"id\":2,\"run_id\":900,\"name\":\"$1\",\"status\":\"completed\",\"conclusion\":\"failure\",\"run_attempt\":1}]}"
  answer GET "actions/jobs/2/logs" 1 "a log"
}
cancelled_runs() { sed -n 's#^POST .*actions/runs/\([0-9]*\)/cancel.*#\1#p' "$FAKE_GH_STATE/calls.log" | sort -n | tr '\n' ' ' | sed 's/ $//'; }

# The guilty branch turns red only after the train was stopped: it is waited for, dropped, and the innocent ones reach main. The ship that
# drives the train looks as fast as the others, or so rarely that the guilty one has stopped and left before: no mark is left for it.
for holder_poll in 0.2 3; do
  setup "early-guilty-$holder_poll"
  red_early "backend (unit-1)"
  branch a a.txt a success
  branch b b.txt b in_progress
  branch c c.txt c success
  before="$(remote main)"
  ( for _ in $(seq 1 1200); do grep -q '/runs/900/cancel' "$FAKE_GH_STATE/calls.log" 2>/dev/null && break; sleep 0.05; done; sleep 0.5; set_run "${vid_of[b]}" failure ) &
  blocker
  ship_run 511 a SHIP_CANCEL_TOKEN=owner SHIP_TRAIN_POLL_SECONDS="$holder_poll"
  ship_run 512 b SHIP_CANCEL_TOKEN=owner
  ship_run 513 c SHIP_CANCEL_TOKEN=owner
  unblock
  wait
  train_sha="$(remote main)"
  assert_contains "$(out 511)" "validate=1 (failure)
failed job: backend (unit-1)
validate: the rest of run 900 is not waited for" "a train is red with its first failed job"
  assert_eq "900" "$(cancelled_runs)" "only that train's run is cancelled"
  assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "the innocent ships reach main without the guilty one"
  assert_eq "train carried" "$(kv 511 mode) $(kv 513 mode)" "(both of them, in the second train)"
  assert_eq "1" "$(rc 512)" "the guilty one stops"
  assert_not_contains "$(out 512)" "backend (unit-1)" "with its own Validate's lines, not the train's"
  assert_eq "" "$(left_refs)" "every ticket, lock ref and train mark is gone (looking every $holder_poll s)"
done

# The ship that drives the train is the guilty one: its own run's lines, not the train's failed job once more.
setup early-holder
red_early ops
branch a a.txt a in_progress
branch b b.txt b success
answer GET "actions/runs/${vid_of[a]}/jobs?per_page=100" 1 '{"jobs":[{"name":"frontend","conclusion":"failure"}]}'
( for _ in $(seq 1 1200); do grep -q '/runs/900/cancel' "$FAKE_GH_STATE/calls.log" 2>/dev/null && break; sleep 0.05; done; set_run "${vid_of[a]}" failure ) &
blocker
ship_run 521 a SHIP_CANCEL_TOKEN=owner
ship_run 522 b SHIP_CANCEL_TOKEN=owner
unblock
wait
assert_eq "1 alone" "$(rc 521) $(kv 522 mode)" "a red ship that drives the train stops; the other goes on"
assert_contains "$(out 521)" "validate run: ${vid_of[a]}
validate=1 (failure)
failed job: frontend" "and names what failed in its own run"
assert_eq 1 "$(grep -c '^failed job: ops$' "$s/out-521")" "(the train's failed job is named once)"

# Nobody's own Validate is red: the train waits for the one that still runs, then disbands. GitHub refuses the cancel: nothing hangs on it.
setup early-disband
red_early "backend-postgres (rest)"
answer POST "actions/runs/900/cancel" 1 "!HTTP 500"
branch a a.txt a success
branch b b.txt b in_progress
before="$(remote main)"
( for _ in $(seq 1 1200); do grep -q '/runs/900/cancel' "$FAKE_GH_STATE/calls.log" 2>/dev/null && break; sleep 0.05; done; sleep 1; set_run "${vid_of[b]}" success ) &
blocker
ship_run 531 a SHIP_CANCEL_TOKEN=owner
ship_run 532 b SHIP_CANCEL_TOKEN=owner
unblock
wait
assert_contains "$(out 531)" "train disbanded (the train failed Validate): every ship goes on alone" "a train red early with no red branch disbands"
assert_eq "alone alone $before" "$(kv 531 mode) $(kv 532 mode) $(remote main)" "every ship goes on alone and nothing reached main"
assert_eq "" "$(left_refs)" "with no ref left, though GitHub refused the cancel"

# A job that may fail does not stop a train: its run is waited for and decides.
setup early-optional
red_early image-mirror
branch a a.txt a success
branch b b.txt b success
( for _ in $(seq 1 1200); do (($(grep -c '/runs/900/jobs' "$FAKE_GH_STATE/calls.log" 2>/dev/null) >= 2)) && break; sleep 0.05; done; set_run 900 success ) &
blocker
ship_run 541 a SHIP_CANCEL_TOKEN=owner
ship_run 542 b SHIP_CANCEL_TOKEN=owner
unblock
wait
assert_eq "train carried 1" "$(kv 541 mode) $(kv 542 mode) $(train_rounds)" "a train whose optional job failed goes to main when its run is green"
assert_eq "" "$(cancelled_runs)" "and nothing is cancelled"

# --- whether the ships still wait cannot be read right before the push -------------------------------------------------------
# One failed read (three tries) is asked again; without any answer nothing is pushed on a doubt. Both trains are green.
for lost in 3 999; do
  setup "unread-$lost"
  branch a a.txt a success
  branch b b.txt b success
  echo 900 > "$FAKE_GH_STATE/train-validate"
  set_run 900 success
  echo "$lost" > "$FAKE_GH_STATE/train-marks-lost"
  before="$(remote main)"
  blocker
  ship_run 701 a
  ship_run 702 b
  unblock
  wait
  if ((lost == 3)); then
    assert_eq "train carried $(remote main)" "$(kv 701 mode) $(kv 702 mode) $(kv 702 sha)" "a failed read of the marks is asked again and the train goes on"
  else
    assert_eq "$before" "$(remote main)" "no answer about the marks: the train is not pushed"
    assert_contains "$(out 701)" "train disbanded (whether its ships still wait could not be read)" "it disbands and says why"
    assert_eq "alone alone" "$(kv 701 mode) $(kv 702 mode)" "and every ship goes on alone"
  fi
done

# --- a Validate no train needs any more is cancelled ------------------------------------------------------------------------
cancels() { grep -c '^POST .*actions/runs/900/cancel' "$FAKE_GH_STATE/calls.log" || true; }
train_branches() { git --git-dir="$s/origin.git" for-each-ref --format='%(refname)' 'refs/heads/codex/train-*'; }
# The ship that drives the train turns red before the train's Validate run was found; GitHub lists the run only at the third look.
setup cancel-unfound
branch a a.txt a in_progress
branch b b.txt b success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 in_progress
echo "${vid_of[a]}" > "$FAKE_GH_STATE/train-validate-after"
echo 2 > "$FAKE_GH_STATE/train-validate-late"
( for _ in $(seq 1 600); do [[ -s "$FAKE_GH_STATE/train-branches" ]] && break; sleep 0.1; done; set_run "${vid_of[a]}" failure ) &
blocker
ship_run 711 a SHIP_CANCEL_TOKEN=owner
ship_run 712 b SHIP_CANCEL_TOKEN=owner
unblock
wait
assert_eq "1 alone" "$(rc 711) $(kv 712 mode)" "the red ship stops, the other goes on"
assert_eq 1 "$(cancels)" "a train Validate that was not found yet is looked for again until it is there, and cancelled"
assert_eq "" "$(train_branches)" "and the train branch is removed"

# The train branch cannot be deleted after the push to main (GitHub answers with an error): the always() step tries again.
setup delete-refused
branch a a.txt a success
branch b b.txt b success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
cat > "$s/origin.git/hooks/update" <<EOF
#!/usr/bin/env bash
[[ "\$1" == refs/heads/codex/train-* && "\$3" =~ ^0+\$ && ! -f "$s/refused" ]] || exit 0
touch "$s/refused"
exit 1
EOF
chmod +x "$s/origin.git/hooks/update"
blocker
ship_run 715 a SHIP_CANCEL_TOKEN=owner
ship_run 716 b SHIP_CANCEL_TOKEN=owner
unblock
wait
assert_eq "train carried" "$(kv 715 mode) $(kv 716 mode)" "a train branch that cannot be deleted stops no ship"
assert_contains "$(train_branches)" "codex/train-" "(it is still there)"
(cd "$s/runner-715" && GITHUB_RUN_ID=715 SHIP_TICKET_FILE="$s/ticket-715" SHIP_CANCEL_TOKEN=owner bash "$train" drop)
assert_eq "0 " "$(cancels) $(train_branches)" "the drop step deletes it and cancels nothing: its Validate had ended"

# The run that drives the train is killed while its Validate runs: the workflow's always() step cleans up.
setup cancel-killed
branch a a.txt a success
branch b b.txt b success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 in_progress
echo "in_progress 1 Ship a" > "$FAKE_GH_STATE/runs/721"
git clone --quiet "$s/origin.git" "$s/runner-721" 2>/dev/null
as_721() { (cd "$s/runner-721" && exec env GITHUB_RUN_ID=721 GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$s/ticket-721" SHIP_CANCEL_TOKEN=owner bash "$@"); }
as_721 "$queue" enter >/dev/null
ship_run 722 b
for _ in $(seq 1 200); do [[ -n "$(find "$FAKE_GH_STATE/refs/heads/ship-train" -path '*/want/*' -type f 2>/dev/null)" ]] && break; sleep 0.05; done
as_721 "$train" wait "${sha_of[a]}" codex/a > "$s/out-721" 2>&1 &
driver=$!
for _ in $(seq 1 600); do grep -q '^validate run: 900' "$s/out-721" && break; sleep 0.1; done
kill -9 "$driver"
wait "$driver" 2>/dev/null || true
assert_contains "$(train_branches)" "codex/train-" "a killed run leaves its train branch"
as_721 "$queue" leave >/dev/null
out="$(as_721 "$train" drop)"
assert_eq "train: validate run 900 cancelled" "$out" "drop cancels its Validate"
assert_eq "1 " "$(cancels) $(train_branches)" "once, and removes the branch"
assert_eq "" "$(as_721 "$train" drop)" "a second drop has nothing to do"
wait
assert_eq "alone" "$(kv 722 mode)" "the ship it had taken along goes on alone"
assert_eq 1 "$(cancels)" "and cancels nothing"

# The branch Validates of the ships a green train took to main are cancelled when they still run; a finished one is left alone.
setup cancel-shipped
branch a a.txt a in_progress
branch b b.txt b success
branch c c.txt c in_progress
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
blocker
ship_run 731 a SHIP_CANCEL_TOKEN=owner
ship_run 732 b SHIP_CANCEL_TOKEN=owner
ship_run 733 c SHIP_CANCEL_TOKEN=owner
unblock
wait
train_sha="$(remote main)"
assert_eq "train carried carried $train_sha" "$(kv 731 mode) $(kv 732 mode) $(kv 733 mode) $(kv 733 sha)" "a green train reaches main while two branch Validates still run"
assert_eq "${vid_of[a]} ${vid_of[c]}" "$(sed -n 's#^POST .*actions/runs/\([0-9]*\)/cancel.*#\1#p' "$FAKE_GH_STATE/calls.log" | sort -n | tr '\n' ' ' | sed 's/ $//')" \
  "those two are cancelled, once each, and nothing else"
assert_contains "$(out 731)" "train: codex/c is on main; its own validate run ${vid_of[c]} cancelled" "and the train says so"

# A waiting ship whose Validate was cancelled that way, but whose mark could not be read, finds its commit on main.
setup cancelled-on-main
branch a a.txt a failure
(cd "$s/dev" && git push --quiet origin "${sha_of[a]}:refs/heads/main")
blocker
ship_run 741 a
wait
assert_eq "0 carried ${sha_of[a]}" "$(rc 741) $(kv 741 mode) $(kv 741 sha)" "a cancelled Validate of a commit that is on main does not stop its ship"
unblock

# --- SHIP_TRAIN=0: never taken along, never takes anyone along ------------------------------------------------------------
setup off
branch a a.txt a success
branch b b.txt b success
branch c c.txt c success
branch d d.txt d success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
before="$(remote main)"
blocker
ship_run 601 a SHIP_TRAIN=0
ship_run 602 b SHIP_TRAIN=0
ship_run 603 c
ship_run 604 d
unblock
wait
assert_eq "alone" "$(kv 601 mode)" "a ship with SHIP_TRAIN=0 that holds the lock ships alone"
assert_not_contains "$(out 601)" "train" "and takes nobody along"
assert_eq "alone" "$(kv 602 mode)" "a ship with SHIP_TRAIN=0 behind it is not taken along either"
assert_not_contains "$(out 602)" "train" "(it never hears of a train)"
train_sha="$(remote main)"
assert_eq "train carried $train_sha" "$(kv 603 mode) $(kv 604 mode) $(kv 604 sha)" "the next ship takes the one after it along"
assert_eq "$before ${sha_of[c]} ${sha_of[d]}" "$(parents "$train_sha")" "(their train has only those two)"

finish "ship actions train"
