#!/usr/bin/env bash
# The Ship workflow's steps (.github/ship/ship-actions.sh) with real git (a bare origin and a runner's clone) and a fake GitHub
# (ship-actions-gh-stub.sh): which request ships what, the merge of a moved main (pushed only to the codex branch, never forced,
# a conflict stops), main pushed only when it is an ancestor, Validate found and read, Deploy's one SSH rerun.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ship actions refs"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
ln -s "$tests_dir/ship-actions-gh-stub.sh" "$work/bin/gh"
export PATH="$work/bin:$PATH" GH_REPO=owner/repo SHIP_API_RETRY_SECONDS=0 SHIP_VALIDATE_POLL_SECONDS=0 SHIP_DEPLOY_POLL_SECONDS=0
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
steps="$repository_root/.github/ship/ship-actions.sh"
unset GITHUB_STEP_SUMMARY GITHUB_OUTPUT DRY_RUN

# The origin: main with one commit, codex/topic one commit ahead of it.
git init --quiet --bare --initial-branch=main "$work/origin.git"
git clone --quiet "$work/origin.git" "$work/dev" 2>/dev/null
cd "$work/dev"
commit() { printf '%s\n' "$2" > "$1"; git add "$1"; git commit --quiet -m "$3"; }
commit shared.txt "base" "base"
git push --quiet origin main
git checkout --quiet -b codex/topic
commit feature.txt "feature" "feature"
git push --quiet origin codex/topic
feature="$(git rev-parse HEAD)"
remote() { git --git-dir="$work/origin.git" rev-parse "$1"; }

# The runner's clone (actions/checkout of main, fetch-depth 0).
fresh_clone() { rm -rf "$work/runner"; git clone --quiet "$work/origin.git" "$work/runner" 2>/dev/null; }
fresh_gh() { export FAKE_GH_STATE="$work/gh-$1"; mkdir -p "$FAKE_GH_STATE/answers" "$FAKE_GH_STATE/runs"; }
# answer <METHOD> <path after repos/owner/repo/> <n> <json>: the n-th answer of that call.
answer() { printf '%s\n' "$4" > "$FAKE_GH_STATE/answers/$(printf '%s %s' "$1" "$2" | tr -c 'A-Za-z0-9.-' '_').$3"; }
step() { (cd "$work/runner" && bash "$steps" "$@" 2>&1); }
# req <VAR=value>...: the request step with that environment.
req() { (cd "$work/runner" && env "$@" bash "$steps" request 2>&1); }
fresh_clone
fresh_gh request

# --- request -------------------------------------------------------------------------------------------------------------
secrets=(HAS_SHIP_TOKEN=true HAS_RO_KEY=true HAS_RO_HOSTS=true)
outputs="$work/outputs"
: > "$outputs"
summary="$work/summary"
: > "$summary"
out="$(req "${secrets[@]}" INPUT_TOPIC=topic INPUT_DRY_RUN=false GITHUB_OUTPUT="$outputs" GITHUB_STEP_SUMMARY="$summary")"
assert_eq "sha=$feature branch=codex/topic" "$out" "a dispatch ships the branch tip, as ship.sh's result line says"
assert_contains "$(cat "$outputs")" "sha=$feature" "the sha is a step output"
assert_contains "$(cat "$outputs")" "branch=codex/topic" "the branch is a step output"
assert_contains "$(cat "$outputs")" "dry_run=false" "a dispatch without dry_run is a real ship"
assert_contains "$(cat "$outputs")" "train=true" "a dispatch without train rides in a train"
deadline="$(sed -n 's/^queue_deadline=//p' "$outputs")"
assert_eq 170 "$(( (deadline - $(date +%s) + 30) / 60 ))" "the queue may wait until 170 min after the request (the rest of the 350 min job is for after the lock)"
assert_eq "- \`sha=$feature branch=codex/topic\`" "$(cat "$summary")" "the result line is on the run's summary page too"

out="$(req "${secrets[@]}" INPUT_TOPIC=codex/topic INPUT_SHA="$feature" INPUT_DRY_RUN=true)"
assert_eq "sha=$feature branch=codex/topic (dry run)" "$out" "codex/ may be given, a sha that is the tip is taken, a dry run says so"
: > "$outputs"
out="$(req "${secrets[@]}" INPUT_TOPIC=topic INPUT_TRAIN=false GITHUB_OUTPUT="$outputs")"
assert_eq "sha=$feature branch=codex/topic (no train)" "$out" "train=false ships alone and says so"
assert_contains "$(cat "$outputs")" "train=false" "(the queue step gets train=false)"

status=0
out="$(req "${secrets[@]}" INPUT_TOPIC=topic INPUT_SHA="$(git rev-parse main)")" || status=$?
assert_eq 1 "$status" "a sha that is not the branch tip is refused"
assert_contains "$out" "is not the tip of codex/topic" "it says why"

for bad in "../main" "topic/" "-x" "a//b" 'a;b' "topic name"; do
  status=0
  out="$(req "${secrets[@]}" INPUT_TOPIC="$bad")" || status=$?
  assert_eq "1 not shipped: bad topic" "$status $out" "a bad topic is refused: '$bad'"
done

status=0
out="$(req "${secrets[@]}" INPUT_TOPIC=missing)" || status=$?
assert_eq "1 not shipped: no branch codex/missing" "$status $out" "a topic without a codex branch is refused"

# --- forward: a push of ship/<topic> asks for the ship on main and removes itself ------------------------------------------
# fwd <ref> <sha>: the forward step; the request branch exists in the fake GitHub until it is removed.
fwd() {
  mkdir -p "$FAKE_GH_STATE/refs/heads/$(dirname -- "${1#refs/heads/}")"
  echo "$2" > "$FAKE_GH_STATE/refs/heads/${1#refs/heads/}"
  (cd "$work/runner" && REF="$1" PUSHED_SHA="$2" bash "$steps" forward 2>&1)
}
dispatches() { grep '^POST .*/actions/workflows/ship.yml/dispatches' "$FAKE_GH_STATE/calls.log" 2>/dev/null || true; }
fresh_gh forward
out="$(fwd refs/heads/ship/topic "$feature")"
assert_contains "$out" "ship requested on main: topic=topic sha=$feature" "a push of ship/<topic> starts the ship on main"
assert_eq "POST repos/owner/repo/actions/workflows/ship.yml/dispatches ref=main inputs[topic]=topic inputs[sha]=$feature inputs[dry_run]=false" \
  "$(dispatches)" "with the pushed commit, so the ship checks it is the codex tip"
assert_contains "$out" "request branch removed: ship/topic" "and removes the request branch"
assert_no_dir "$FAKE_GH_STATE/refs/heads/ship/topic" "(it is gone)"
fresh_gh forward-dry
out="$(fwd refs/heads/ship-dry/team/topic "$feature")"
assert_contains "$out" "ship requested on main: topic=team/topic sha=$feature (dry run)" "ship-dry/<topic> asks for a dry run"
assert_contains "$(dispatches)" "inputs[dry_run]=true" "(dry_run=true)"
fresh_gh forward-bad
status=0
out="$(fwd "refs/heads/ship/a..b" "$feature")" || status=$?
assert_eq "1 not shipped: bad request branch" "$status $out" "a request branch that is not a topic asks for nothing"
assert_eq "" "$(dispatches)" "(no dispatch)"
status=0
out="$(cd "$work/runner" && REF=refs/heads/main PUSHED_SHA="$feature" bash "$steps" forward 2>&1)" || status=$?
assert_eq "1 not shipped: refs/heads/main is not a ship request" "$status $out" "any other pushed branch is not a ship request"
fresh_gh forward-refused
answer POST "actions/workflows/ship.yml/dispatches" 1 "!HTTP 403"
status=0
out="$(fwd refs/heads/ship/topic "$feature")" || status=$?
assert_eq 1 "$status" "a refused dispatch fails the run"
assert_contains "$out" "not shipped: the Ship workflow could not be started on main (GitHub API)" "and says so"
assert_contains "$out" "request branch removed: ship/topic" "the request branch is removed all the same"

status=0
out="$(req INPUT_TOPIC=topic)" || status=$?
assert_eq 1 "$status" "a real ship without the secrets stops before anything"
assert_contains "$out" "not shipped: secret(s) not set: SHIP_TOKEN RAVENCIA_RO_SSH_KEY RAVENCIA_RO_KNOWN_HOSTS" "and names them"
status=0
out="$(req INPUT_TOPIC=topic INPUT_DRY_RUN=true HAS_SHIP_TOKEN=true HAS_RO_KEY=false)" || status=$?
assert_eq 0 "$status" "a dry run without them goes on"
assert_contains "$out" "dry run: secret(s) not set: RAVENCIA_RO_SSH_KEY RAVENCIA_RO_KNOWN_HOSTS" "and says which are missing"

# --- merge -----------------------------------------------------------------------------------------------------------------
: > "$outputs"
out="$(cd "$work/runner" && GITHUB_OUTPUT="$outputs" bash "$steps" merge "$feature" codex/topic 2>&1)"
assert_eq "main has not moved" "$out" "a branch that holds main is not merged again"
assert_contains "$(cat "$outputs")" "sha=$feature" "and ships its own commit"

# main moves (another ship).
git checkout --quiet main
commit other.txt "other" "other change on main"
git push --quiet origin main
moved_main="$(git rev-parse HEAD)"

fresh_clone
: > "$outputs"
out="$(cd "$work/runner" && DRY_RUN=true GITHUB_OUTPUT="$outputs" bash "$steps" merge "$feature" codex/topic 2>&1)"
assert_contains "$out" "main moved: merging origin/main" "a moved main is merged"
assert_contains "$out" "dry run: the merge with main is clean" "a dry run only tries the merge"
assert_eq "$feature" "$(remote codex/topic)" "and pushes nothing"

fresh_clone
: > "$outputs"
out="$(cd "$work/runner" && GITHUB_OUTPUT="$outputs" bash "$steps" merge "$feature" codex/topic 2>&1)"
merged="$(remote codex/topic)"
assert_contains "$out" "sha=$merged" "the merge is pushed to the codex branch and is the new sha"
assert_contains "$(cat "$outputs")" "sha=$merged" "the merged sha is the step output"
assert_eq "$feature $moved_main" "$(git --git-dir="$work/origin.git" log -1 --format=%P "$merged")" "the merge commit has the branch and main as parents"
assert_eq "$moved_main" "$(remote main)" "main is not touched by the merge"
assert_eq "main $moved_main" "$(cd "$work/runner" && echo "$(git rev-parse --abbrev-ref HEAD) $(git rev-parse HEAD)")" "the job's checkout (main's scripts) is left as it was"
assert_eq 1 "$(cd "$work/runner" && git worktree list | wc -l)" "the merge's worktree is gone"
assert_eq "Merge remote-tracking branch 'origin/main' into codex/topic" "$(git --git-dir="$work/origin.git" log -1 --format=%s "$merged")" "the merge says what it merged"

# The branch moved on origin while the ship ran: the merge of the old tip is refused, never forced over it.
git fetch --quiet origin
git checkout --quiet -B codex/topic "$merged"
commit late.txt "late" "late push to the branch"
git push --quiet origin codex/topic
late="$(git rev-parse HEAD)"
git checkout --quiet main
commit more.txt "more" "main moves again"
git push --quiet origin main
fresh_clone
status=0
out="$(cd "$work/runner" && bash "$steps" merge "$merged" codex/topic 2>&1)" || status=$?
assert_eq 1 "$status" "a branch that moved meanwhile stops the ship"
assert_contains "$out" "not pushed: codex/topic moved while shipping; ship again" "and says so"
assert_eq "$late" "$(remote codex/topic)" "the newer branch commit stays"

# GitHub refuses the merge because the ship token may not change a workflow file (its answer of 25 Dec 2026, word for word): the
# ship says what to do instead of "moved while shipping", pushes nothing and gives its ticket and lock back.
refusal=" ! [remote rejected]     $late -> codex/topic (refusing to allow a Personal Access Token to create or update workflow \`.github/workflows/ci.yml\` without \`workflow\` scope)"
printf '#!/usr/bin/env bash\ncat >&2 <<"TEXT"\n%s\nTEXT\nexit 1\n' "$refusal" > "$work/origin.git/hooks/update"
chmod +x "$work/origin.git/hooks/update"
fresh_clone
fresh_gh workflow-refused
echo "in_progress 1 Ship topic" > "$FAKE_GH_STATE/runs/910"
as_ship() { (cd "$work/runner" && env GITHUB_RUN_ID=910 GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$work/ticket-910" SHIP_QUEUE_CONFIRM_SECONDS=0 SHIP_QUEUE_POLL_SECONDS=0.1 bash "$@" 2>&1); }
ship_refs() { find "$FAKE_GH_STATE/refs" -type f 2>/dev/null | wc -l | tr -d ' '; }
as_ship "$repository_root/.github/ship/queue.sh" enter > /dev/null
as_ship "$repository_root/.github/ship/queue.sh" wait > /dev/null
assert_eq 2 "$(ship_refs)" "(the ship holds its ticket and the lock)"
main_before="$(remote main)"
status=0
: > "$outputs"
out="$(GITHUB_OUTPUT="$outputs" as_ship "$steps" merge "$late" codex/topic)" || status=$?
assert_eq 1 "$status" "a merge that changes a workflow file the token may not push stops the ship"
assert_contains "$out" "not pushed: the merge with main changes .github/workflows/ci.yml, which the ship token may not push; merge main into codex/topic by hand and ship again" \
  "and says to merge by hand"
assert_not_contains "$out" "moved while shipping" "(not that the branch moved)"
assert_contains "$out" "refusing to allow a Personal Access Token" "GitHub's own answer stays in the log"
assert_eq "$late $main_before" "$(remote codex/topic) $(remote main)" "neither the branch nor main is touched"
assert_eq "" "$(cat "$outputs")" "no sha goes to the next steps"
as_ship "$repository_root/.github/ship/queue.sh" leave > /dev/null
assert_eq 0 "$(ship_refs)" "the ticket and the lock are given back"
rm "$work/origin.git/hooks/update"

# Every other answer to the push of the merge: a refusal is called one, what may pass by itself says to ship again; GitHub's (or git's)
# own line stays in the log. The words come from a git that answers every push with them.
real_git="$(command -v git)"
cat > "$work/bin/git" <<EOF
#!/usr/bin/env bash
[[ "\$1" == push && -n "\${PUSH_ANSWER:-}" ]] || exec "$real_git" "\$@"
printf '%s\\n' "\$PUSH_ANSWER" >&2
exit 1
EOF
chmod +x "$work/bin/git"
hash -r
push_answer() { # push_answer <refused | failed> <what it is> <the answer>
  local line="not pushed: the push to codex/topic failed; its answer is in the log; ship again"
  [[ "$1" == refused ]] && line="not pushed: GitHub refused the push to codex/topic; its answer is in the log"
  status=0
  out="$(PUSH_ANSWER="$3" step merge "$late" codex/topic)" || status=$?
  assert_eq "1 $line" "$status $(grep '^not pushed' <<<"$out")" "$2: $1"
  assert_contains "$out" "$3" "(the answer is in the log)"
}
rejected=" ! [remote rejected] $late -> codex/topic"
push_answer refused "a protected branch" "remote: error: GH006: Protected branch update failed for refs/heads/codex/topic.
$rejected (protected branch hook declined)"
push_answer refused "a repository rule" "remote: error: GH013: Repository rule violations found for refs/heads/codex/topic."
push_answer refused "a missing permission" "remote: Permission to owner/repo.git denied to ship-bot."
push_answer refused "a 403" "fatal: unable to access 'https://github.com/owner/repo/': The requested URL returned error: 403"
push_answer refused "a token GitHub no longer takes" "remote: Invalid username or token.
fatal: Authentication failed for 'https://github.com/owner/repo/'"
push_answer refused "a repository the token cannot see" "remote: Repository not found.
fatal: repository 'https://github.com/owner/repo/' not found"
push_answer refused "no token at all" "fatal: could not read Username for 'https://github.com': terminal prompts disabled"
push_answer failed "a rate limit" "remote: API rate limit exceeded for user ID 1.
fatal: unable to access 'https://github.com/owner/repo/': The requested URL returned error: 403"
push_answer failed "a secondary rate limit" "remote: You have exceeded a secondary rate limit. Please wait a few minutes before you try again.
fatal: unable to access 'https://github.com/owner/repo/': The requested URL returned error: 403"
push_answer failed "GitHub's abuse detection" "remote: You have triggered an abuse detection mechanism. Please wait a few minutes before you try again.
fatal: unable to access 'https://github.com/owner/repo/': The requested URL returned error: 403"
push_answer failed "refs GitHub could not commit" "$rejected (fatal error in commit_refs)"
push_answer failed "no connection" "fatal: unable to access 'https://github.com/owner/repo/': Failed to connect to github.com port 443 after 21 ms: Couldn't connect to server"
push_answer failed "a timeout" "fatal: unable to access 'https://github.com/owner/repo/': Operation timed out after 300000 milliseconds"
push_answer failed "a 502" "error: RPC failed; HTTP 502 curl 22 The requested URL returned error: 502"
push_answer failed "an error on GitHub's side" "$rejected (Internal Server Error)"
push_answer failed "a locked ref" "$rejected (cannot lock ref 'refs/heads/codex/topic': is at 1111111 but expected 2222222)"
push_answer failed "a ref that was not updated" "$rejected (failed to update ref)"
push_answer failed "a branch that moved under the push" "$rejected (incorrect old value provided)"
push_answer failed "an answer nobody knows" "fatal: the remote end hung up unexpectedly"
rm "$work/bin/git"
hash -r

# A conflict with main stops the ship; nothing is pushed and the clone is left clean.
git checkout --quiet codex/topic
git reset --quiet --hard "$late"
commit shared.txt "branch side" "branch edits shared"
git push --quiet origin codex/topic
conflicting="$(git rev-parse HEAD)"
git checkout --quiet main
commit shared.txt "main side" "main edits shared"
git push --quiet origin main
fresh_clone
status=0
out="$(cd "$work/runner" && bash "$steps" merge "$conflicting" codex/topic 2>&1)" || status=$?
assert_eq 1 "$status" "a conflict with main stops the ship"
assert_contains "$out" "not pushed: merge conflict with main (shared.txt)" "and names the file"
assert_eq "$conflicting" "$(remote codex/topic)" "the branch is not pushed"
assert_eq "main" "$(cd "$work/runner" && git status --porcelain; git rev-parse --abbrev-ref HEAD; git worktree list | sed 1d)" "the merge is aborted and its worktree removed"

# --- push-main -------------------------------------------------------------------------------------------------------------
git checkout --quiet codex/topic
git merge --quiet --no-edit -X ours main >/dev/null
ready="$(git rev-parse HEAD)"
git push --quiet origin codex/topic
main_before="$(remote main)"

fresh_clone
out="$(cd "$work/runner" && DRY_RUN=true bash "$steps" push-main "$ready" 2>&1)"
assert_eq "dry run: main is an ancestor of $ready; would push it to main" "$out" "a dry run says it would push"
assert_eq "$main_before" "$(remote main)" "and does not"

status=0
out="$(cd "$work/runner" && bash "$steps" push-main "$feature" 2>&1)" || status=$?
assert_eq 1 "$status" "a commit that does not hold main is never pushed to main"
assert_contains "$out" "not pushed: main moved outside ship" "and says so, as ship.sh"
assert_eq "$main_before" "$(remote main)" "main stays"

status=0
out="$(cd "$work/runner" && bash "$steps" push-main "not-a-sha" 2>&1)" || status=$?
assert_eq "1 not pushed: bad sha" "$status $out" "a bad sha is refused"

out="$(cd "$work/runner" && bash "$steps" push-main "$ready" 2>&1)"
assert_eq "pushed" "$out" "main is pushed when it is an ancestor"
assert_eq "$ready" "$(remote main)" "main is at the shipped commit (a fast-forward)"
out="$(cd "$work/runner" && bash "$steps" push-main "$ready" 2>&1)"
assert_eq "pushed (main already at $ready)" "$out" "a second request for the same commit is already shipped"

no_force="$(grep -nE 'git push' "$steps" "$repository_root/.github/ship/train.sh" | grep -E -- '(--force|-f( |$)|\+[a-z$])' || true)"
assert_eq "" "$no_force" "no git push in the steps or the train can force"

# --- validate-release ----------------------------------------------------------------------------------------------------
fresh_gh release
release_branch=codex/train-alone-77-2
answer GET "actions/runs?branch=codex/topic&head_sha=$feature&per_page=10" 1 '{"workflow_runs":[{"id":890,"name":"Validate"}]}'
echo 891 > "$FAKE_GH_STATE/train-validate"
echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/890"
echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/891"
echo failure > "$FAKE_GH_STATE/runs/891.conclusion"
status=0
out="$(GITHUB_RUN_ID=77 GITHUB_RUN_ATTEMPT=2 SHIP_TICKET_FILE="$work/ticket-77" step validate-release "$feature")" || status=$?
assert_eq 1 "$status" "the branch's own green Validate does not pass a ship alone whose full one is red"
assert_contains "$out" "validate run: 891" "the run of the release branch counts"
assert_eq "$feature" "$(remote "$release_branch")" "the commit went to a codex/train-* branch, where every check runs"
assert_eq "$feature $release_branch" "$(cat "$work/ticket-77.train")" "which train.sh drop finds and removes"
echo success > "$FAKE_GH_STATE/runs/891.conclusion"
out="$(GITHUB_RUN_ID=77 GITHUB_RUN_ATTEMPT=2 SHIP_TICKET_FILE="$work/ticket-77" step validate-release "$feature")"
assert_contains "$out" "validate=0 (success)" "a green one passes"
spare() { SHIP_CANCEL_TOKEN="${token-owner}" GITHUB_RUN_ID=77 GITHUB_RUN_ATTEMPT=2 SHIP_TICKET_FILE="$work/ticket-77" step validate-release "$feature" "$feature" codex/topic; }
spared() { grep -c '^POST .*actions/runs/890/cancel' "$FAKE_GH_STATE/calls.log" || true; }
out="$(spare)"
assert_eq "0" "$(spared)" "the branch's own Validate that ended is left alone"
echo "in_progress 99 Validate" > "$FAKE_GH_STATE/runs/890"
out="$(token='' spare)"
assert_eq "0" "$(spared)" "without the token that may cancel nothing is asked"
answer POST "actions/runs/890/cancel" 1 '{}'
out="$(spare)"
assert_eq "1" "$(spared)" "one that still runs is cancelled: the release runs its checks too, and the runners are free for it"
assert_contains "$out" "run 890 of codex/topic cancelled" "which the log says"
assert_contains "$out" "validate=0 (success)" "and the release passes on its own run"
answer POST "actions/runs/890/cancel" 1 "!HTTP 500"
out="$(spare)"
assert_contains "$out" "validate=0 (success)" "a cancel GitHub refuses stops nothing"
answer POST "actions/runs/890/cancel" 1 '{}'
before="$(spared)"
out="$(SHIP_SPARE_WAIT_SECONDS=0 SHIP_CANCEL_TOKEN=owner GITHUB_RUN_ID=77 GITHUB_RUN_ATTEMPT=2 SHIP_TICKET_FILE="$work/ticket-77" step validate-release "$feature" "$(printf 'b%.0s' {1..40})" codex/topic)"
assert_eq "$((before + 1))" "$(spared)" "after a merge with main the branch's Validate of the merged commit ends as well"

# --- a release that is red early ---------------------------------------------------------------------------------------------
# The ship's own Validate run is not waited for to its end once a job failed that makes it red. A commit that holds the real ci.yml:
(cd "$work/dev" && git checkout --quiet -b codex/early main && mkdir -p .github/workflows \
  && cp "$repository_root/.github/workflows/ci.yml" .github/workflows/ci.yml && git add .github && git commit --quiet -m "real ci.yml" \
  && git push --quiet origin codex/early)
early="$(git -C "$work/dev" rev-parse codex/early)"
git -C "$work/runner" fetch --quiet origin
# shellcheck disable=SC2016 # expanded by the inner shell
fn() { (cd "$work/runner" && bash -c 'source "$1"; shift; "$@"' _ "$steps" "$@"); }

counting="$(fn counting_jobs "$early")"
assert_eq "$(sed -n '/^  gate:/,$ s/^    needs: \[\(.*\)\]$/\1/p' "$repository_root/.github/workflows/ci.yml" | sed 's/, /\n/g')" "$counting" \
  "the jobs that make a run red are the ones the gate of the commit's own ci.yml needs"
may_fail="$(awk '/^  [a-z0-9-]+:$/ { job = $1; sub(":", "", job) } /^    continue-on-error:/ { print job }' "$repository_root/.github/workflows/ci.yml")"
assert_eq "image-mirror nuget-cache" "$(tr '\n' ' ' <<<"$may_fail" | sed 's/ $//')" "two jobs of ci.yml may fail without turning the run red"
assert_eq "" "$(grep -xF "$may_fail" <<<"$counting" || true)" "neither of them counts"
# GitHub names a job by its name: line; one that did not begin with the job's key would never stop a ship.
while read -r job; do
  name="$(awk -v job="  $job:" '$0 == job { on = 1; next } on && /^  [a-z]/ { exit } on && /^    name: / { sub(/^    name: /, ""); print; exit }' "$repository_root/.github/workflows/ci.yml")"
  if [[ -z "$name" || "$name" == "$job (\${{ matrix."* ]]; then pass "$job is found by its name"; else fail "$job is found by its name (got: $name)"; fi
done <<<"$counting"
assert_eq "" "$(fn counting_jobs "$feature")" "a commit without a readable ci.yml names no job"
# A job the commit itself makes optional does not count, whatever main's ci.yml says.
(cd "$work/dev" && sed -i 's/^  frontend:$/  frontend:\n    continue-on-error: ${{ github.ref != '"'refs\/heads\/main'"' }}/' .github/workflows/ci.yml \
  && git commit --quiet -am "frontend may fail" && git push --quiet origin codex/early)
git -C "$work/runner" fetch --quiet origin
assert_eq "frontend" "$(diff <(printf '%s\n' "$counting") <(fn counting_jobs "$(git -C "$work/dev" rev-parse codex/early)") | sed -n 's/^< //p')" \
  "a job that a ship's own ci.yml lets fail does not count for that ship"

# job <id> <name> <status> <conclusion or null> [<attempt> [<run>]]: one job as GitHub lists it; jobs_of joins them to its answer.
job() { jq -n -c --argjson id "$1" --arg n "$2" --arg s "$3" --arg c "$4" --argjson a "${5:-1}" --argjson r "${6:-891}" \
  '{id: $id, run_id: $r, name: $n, status: $s, conclusion: (if $c == "null" then null else $c end), run_attempt: $a, completed_at: (if $s == "completed" then "2026-12-26T10:00:\($id % 60)Z" else null end)}'; }
jobs_of() { jq -s -c '{total_count: length, jobs: .}'; }
read_jobs_of() { fn read_jobs 891 "$early" | tr '\n' '|'; }
running="$(job 11 "backend (unit-1)" in_progress null)"
says() { local want="$1" what="$2"; shift 2; assert_eq "$want" "$(printf '%s\n' "$@" | jobs_of | read_jobs_of)" "$what"; }
says "running|" "a run without a failed job goes on" "$running" "$(job 12 plan completed success)"
says "running|13 ops|" "a failed job the gate needs makes the run red" "$running" "$(job 13 ops completed failure)"
says "running|14 backend-postgres (load + main-1)|15 ui-design (3)|" "so does a part of a matrix job; the first to fail comes first" \
  "$(job 15 "ui-design (3)" completed failure)" "$running" "$(job 14 "backend-postgres (load + main-1)" completed failure)"
says "running|" "a job that may fail does not" "$running" "$(job 16 image-mirror completed failure)" "$(job 17 nuget-cache completed failure)"
says "running|" "nor a job the gate does not know" "$running" "$(job 18 "brand-new (1)" completed failure)" "$(job 19 "ops2" completed failure)"
says "running|" "nor cancelled, skipped, timed out or neutral ones" "$running" "$(job 20 ops completed cancelled)" "$(job 21 plan completed skipped)" \
  "$(job 22 frontend completed timed_out)" "$(job 23 image-app completed neutral)"
says "running|" "nor a job that still goes on after a failed try inside it" "$running" "$(job 24 ops in_progress failure)"
says "running|" "nor a failure in a run somebody started again" "$(job 25 "backend (unit-1)" in_progress null 2)" "$(job 26 ops completed failure 1)"
says "ask|" "every job ended: the run itself is asked" "$(job 27 plan completed success)" "$(job 28 ops completed failure)"
says "ask|" "so it is when the gate has ended" "$running" "$(job 29 ops completed failure)" "$(job 30 gate completed failure)"
says "ask|" "the jobs of another run say nothing" "$(job 31 "backend (unit-1)" in_progress null 1 892)" "$(job 32 ops completed failure)"
for body in '{"jobs":[]}' '{}' '{"message":"Server Error"}' '{"jobs":null}'; do
  assert_eq "ask|" "$(read_jobs_of <<<"$body")" "nor does the answer $body"
done
for body in '' '<html>502</html>' '[]' '{"jobs":[{"id":1'; do
  assert_not_contains "$(read_jobs_of <<<"$body")" "running" "nor the broken answer '$body'"
done
assert_eq "running|" "$(printf '%s\n' "$running" "$(job 33 ops completed failure)" | jobs_of | fn read_jobs 891 "$feature" | tr '\n' '|')" "without a readable ci.yml no failure counts"

red_jobs="$(printf '%s\n' "$running" "$(job 40 plan completed success)" "$(job 41 image-mirror completed failure)" "$(job 42 "backend (unit-2)" completed failure)" | jobs_of)"
going_jobs="$(printf '%s\n' "$running" "$(job 40 plan completed success)" "$(job 41 image-mirror completed failure)" | jobs_of)"
# early_ship <name> <first jobs answer>: a ship alone whose run 891 goes on; early_step runs its step "Validate the release".
early_ship() {
  fresh_gh "$1"
  echo 891 > "$FAKE_GH_STATE/train-validate"
  echo "in_progress 1 Validate" > "$FAKE_GH_STATE/runs/891"
  answer GET "actions/runs/891/jobs?per_page=100" 1 "$2"
  early_ticket="$work/ticket-$1"
}
early_env() { env GITHUB_RUN_ID="78$1" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$early_ticket" "${@:2}"; }
early_step() { (cd "$work/runner" && early_env "$1" SHIP_VALIDATE_WAIT_TRIES="${tries:-20}" bash "$steps" validate-release "$early" 2>&1); }
calls() { grep -cE "$1" "$FAKE_GH_STATE/calls.log" || true; }
cancels() { sed -n 's#^POST .*actions/runs/\([0-9]*\)/cancel.*#\1#p' "$FAKE_GH_STATE/calls.log" | tr '\n' ' '; }

early_ship early-red "$red_jobs"
answer GET "actions/jobs/42/logs" 1 "!HTTP 404"
answer GET "actions/jobs/42/logs" 2 "!HTTP 404"
answer GET "actions/jobs/42/logs" 3 "[FAIL] Orders.Totals"
(cd "$work/runner" && early_env 1 bash "$repository_root/.github/ship/queue.sh" enter >/dev/null)
status=0
out="$(early_step 1)" || status=$?
assert_eq 1 "$status" "a ship alone stops while its run still goes on"
assert_eq "validate: every check on codex/train-alone-781-1
validate run: 891
validate=1 (failure)
failed job: backend (unit-2)
validate: the rest of run 891 is not waited for" "$out" "with the result lines of a red Validate; the job that may fail is not named"
assert_eq 3 "$(calls '^GET .*actions/jobs/42/logs')" "not before the failed job's log can be read"
assert_eq "" "$(cancels)" "the step itself cancels nothing"
assert_eq 1 "$(find "$FAKE_GH_STATE/refs/heads/ship-queue" -type f | wc -l | tr -d ' ')" "(the ship still has its place)"
# The step "Leave the queue", as the workflow runs it.
# shellcheck disable=SC2016 # expanded by the inner shell
leave_queue() { (cd "$work/runner" && early_env "$1" SHIP_CANCEL_TOKEN=owner bash -e -c 'bash "$1/queue.sh" leave; bash "$1/train.sh" drop' _ "$repository_root/.github/ship" 2>&1); }
out="$(leave_queue 1)"
assert_eq "891 " "$(cancels)" "leaving the queue cancels that run, once, and no other"
assert_contains "$out" "train: validate run 891 cancelled" "and says so"
order="$(grep -nE '^(DELETE .*ship-(lock|queue)/|POST .*/cancel)' "$FAKE_GH_STATE/calls.log" | tail -n 1)"
assert_contains "$order" "/cancel" "after the place in the queue was given back"
assert_eq "" "$(find "$FAKE_GH_STATE/refs" -type f)" "no ref of the queue is left"
assert_eq "" "$(git --git-dir="$work/origin.git" for-each-ref 'refs/heads/codex/train-*' --format='%(refname)' | grep 781 || true)" "nor the release branch"

early_ship early-cancel-refused "$red_jobs"
answer GET "actions/jobs/42/logs" 1 "a log"
answer POST "actions/runs/891/cancel" 1 "!HTTP 500"
(cd "$work/runner" && early_env 2 bash "$repository_root/.github/ship/queue.sh" enter >/dev/null)
status=0
early_step 2 >/dev/null || status=$?
assert_eq 1 "$status" "(a second red ship)"
status=0
leave_queue 2 >/dev/null || status=$?
assert_eq "0 " "$status $(find "$FAKE_GH_STATE/refs" -type f)" "a cancel GitHub refuses keeps no place in the queue and fails no step"

early_ship early-no-log "$red_jobs"
answer GET "actions/jobs/42/logs" 1 "!HTTP 404"
status=0
out="$(tries=20 early_step 3)" || status=$?
assert_contains "$out" "validate result unknown" "a failed job whose log cannot be read stops nobody early"
assert_eq 6 "$(calls '^GET .*actions/jobs/42/logs')" "and is asked for at three looks only (each with and without gh's option for colour codes)"
early_ship early-second-log "$(printf '%s\n' "$running" "$(job 42 "backend (unit-2)" completed failure)" "$(job 45 ops completed failure)" | jobs_of)"
answer GET "actions/jobs/42/logs" 1 "!HTTP 404"
answer GET "actions/jobs/45/logs" 1 "a log"
status=0
out="$(early_step 7)" || status=$?
assert_contains "$out" "failed job: backend (unit-2)
failed job: ops
validate: the rest" "the next failed job's log will do then, and both are named"

# Green is the run's own word: whatever its jobs said before.
early_ship early-green "$going_jobs"
( sleep 1; echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/891" ) &
status=0
out="$(tries=2000 early_step 4)" || status=$?
wait
assert_eq "0 validate=0 (success)" "$status $(tail -n 1 <<<"$out")" "a run whose optional job failed is waited for and green"
early_ship early-api-down "!HTTP 502"
answer GET "actions/runs/891/jobs?per_page=100" 2 '{}'
( sleep 1; echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/891" ) &
status=0
out="$(tries=2000 early_step 5)" || status=$?
wait
assert_eq "0 validate=0 (success)" "$status $(tail -n 1 <<<"$out")" "a failed or empty answer about the jobs is no failure"
# A failed job of a run that ended green all the same (it cannot happen, the run decides): the run is asked, not the list.
early_ship early-ended "$(printf '%s\n' "$(job 43 ops completed failure)" "$(job 44 gate completed success)" | jobs_of)"
echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/891"
status=0
early_step 6 >/dev/null || status=$?
assert_eq 0 "$status" "the conclusion of an ended run decides"

# The branch's own Validate (a dry run waits for it) was not started by the ship: it is waited for to its end.
fresh_gh early-branch
answer GET "actions/runs?branch=codex/early&head_sha=$early&per_page=10" 1 '{"workflow_runs":[{"id":891,"name":"Validate"}]}'
echo "in_progress 1 Validate" > "$FAKE_GH_STATE/runs/891"
answer GET "actions/runs/891/jobs?per_page=100" 1 "$red_jobs"
answer GET "actions/jobs/42/logs" 1 "a log"
status=0
out="$(SHIP_VALIDATE_WAIT_TRIES=6 step validate "$early" codex/early)" || status=$?
assert_contains "$out" "validate result unknown" "a run the ship did not start is waited for as before"
assert_eq 0 "$(calls '/jobs')" "and its jobs are not read"

# --- validate --------------------------------------------------------------------------------------------------------------
sha="0123456789abcdef0123456789abcdef01234567"
filtered="actions/runs?branch=codex/topic&head_sha=$sha&per_page=10"
fresh_gh validate-ok
answer GET "$filtered" 1 '{"workflow_runs":[{"id":900,"name":"Validate"}]}'
echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/900"
out="$(step validate "$sha" codex/topic)"
assert_contains "$out" "validate run: 900" "the commit's Validate run is found"
assert_contains "$out" "validate=0 (success)" "a green run passes, as ship.sh's result line says"

fresh_gh validate-wait
answer GET "$filtered" 1 '{"workflow_runs":[{"id":901,"name":"Validate"}]}'
echo "in_progress 1 Validate" > "$FAKE_GH_STATE/runs/901"
( sleep 1; echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/901" ) &
out="$(SHIP_VALIDATE_POLL_SECONDS=0.2 step validate "$sha" codex/topic)"
wait
assert_contains "$out" "validate=0 (success)" "a running Validate is waited for"

fresh_gh validate-red
answer GET "$filtered" 1 '{"workflow_runs":[{"id":902,"name":"Validate"}]}'
echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/902"
echo failure > "$FAKE_GH_STATE/runs/902.conclusion"
answer GET "actions/runs/902/jobs?per_page=100" 1 '{"jobs":[{"name":"web","conclusion":"failure"},{"name":"ops","conclusion":"success"}]}'
status=0
out="$(step validate "$sha" codex/topic)" || status=$?
assert_eq 1 "$status" "a red Validate stops the ship"
assert_contains "$out" "validate=1 (failure)" "with ship.sh's result line"
assert_contains "$out" "failed job: web" "and the failed job by name"
assert_not_contains "$out" "failed job: ops" "but not the jobs that passed"

fresh_gh validate-fallback
answer GET "$filtered" 1 '{"workflow_runs":[]}'
answer GET "actions/runs?per_page=50" 1 "{\"workflow_runs\":[{\"id\":903,\"name\":\"Validate\",\"head_sha\":\"$sha\",\"head_branch\":\"codex/other\"},{\"id\":904,\"name\":\"Deploy\",\"head_sha\":\"$sha\",\"head_branch\":\"codex/topic\"},{\"id\":905,\"name\":\"Validate\",\"head_sha\":\"$sha\",\"head_branch\":\"codex/topic\"}]}"
echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/905"
out="$(step validate "$sha" codex/topic)"
assert_contains "$out" "validate run: 905" "a lagging filtered list falls back to the full list, same commit, branch and workflow"

fresh_gh validate-none
answer GET "$filtered" 1 '{"workflow_runs":[]}'
answer GET "actions/runs?per_page=50" 1 '{"workflow_runs":[]}'
status=0
out="$(SHIP_VALIDATE_FIND_TRIES=2 step validate "$sha" codex/topic)" || status=$?
assert_eq "1 validate run not found" "$status $out" "no Validate run stops the ship"
status=0
out="$(step validate "$sha" 'codex/../main')" || status=$?
assert_eq "1 validate result unknown: bad sha or branch" "$status $out" "a bad branch is never put into an API call"

# --- deploy-wait -----------------------------------------------------------------------------------------------------------
runs="actions/workflows/deploy.yml/runs?branch=main&per_page=30"
deploy_run() { printf '{"workflow_runs":[{"id":699,"head_sha":"%s","status":"completed","conclusion":"failure","run_attempt":1},{"id":700,"head_sha":"%s","status":"%s","conclusion":%s,"run_attempt":%s}]}' "$(printf 'f%.0s' {1..40})" "$sha" "$1" "$2" "$3"; }
ssh_failed='{"jobs":[{"steps":[{"name":"Set up job","conclusion":"success"},{"name":"SSH never connected","conclusion":"failure"}]}]}'
reruns() { grep -c '^POST .*rerun-failed-jobs' "$FAKE_GH_STATE/calls.log" || true; }

fresh_gh deploy-ok
answer GET "$runs" 1 "$(deploy_run in_progress null 1)"
answer GET "$runs" 2 "$(deploy_run completed '"success"' 1)"
out="$(step deploy-wait "$sha")"
assert_eq "deploy: run 700 succeeded" "$out" "the commit's Deploy run is waited for (another commit's failed run is not its)"

fresh_gh deploy-rerun
answer GET "$runs" 1 "$(deploy_run completed '"failure"' 1)"
answer GET "$runs" 2 "$(deploy_run completed '"failure"' 1)"
answer GET "$runs" 3 "$(deploy_run in_progress null 2)"
answer GET "$runs" 4 "$(deploy_run completed '"success"' 2)"
answer GET "actions/runs/700/attempts/1/jobs?per_page=100" 1 "$ssh_failed"
out="$(step deploy-wait "$sha")"
assert_contains "$out" "deploy rerun: run 700 requested (the SSH connection to the server never got through; nothing ran there)" "a Deploy whose SSH never connected is rerun"
assert_contains "$out" "deploy: run 700 succeeded" "and its rerun is waited for"
assert_eq 1 "$(reruns)" "once"

fresh_gh deploy-twice
answer GET "$runs" 1 "$(deploy_run completed '"failure"' 1)"
answer GET "$runs" 2 "$(deploy_run completed '"failure"' 2)"
answer GET "actions/runs/700/attempts/1/jobs?per_page=100" 1 "$ssh_failed"
answer GET "actions/runs/700/attempts/2/jobs?per_page=100" 1 "$ssh_failed"
status=0
out="$(step deploy-wait "$sha")" || status=$?
assert_eq 1 "$status" "a rerun that fails again stops the ship"
assert_contains "$out" "deploy rerun: run 700 failed again (attempt 2); not rerun again" "with ship.sh's line"
assert_contains "$out" "not live yet: deploy run 700 failed" "and is not called live"
assert_eq 1 "$(reruns)" "never a second rerun"

fresh_gh deploy-other
answer GET "$runs" 1 "$(deploy_run completed '"failure"' 1)"
answer GET "actions/runs/700/attempts/1/jobs?per_page=100" 1 '{"jobs":[{"steps":[{"name":"SSH never connected","conclusion":"success"},{"name":"Deploy","conclusion":"failure"}]}]}'
status=0
out="$(step deploy-wait "$sha")" || status=$?
assert_eq 1 "$status" "any other Deploy failure stops the ship"
assert_contains "$out" "deploy failed: run 700 is not an SSH connection failure; not rerun" "and is never rerun"
assert_eq 0 "$(reruns)" "no rerun asked"

fresh_gh deploy-none
answer GET "$runs" 1 '{"workflow_runs":[]}'
status=0
out="$(SHIP_DEPLOY_WAIT_TRIES=2 step deploy-wait "$sha")" || status=$?
assert_eq 1 "$status" "no Deploy run is not live"
assert_contains "$out" "not live yet: no finished Deploy run that carries $sha" "and says so"

# Deploy's own concurrency cancels a waiting run when a later main commit queues behind it: superseded, not failed, when the
# newer run's commit carries this one.
shipped="$(remote main)"
git checkout --quiet main
git reset --quiet --hard "$shipped"
commit next.txt "next" "the next ship"
git push --quiet origin main
next="$(git rev-parse HEAD)"
two_runs() { printf '{"workflow_runs":[{"id":701,"head_sha":"%s","status":"%s","conclusion":%s,"run_attempt":1},{"id":700,"head_sha":"%s","status":"completed","conclusion":"cancelled","run_attempt":1}]}' "$1" "$2" "$3" "$shipped"; }
fresh_gh deploy-superseded
answer GET "$runs" 1 "$(two_runs "$next" in_progress null)"
answer GET "$runs" 2 "$(two_runs "$next" completed '"success"')"
out="$(step deploy-wait "$shipped")"
assert_contains "$out" "deploy superseded: run 701 deploys ${next:0:12}, which carries ${shipped:0:12}" "a cancelled Deploy replaced by one that carries the commit is superseded"
assert_contains "$out" "deploy: run 701 succeeded" "and the newer run is followed"
# GitHub names a Deploy run after main's head when Validate ended, not after the commit it deploys: when the next ship pushed
# main first, no run names this commit (21 Dec 2026, "not live yet ... after 60 min" while live). A run whose commit carries it
# counts; the newest decides once it ended.
fresh_gh deploy-unnamed
answer GET "$runs" 1 "{\"workflow_runs\":[{\"id\":702,\"head_sha\":\"$next\",\"status\":\"in_progress\",\"conclusion\":null,\"run_attempt\":1},{\"id\":701,\"head_sha\":\"$next\",\"status\":\"completed\",\"conclusion\":\"success\",\"run_attempt\":1}]}"
answer GET "$runs" 2 "{\"workflow_runs\":[{\"id\":702,\"head_sha\":\"$next\",\"status\":\"completed\",\"conclusion\":\"success\",\"run_attempt\":1},{\"id\":701,\"head_sha\":\"$next\",\"status\":\"completed\",\"conclusion\":\"success\",\"run_attempt\":1}]}"
out="$(step deploy-wait "$shipped")"
assert_contains "$out" "deploy superseded: run 702 deploys ${next:0:12}, which carries ${shipped:0:12}" "a commit no Deploy run names is carried by a later main commit's run"
assert_contains "$out" "deploy: run 702 succeeded" "the newest such run decides once it ended"
assert_eq 2 "$(cat "$FAKE_GH_STATE/answers/"*.count)" "(it waited for the newest run, not the older one that ended first)"
fresh_gh deploy-older-ok
answer GET "$runs" 1 "{\"workflow_runs\":[{\"id\":702,\"head_sha\":\"$next\",\"status\":\"completed\",\"conclusion\":\"failure\",\"run_attempt\":1},{\"id\":701,\"head_sha\":\"$shipped\",\"status\":\"completed\",\"conclusion\":\"success\",\"run_attempt\":1}]}"
out="$(step deploy-wait "$shipped")"
assert_contains "$out" "deploy: run 701 succeeded (the newer run 702 ended failure)" "an older run that deployed the commit counts when a newer one failed (the live check reads the images)"
# Two ships in a row: the first one's Deploy run (703) carries the second one's commit as head_sha, because main had moved. Its
# title names the commit it deploys, so the second ship waits for its own run (704) and the first one finds 703.
fresh_gh deploy-titled
titled() { printf '{"id":%s,"head_sha":"%s","display_title":"Deploy %s","status":"completed","conclusion":"success","run_attempt":1}' "$1" "$next" "$2"; }
answer GET "$runs" 1 "{\"workflow_runs\":[$(titled 703 "$shipped")]}"
answer GET "$runs" 2 "{\"workflow_runs\":[$(titled 704 "$next"),$(titled 703 "$shipped")]}"
out="$(step deploy-wait "$next")"
assert_eq "deploy: run 704 succeeded" "$out" "a run of the commit before is not taken for this commit's, although GitHub names it so"
fresh_gh deploy-titled-first
answer GET "$runs" 1 "{\"workflow_runs\":[$(titled 703 "$shipped")]}"
out="$(step deploy-wait "$shipped")"
assert_eq "deploy: run 703 succeeded" "$out" "and the commit before finds it as its own"
# shellcheck disable=SC2016 # the literal expression of the workflow
assert_eq 'run-name: Deploy ${{ github.event.workflow_run.head_sha }}' "$(grep '^run-name:' "$repository_root/.github/workflows/deploy.yml")" \
  "deploy.yml titles its run with the commit it deploys"
# A ship a train took along leaves the SSH rerun to the train's own run and waits for it.
fresh_gh deploy-carried
answer GET "$runs" 1 "$(deploy_run completed '"failure"' 1)"
answer GET "$runs" 2 "$(deploy_run completed '"failure"' 1)"
answer GET "$runs" 3 "$(deploy_run completed '"success"' 2)"
answer GET "actions/runs/700/attempts/1/jobs?per_page=100" 1 "$ssh_failed"
out="$(SHIP_DEPLOY_RERUN=0 step deploy-wait "$sha")"
assert_contains "$out" "deploy rerun: run 700 left to the ship whose train took this commit along" "a ship taken along does not rerun the train's Deploy"
assert_contains "$out" "deploy: run 700 succeeded" "and waits for the train's rerun"
assert_eq 0 "$(reruns)" "(no rerun asked)"
fresh_gh deploy-cancelled
answer GET "$runs" 1 "$(two_runs "$moved_main" completed '"success"')"
status=0
out="$(step deploy-wait "$shipped")" || status=$?
assert_eq 1 "$status" "a cancelled Deploy that no newer run carries stops the ship"
assert_contains "$out" "deploy cancelled: run 700; no newer Deploy run carries ${shipped:0:12}" "and says so"
assert_contains "$out" "not live yet: deploy run 700 was cancelled" "it is not called live"

# --- where the secrets are ------------------------------------------------------------------------------------------------
# A push runs the workflow file of the pushed commit, any branch's: only jobs in the environment "ship" (open to main alone)
# name a secret, and the ship job runs only for a dispatch on main. Read as text: no YAML library on the runner.
jobs="$(python3 - "$repository_root" <<'PY'
import os, re, sys
root = sys.argv[1]
for path in (".github/workflows/ship.yml", ".github/workflows/live-check.yml"):
    with open(os.path.join(root, path), encoding="utf-8") as f:
        text = f.read()
    body = text.split("\njobs:\n", 1)[1]
    for name, block in re.findall(r"^  ([a-z][a-z0-9_-]*):\n((?:    .*\n|\s*\n)*)", body, re.M):
        secrets = "secrets." in block
        env = re.search(r"^    environment: (\S+)$", block, re.M)
        cond = re.search(r"^    if: (.+)$", block, re.M)
        print(os.path.basename(path), name, "secrets" if secrets else "no-secrets", env.group(1) if env else "-", cond.group(1) if cond else "-")
PY
)"
assert_contains "$jobs" "ship.yml forward no-secrets - github.event_name == 'push'" "the job a ship/<topic> push runs holds no secret"
assert_contains "$jobs" "ship.yml ship secrets ship github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main'" \
  "the ship job runs in the environment ship, for a dispatch on main only"
assert_contains "$jobs" "live-check.yml check secrets ship github.ref == 'refs/heads/main'" "the live check too"
assert_eq "" "$(grep -E ' secrets [^s]| secrets ship [^g]' <<<"$jobs" || true)" "no other job names a secret"
# step <name>: the lines of that ship.yml step, up to the next one.
step_block() { awk -v name="      - name: $1" '$0 == name { on = 1; print; next } on && /^      - name: / { exit } on { print }' "$repository_root/.github/workflows/ship.yml"; }
assert_eq "" "$(step_block Request | grep -F 'secrets.' | grep -vF "!= ''" || true)" "the Request step sees only whether each secret is set"
assert_contains "$(step_block "Queue for main")" "if: steps.request.outputs.dry_run != 'true'" "a dry run does not queue, so it never holds up a real ship"
assert_contains "$(step_block "Queue for main")" "SHIP_QUEUE_DEADLINE: \${{ steps.request.outputs.queue_deadline }}" "the queue ends in the run's time budget"
# shellcheck disable=SC2016 # the literal script text of the step
assert_contains "$(step_block "Queue for main")" 'bash .github/ship/train.sh wait "$SHA" "$BRANCH"' "the queue step ships as a train, taken along or alone"
assert_contains "$(step_block "Queue for main")" "SHIP_TRAIN: \${{ steps.request.outputs.train }}" "the dispatch input train=false ships alone"
for name in "Merge a moved main" "Push main"; do
  assert_contains "$(step_block "$name")" "steps.queue.outputs.mode == 'alone'" "$name runs only for a ship alone (or a dry run)"
done
assert_contains "$(step_block "Validate the release")" "if: steps.queue.outputs.mode == 'alone'" "a ship alone is validated in full"
# shellcheck disable=SC2016 # the literal script text of the step
assert_contains "$(step_block "Validate the release")" 'validate-release "$SHA" "$BRANCH_SHA" "$BRANCH"' "on a release branch, and the branch's own Validate ends"
assert_contains "$(step_block "Validate the release")" "SHA: \${{ steps.merge.outputs.sha }}" "the very commit that Push main pushes"
assert_contains "$(step_block "Leave the queue")" "if: always()" "a red ship gives its place back"
assert_contains "$(step_block "Leave the queue")" "SHIP_CANCEL_TOKEN: \${{ secrets.SHIP_TOKEN }}" "with the token that may cancel its run"
assert_contains "$(tr '\n' ' ' <<<"$(step_block "Leave the queue")")" "queue.sh leave           bash .github/ship/train.sh drop" "the lock first, then the run"
assert_contains "$(step_block "Push main")" "SHA: \${{ steps.merge.outputs.sha }}" "(this one)"
assert_contains "$(step_block "Validate")" "if: steps.request.outputs.dry_run == 'true'" "the branch's own Validate, without the heavy checks, is enough only for a dry run"
assert_contains "$(step_block "Wait for Deploy")" "SHA: \${{ steps.queue.outputs.sha || steps.merge.outputs.sha }}" "Deploy is awaited for the train commit or the branch's"
assert_contains "$(step_block "Wait for Deploy")" "SHIP_DEPLOY_RERUN: \${{ steps.queue.outputs.mode == 'carried' && '0' || '1' }}" "a ship taken along leaves the rerun to the train"
assert_contains "$(step_block "Live")" "expect-sha: \${{ steps.queue.outputs.sha || steps.merge.outputs.sha }}" "the live check waits for the same commit"
# A runner that never reaches the server's port 22 (21 Dec 2026): the Live step knows whether Deploy verified the release, and
# only then may an unreachable read-only check end "live (deploy verified; ...)".
assert_contains "$(step_block "Wait for Deploy")" "id: deploy" "the Deploy wait has an id the Live step reads"
assert_contains "$(step_block "Live")" "deploy-verified: \${{ steps.deploy.outcome == 'success' }}" "the Live step passes whether Deploy succeeded"
assert_eq "" "$(step_block "Live (dry run, read only)" | grep -F 'deploy-verified' || true)" "a dry run never claims a verified deploy"
action_file="$repository_root/.github/actions/live-check/action.yml"
# shellcheck disable=SC2016 # the literal script text of the action
assert_contains "$(cat "$action_file")" 'if [[ -n "$EXPECT" && "$VERIFIED" == true ]]; then' "the action adds --deploy-verified only for the input true"
assert_contains "$(sed -n '/^  deploy-verified:/,/^  [a-z]/p' "$action_file")" 'default: "false"' "and the input is false unless set"

finish "ship actions refs"
