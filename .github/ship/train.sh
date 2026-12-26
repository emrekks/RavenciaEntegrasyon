#!/usr/bin/env bash
# The train of the Ship workflow (.github/workflows/ship.yml): ships that wait in the queue together are validated once, pushed
# to main once and deployed once, instead of one Validate (two when main moved) and one Deploy each.
#   train.sh wait <sha> <branch>   after `queue.sh enter`: waits for this ship's turn (queue.sh), then ships it as the train,
#                                  as a ship a train took along, or alone; writes mode (train | carried | alone) to
#                                  $GITHUB_OUTPUT, and sha (the commit now on main) for a train or a ship taken along. Alone,
#                                  the workflow's next steps merge a moved main, validate and push as before.
#   train.sh drop                  after `queue.sh leave`: removes the release branch of a ship that went alone (ship-actions.sh,
#                                  validate_release) and cancels what is left of its Validate when that was red early; the same for the
#                                  train branch of a wait that was cut short (a cancelled run). Nothing to do after a train that ended itself.
# While it waits a ship offers itself (the mark ship-train/<ticket>/want/<sha>/<topic>) and watches two things every
# SHIP_TRAIN_CHECK_SECONDS (60), at most once per look at the queue (queue.sh, 120 to 480): its own branch Validate (red: it stops,
# so it never rides in a train; it does not wait for a green one, the train validates it) and its marks
# (pushed/<sha>: a train took it to main; solo/<reason>: a train disbanded, it ships alone and is never taken along again).
# The ship that gets the lock takes the other waiting ships along (oldest first, at most SHIP_TRAIN_MAX, 10): those that
# offer themselves, are not alone (solo) and whose branch Validate is green, running or not found yet (red ones are left
# behind). One commit with origin/main and every ship's commit as parents (the tree of merging them in turn, git merge-tree:
# nothing is checked out) goes to codex/train-<time>-<run>-<round> and is validated once. While that runs a ship whose own Validate turns
# red, or that stopped (its offer is gone), is dropped and the train is built again without it. A ship whose commit conflicts
# is dropped and ships alone; so is one whose merge gives a workflow file a content of its own (new_workflow: GitHub would refuse the
# whole train branch for it). A train is red as soon as one job of its Validate failed for good (ship-actions.sh, validate_look); the
# rest of that run is cancelled. A red train drops the ships whose own Validate is red and goes again; when none is red, the train
# disbands. Green: main is pushed once (only when main is its ancestor, never forced) and every ship taken along gets
# pushed/<train sha>; each then prints "pushed (train: ...)" and waits for the Deploy and the live images of that commit
# itself, without another Validate. A branch Validate of these ships that still waits or runs is cancelled (cancel_shipped). Main moved outside ship, a lost lock or a failed push disbands the train and stops this
# ship, as without a train; no time for another round (SHIP_TRAIN_DEADLINE) disbands it too. This ship's own conflict with
# main or its own red Validate stops it and releases the others, who wait for the lock again and may go in the next train. When its own
# merge with main gives a workflow file a new content it releases them too and goes on alone, still holding the lock: GitHub's answer to
# the push of that merge then decides (ship-actions.sh merge).
# The marks are refs like the queue's: they point at main's commit (never at a shipped one) and are removed by queue.sh leave.
# SHIP_TRAIN=0 (the dispatch input train=false): this ship neither offers itself nor takes anyone along.
# The repository is public: only states, shas, counts and branch names are printed (common.sh).
set -u
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=.github/ship/queue.sh
source "$here/queue.sh"
# shellcheck source=.github/ship/ship-actions.sh
source "$here/ship-actions.sh"

train_on="${SHIP_TRAIN:-1}"
[[ "$train_on" == 1 || "$train_on" == true ]] && train_on=1 || train_on=0
train_max="${SHIP_TRAIN_MAX:-10}"
[[ "$train_max" =~ ^[0-9]{1,2}$ ]] || train_max=10
check_every="${SHIP_TRAIN_CHECK_SECONDS:-60}"
check_every="${check_every%.*}"
train_poll="${SHIP_TRAIN_POLL_SECONDS:-$validate_poll}"
train_deadline="${SHIP_TRAIN_DEADLINE:-}"

# This ship (names no queue.sh function uses for a local: its wait calls queue_wait_hook from inside).
ship_sha="" ship_branch="" own_ticket="" main_sha=""
solo="" said_solo="" carried_sha="" own_green="" hook_last=0
# The ships taken along, by index: ticket, commit, branch, boarded (marked), dropped.
m_ticket=() m_sha=() m_branch=() m_boarded=() included=()
names="" train_branch="" train_vid=""
# "<sha> <branch>" of the train branch while it exists, for `drop` in a later step.
train_file="$ticket_file.train"
# Validate runs already found (key "<sha> <branch>") and final states.
declare -A vrun=() vfinal=()

reason_text() {
  case "$1" in
    conflict) echo "merging it conflicts" ;;
    workflow) echo "merging it changes a workflow file the ship token may not push" ;;
    validate) echo "the train failed Validate" ;;
    red-branch) echo "its own Validate is red" ;;
    main-moved) echo "main moved outside ship" ;;
    push-failed) echo "the push to main failed" ;;
    lock-lost) echo "lost the ship lock" ;;
    no-time) echo "no time for another train round" ;;
    *) echo "the train stopped" ;;
  esac
}

# marks [<ticket>]: the train marks, "<ticket>/<name>" (all) or "<name>" (one ticket's).
marks() {
  local body prefix="$train_prefix/${1:+$1/}"
  body="$(ship_api "repos/$(ship_repo)/git/matching-refs/$prefix" --jq '.[].ref')" || return 1
  sed -n "s#^refs/$prefix##p" <<<"$body"
}
mark() { make_ref "$train_prefix/$1/$2" "$main_sha"; }
unmark() { drop_ref "$train_prefix/$1/$2"; }

# validate_state <sha> <branch>: sets vstate to green, red, running or missing (no Validate run found yet); status 1 without
# an answer (vstate unknown). Called directly, never in $(...), so the runs it found and the final states are kept.
vstate=""
validate_state() {
  local key="$1 $2" id conclusion
  vstate=unknown
  [[ -n "${vfinal[$key]:-}" ]] && { vstate="${vfinal[$key]}"; return 0; }
  id="${vrun[$key]:-}"
  if [[ -z "$id" ]]; then
    id="$(validate_run_id "$1" "$2")" || { vstate=missing; return 0; }
    vrun[$key]="$id"
  fi
  conclusion="$(run_conclusion "$id")" || return 1
  if [[ -z "$conclusion" ]]; then vstate=running; return 0; fi
  if [[ "$conclusion" == success ]]; then vfinal[$key]=green; else vfinal[$key]=red; fi
  vstate="${vfinal[$key]}"
}

# Called by queue.sh's wait on every pass (it looks every SHIP_TRAIN_CHECK_SECONDS): 11 when a train took this ship to main,
# 10 when its own Validate is red. With "now" (the wait is over) it looks whatever the time of the last look, and
# also whether main carries this ship's commit already (12, said by on_main): a train whose mark could not be written took it there.
queue_wait_hook() {
  local now list line
  now="$(date +%s)"
  [[ "${1:-}" == now ]] || ((now - hook_last >= check_every)) || return 0
  hook_last="$now"
  if [[ "$train_on" == 1 ]] && list="$(marks "$own_ticket")"; then
    line="$(grep -m1 '^pushed/' <<<"$list")"
    if valid_sha "${line#pushed/}"; then carried_sha="${line#pushed/}"; return 11; fi
    line="$(grep -m1 '^solo/' <<<"$list")"
    if [[ -n "$line" && -z "$said_solo" ]]; then
      solo=1 said_solo=1
      say "train disbanded ($(reason_text "${line#solo/}")): shipping alone"
    fi
  fi
  if [[ "${1:-}" == now ]] && on_main; then return 12; fi
  if [[ -z "$own_green" ]]; then
    validate_state "$ship_sha" "$ship_branch" || return 0
    case "$vstate" in
      green) own_green=1 ;;
      red) return 10 ;;
    esac
  fi
  return 0
}

# carried <train sha>: a train took this ship's commit to main.
carried() {
  local train_sha="$1" subject list
  git fetch -q origin main
  if ! git merge-base --is-ancestor "$train_sha" origin/main 2>/dev/null; then
    say "not pushed: the train commit $train_sha is not on main"
    return 1
  fi
  subject="$(git log -1 --format=%s "$train_sha")"
  list="${subject#Ship train: }"
  [[ "$subject" == "Ship train: "* && ${#list} -le 2400 && "$list" =~ ^[A-Za-z0-9\ ._/-]+$ ]] || list="(branch names withheld)"
  say "train: ${list%% *} took this commit along"
  say "sha=$train_sha"
  say "pushed (train: $list)"
  out_kv mode carried
  out_kv sha "$train_sha"
}

# drop_member <index> <reason code> <text>: it rides no more and ships alone.
drop_member() {
  mark "${m_ticket[$1]}" "solo/$2"
  unmark "${m_ticket[$1]}" "boarded/$own_ticket"
  say "train: ${m_branch[$1]} dropped ($3): it ships alone"
  m_ticket[$1]=""
}

# forget_member <index>: it stopped (its offer is gone); nothing to tell it.
forget_member() {
  say "train: ${m_branch[$1]} stopped; the train goes on without it"
  m_ticket[$1]=""
}

# disband <reason code> <text>: every ship taken along ships alone.
disband() {
  local i
  for i in "${!m_ticket[@]}"; do
    [[ -n "${m_ticket[$i]}" && -n "${m_boarded[$i]:-}" ]] || continue
    mark "${m_ticket[$i]}" "solo/$1"
    unmark "${m_ticket[$i]}" "boarded/$own_ticket"
  done
  drop_train_branch
  say "train disbanded ($2): every ship goes on alone"
}

# release [<why>]: the ships taken along wait for the lock again and may go in the next train: this ship stops, or it goes on alone.
release() {
  local i list="" why="${1:-this ship stops}"
  for i in "${!m_ticket[@]}"; do
    [[ -n "${m_ticket[$i]}" && -n "${m_boarded[$i]:-}" ]] || continue
    unmark "${m_ticket[$i]}" "boarded/$own_ticket"
    list+=" ${m_branch[$i]}"
  done
  drop_train_branch
  [[ -z "$list" ]] || say "train: released$list ($why; they wait for the lock again)"
}

# cancel_run <run id>: as the owner (SHIP_CANCEL_TOKEN).
cancel_run() { GH_TOKEN="$SHIP_CANCEL_TOKEN" ship_api -X POST "repos/$(ship_repo)/actions/runs/$1/cancel" >/dev/null 2>&1; }

# cancel_shipped <sha> <branch>: the commit is on main, inside a train that passed Validate; its own branch Validate, when it still
# waits or runs, answers nothing any more and only holds runners the next ship waits for. The run is the one of that sha: a later
# push to the branch has a run of its own, which stays. Never fails: nothing depends on it.
cancel_shipped() {
  [[ -n "${SHIP_CANCEL_TOKEN:-}" ]] || return 0
  validate_state "$1" "$2" && [[ "$vstate" == running ]] || return 0
  cancel_run "${vrun[$1 $2]}" && echo "train: $2 is on main; its own validate run ${vrun[$1 $2]} cancelled"
  return 0
}

# The train branch goes when the train ends; a Validate still running on it is cancelled (SHIP_CANCEL_TOKEN, the owner's
# token: the workflow's own may only read Actions), so it holds no runner. A train dropped right after its push has no
# run yet (GitHub makes it a few seconds later, and deleting the branch does not stop it): it is looked for four times,
# SHIP_TRAIN_FIND_AGAIN_SECONDS (5) apart. A branch that could not be deleted stays recorded for `drop`, which tries once more.
# Reads train_sha and train_branch of its caller.
drop_train_branch() {
  local n
  [[ -n "$train_branch" ]] || return 0
  if [[ -z "$train_vid" && -n "${SHIP_CANCEL_TOKEN:-}" ]]; then
    for ((n = 0; n < 4; n++)); do
      ((n == 0)) || sleep "${SHIP_TRAIN_FIND_AGAIN_SECONDS:-5}"
      train_vid="$(validate_run_id "$train_sha" "$train_branch")" && break
      train_vid=""
    done
  fi
  if [[ -n "$train_vid" && -n "${SHIP_CANCEL_TOKEN:-}" ]] && [[ -z "$(run_conclusion "$train_vid" 2>/dev/null)" ]]; then
    cancel_run "$train_vid" && echo "train: validate run $train_vid cancelled"
  fi
  if git push -q origin --delete "$train_branch" 2>/dev/null; then
    rm -f "$train_file"
  fi
  train_branch="" train_vid=""
}

# drop: the train branch a cut-short wait recorded. Never fails: the ship's next steps do not depend on it.
cmd_drop() {
  local train_sha=""
  [[ -f "$train_file" ]] || return 0
  read -r train_sha train_branch < "$train_file"
  if valid_sha "$train_sha" && [[ "$train_branch" == codex/train-* ]] && valid_topic "${train_branch#codex/}"; then drop_train_branch; fi
  return 0
}

# The candidates behind this ship: other live tickets that offer themselves, oldest first.
collect() {
  local all others other line want msha topic
  # The marks before the tickets: every mark seen then has its ticket in the list (a ship takes its ticket first).
  all="$(marks)" || return 1
  others="$(live_others "$queue_prefix" "$own_ticket")" || return 1
  # Marks whose ticket left (a run that was killed before queue.sh leave) are removed.
  while IFS= read -r line; do
    [[ -n "$line" ]] || continue
    other="${line%%/*}"
    [[ "$other" == "$own_ticket" ]] || grep -qxF "$other" <<<"$others" || drop_ref "$train_prefix/$line"
  done <<<"$all"
  while IFS= read -r other; do
    [[ -n "$other" ]] || continue
    ((${#m_ticket[@]} < train_max)) || break
    local_ticket "$other" && continue
    grep -qE "^$other/(solo|pushed)/" <<<"$all" && continue
    line="$(grep -m1 "^$other/want/" <<<"$all")" || continue
    want="${line#"$other"/want/}"
    msha="${want%%/*}" topic="${want#*/}"
    if ! valid_sha "$msha" || ! valid_topic "$topic"; then continue; fi
    git fetch -q origin "+refs/heads/codex/$topic:refs/remotes/origin/codex/$topic" 2>/dev/null
    git cat-file -e "$msha^{commit}" 2>/dev/null || { echo "train: codex/$topic left behind: its commit is not on its branch"; continue; }
    git merge-base --is-ancestor "$msha" origin/main && continue
    validate_state "$msha" "codex/$topic"
    [[ "$vstate" == red ]] && { echo "train: codex/$topic left behind: its Validate is red"; continue; }
    m_ticket+=("$other") m_sha+=("$msha") m_branch+=("codex/$topic") m_boarded+=("")
  done <<<"$others"
}

# new_workflow <tree before> <tree after> <sha> <tip>: 0 when merging <sha> gave a file under .github/workflows a content (or mode) that
# neither <sha> nor main's tip has; prints its name. The ship token may not push such a content, while one that a commit already on
# GitHub holds passes, a deletion too (then <sha> has no such file either). A file an earlier ship changed is the same before and after.
new_workflow() {
  local file entry
  while IFS= read -r -d '' file; do
    entry="$(git ls-tree "$2" -- "$file")"
    [[ "$entry" == "$(git ls-tree "$3" -- "$file")" || "$entry" == "$(git ls-tree "$4" -- "$file")" ]] && continue
    printf '%s' "$file"
    return 0
  done < <(git diff-tree -r -z --name-only --no-renames "$1" "$2" -- .github/workflows)
  return 1
}

# merge_into <sha> <tip>: merges the commit into the train being built (current, tree, parents); 1 on a conflict (files names them),
# 2 when a workflow file gets a new content (files names it). The train is unchanged then.
current="" tree="" parents=() files=""
merge_into() {
  local out
  git merge-base --is-ancestor "$1" "$current" && return 0
  if ! out="$(git merge-tree --write-tree --name-only --no-messages "$current" "$1" 2>/dev/null)"; then
    files="$(sed 1d <<<"$out" | head -20 | tr '\n' ' ')"
    return 1
  fi
  files="$(new_workflow "$tree" "$(head -n 1 <<<"$out")" "$1" "$2")" && return 2
  tree="$(head -n 1 <<<"$out")"
  current="$(git commit-tree "$tree" -p "$current" -p "$1" -m "train step")" || return 1
  parents+=(-p "$1")
}

# watch_members: 3 when this ship's own Validate is red, 2 when a ship taken along stopped or turned red (dropped), else 0.
watch_members() {
  local i all changed=""
  validate_state "$ship_sha" "$ship_branch" && [[ "$vstate" == red ]] && return 3
  all="$(marks)" || all="?"
  for i in "${included[@]}"; do
    [[ -n "${m_ticket[$i]}" ]] || continue
    if [[ "$all" != "?" ]] && ! grep -q "^${m_ticket[$i]}/want/" <<<"$all"; then forget_member "$i"; changed=1; continue; fi
    validate_state "${m_sha[$i]}" "${m_branch[$i]}" || continue
    if [[ "$vstate" == red ]]; then drop_member "$i" red-branch "its own Validate is red"; changed=1; fi
  done
  [[ -z "$changed" ]] || return 2
  return 0
}

# watch_train <sha> <branch>: the train's Validate. 0 green, 4 red (as soon as one job failed for good: validate_look), 3 this ship's
# own Validate red, 2 a ship dropped, 1 unknown.
watch_train() {
  local n last=0 now status every find="${SHIP_VALIDATE_FIND_TRIES:-20}" wait="${SHIP_VALIDATE_WAIT_TRIES:-194}" found=0 began
  began="$(date +%s)"
  # Each check reads every ship on board, so a long train is checked less often (queue.sh, spread); the train's own Validate is not.
  every=$((check_every * $(spread "${#included[@]}")))
  for ((n = 0; n < find + wait; n++)); do
    if [[ -z "$train_vid" ]]; then
      if train_vid="$(validate_run_id "$1" "$2")"; then echo "validate run: $train_vid"; found="$n"
      else train_vid=""; ((n >= find)) && { say "validate run not found"; return 1; }; fi
    fi
    if [[ -n "$train_vid" ]]; then
      validate_look "$train_vid" "$1"
      if [[ "$look_conclusion" == success ]]; then say "validate=0 ($look_conclusion)"; return 0; fi
      if [[ -n "$look_conclusion" ]]; then validate_red "$train_vid" "$look_conclusion"; return 4; fi
    fi
    ((n - found < wait)) || break
    now="$(date +%s)"
    if ((now - last >= every)); then
      last="$now"
      watch_members
      status=$?
      ((status == 0)) || return "$status"
    fi
    validate_pause "$began" "$train_poll"
  done
  say "validate result unknown: no answer from GitHub"
  return 1
}

# bisect: after a red train, waits for the branch Validates of its ships; only they name the guilty one, never the train's own jobs, so a
# train that was red early finds the same one. They can still run then: the longer the train, the less often they are asked about (each
# pass costs a request a ship). 0 when ships whose own Validate is red were dropped or a ship stopped (as in watch_members: a ship that
# saw its own red first is gone, and gets no mark any more), 3 when this ship's own is red, 1 when none is.
bisect() {
  local i n pending all dropped="" every=$((1 + ${#included[@]} / 2))
  for ((n = 0; n < ${SHIP_VALIDATE_WAIT_TRIES:-180}; n += every)); do
    pending=""
    validate_state "$ship_sha" "$ship_branch" || vstate=running
    [[ "$vstate" == red ]] && return 3
    [[ "$vstate" == running ]] && pending=1
    all="$(marks)" || all="?"
    for i in "${included[@]}"; do
      [[ -n "${m_ticket[$i]}" ]] || continue
      if [[ "$all" != "?" ]] && ! grep -q "^${m_ticket[$i]}/want/" <<<"$all"; then forget_member "$i"; dropped=1; continue; fi
      validate_state "${m_sha[$i]}" "${m_branch[$i]}" || vstate=running
      case "$vstate" in
        red) drop_member "$i" red-branch "its own Validate is red"; dropped=1 ;;
        running) pending=1 ;;
      esac
    done
    [[ -n "$dropped" || -z "$pending" ]] && break
    for ((i = 0; i < every; i++)); do sleep "$train_poll"; done
  done
  [[ -n "$dropped" ]]
}

# holder: this ship holds the lock and takes the waiting ships along. 0 when the train reached main, 1 when this ship goes on
# alone (nobody to take along, or the train disbanded), 3 when it stops (its own conflict or red Validate, main moved outside
# ship, a lost lock, a failed push).
holder() {
  local i n tip train_sha status all round=0
  collect || return 1
  ((${#m_ticket[@]})) || return 1
  while true; do
    if [[ "$train_deadline" =~ ^[0-9]+$ ]] && (($(date +%s) > train_deadline)); then
      if [[ -z "$names" ]]; then echo "train: no time left for a train round; shipping alone"; return 1; fi
      disband no-time "no time for another train round"
      return 1
    fi
    round=$((round + 1))
    git fetch -q origin main
    tip="$(git rev-parse origin/main)"
    current="$tip" tree="$(git rev-parse "$tip^{tree}")" parents=() included=()
    status=0
    merge_into "$ship_sha" "$tip" || status=$?
    if ((status == 2)); then
      release "this ship goes on alone"
      say "train: this ship's merge with main changes $files; it goes on alone"
      return 1
    fi
    if ((status != 0)); then
      release
      say "not pushed: merge conflict with main (${files% }); merge it on the branch and ship again, or ship with SHIP_LOCAL=1 ship.sh"
      return 3
    fi
    for i in "${!m_ticket[@]}"; do
      [[ -n "${m_ticket[$i]}" ]] || continue
      status=0
      merge_into "${m_sha[$i]}" "$tip" || status=$?
      if ((status == 2)); then
        drop_member "$i" workflow "merging ${m_sha[$i]:0:12} changes $files, which the ship token may not push"
        continue
      fi
      if ((status != 0)); then drop_member "$i" conflict "merging ${m_sha[$i]:0:12} conflicts"; continue; fi
      included+=("$i")
    done
    if ((${#included[@]} == 0 || ${#parents[@]} == 0)); then
      release "this ship goes on alone"
      echo "train: nobody left to take along; shipping alone"
      return 1
    fi
    names="$ship_branch"
    for i in "${included[@]}"; do
      names+=" ${m_branch[$i]}"
      if [[ -z "${m_boarded[$i]}" ]]; then mark "${m_ticket[$i]}" "boarded/$own_ticket"; m_boarded[i]=1; fi
    done
    say "train: $names"
    if ! train_sha="$(git commit-tree "$tree" -p "$tip" "${parents[@]}" -m "Ship train: $names")"; then
      disband stopped "git commit-tree failed"
      return 1
    fi
    # A name of its own for every run and round: a train rebuilt within the same second must not reuse the dropped one's
    # branch name (a Validate looked up by that branch could be the dropped train's red run; CI hit this on 21 Dec).
    train_branch="codex/train-$(date -u +%Y%m%d%H%M%S)-${GITHUB_RUN_ID:-0}-$round"
    printf '%s %s\n' "$train_sha" "$train_branch" > "$train_file"
    if ! git push -q origin "$train_sha:refs/heads/$train_branch"; then
      train_branch=""
      rm -f "$train_file"
      disband stopped "the train branch could not be pushed"
      return 1
    fi
    say "train: sha=$train_sha branch=$train_branch"
    watch_train "$train_sha" "$train_branch"
    status=$?
    case "$status" in
      0) ;;
      2) drop_train_branch; continue ;;
      3) release; validate "$ship_sha" "$ship_branch"; return 3 ;;
      4)
        drop_train_branch
        bisect
        status=$?
        ((status == 0)) && continue
        if ((status == 3)); then release; validate "$ship_sha" "$ship_branch"; return 3; fi
        disband validate "the train failed Validate"
        return 1
        ;;
      *) disband stopped "the train's Validate gave no result"; return 1 ;;
    esac
    # A ship that stopped while its train was validated is not pushed: the train goes again without it. Without an answer that
    # is unknown: asked again, then the train disbands; it is never pushed on a doubt.
    for ((n = 1; ; n++)); do
      all="$(marks)" && break
      ((n < 5)) || { disband stopped "whether its ships still wait could not be read"; return 1; }
      sleep "$train_poll"
    done
    status=0
    for i in "${included[@]}"; do
      grep -q "^${m_ticket[$i]}/want/" <<<"$all" || { forget_member "$i"; status=1; }
    done
    ((status == 0)) || { drop_train_branch; continue; }
    break
  done
  git fetch -q origin main
  if ! held; then
    disband lock-lost "lost the ship lock"
    say "not pushed: lost the ship lock (another ship took it)"
    return 3
  fi
  if ! git merge-base --is-ancestor origin/main "$train_sha"; then
    disband main-moved "main moved outside ship"
    say "not pushed: main moved outside ship"
    git log --oneline -3 origin/main
    return 3
  fi
  if ! git push -q origin "$train_sha:refs/heads/main"; then
    disband push-failed "the push to main failed"
    say "not pushed"
    return 3
  fi
  for i in "${included[@]}"; do
    # Told first, then its Validate is cancelled: a waiting ship that sees a cancelled Validate without the mark would stop.
    if mark "${m_ticket[$i]}" "pushed/$train_sha"; then cancel_shipped "${m_sha[$i]}" "${m_branch[$i]}"
    else echo "train: ${m_branch[$i]} could not be told (GitHub API); it finds its commit on main"; fi
    unmark "${m_ticket[$i]}" "boarded/$own_ticket"
  done
  cancel_shipped "$ship_sha" "$ship_branch"
  drop_train_branch
  say "sha=$train_sha"
  say "pushed (train: $names)"
  out_kv mode train
  out_kv sha "$train_sha"
  return 0
}

# on_main: main already carries this ship's commit; says so and writes the outputs of a ship taken along.
on_main() {
  git fetch -q origin main
  git merge-base --is-ancestor "$ship_sha" origin/main || return 1
  say "pushed (main already carries $ship_sha)"
  out_kv mode carried
  out_kv sha "$ship_sha"
}

cmd_wait() {
  local status list line
  ship_sha="$1" ship_branch="$2"
  if ! valid_sha "$ship_sha" || ! valid_topic "${ship_branch#codex/}"; then say "not pushed: bad sha or branch"; return 1; fi
  read -r own_ticket main_sha < "$ticket_file" || { say "not pushed: no ship ticket"; return 1; }
  if [[ "$train_on" == 1 ]] && ! mark "$own_ticket" "want/$ship_sha/${ship_branch#codex/}"; then
    echo "train: this ship could not offer itself to a train (GitHub API); it may still take others along"
  fi
  wait_turn
  status=$?
  case "$status" in
    0) ;;
    10)
      # Its own Validate is red; a train that took it to main a moment ago still counts.
      list="$(marks "$own_ticket" 2>/dev/null)" || list=""
      carried_sha="$(sed -n 's#^pushed/##p' <<<"$list" | head -1)"
      valid_sha "$carried_sha" && { carried "$carried_sha"; return; }
      on_main && return 0
      validate "$ship_sha" "$ship_branch"
      return 1
      ;;
    11) carried "$carried_sha"; return ;;
    12) return 0 ;;
    *) return "$status" ;;
  esac
  # This ship holds the lock.
  list="$(marks "$own_ticket")" || list=""
  carried_sha="$(sed -n 's#^pushed/##p' <<<"$list" | head -1)"
  valid_sha "$carried_sha" && { carried "$carried_sha"; return; }
  on_main && return 0
  # Marks of a train whose ship ended without an answer.
  while IFS= read -r line; do [[ "$line" == boarded/* ]] && unmark "$own_ticket" "$line"; done <<<"$list"
  grep -q '^solo/' <<<"$list" && solo=1
  if [[ "$train_on" == 1 && -z "$solo" ]]; then
    holder
    status=$?
    ((status == 0)) && return 0
    ((status == 3)) && return 1
  fi
  out_kv mode alone
  return 0
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    wait) cmd_wait "${2:?sha}" "${3:?branch}" ;;
    drop) cmd_drop ;;
    *) echo "usage: train.sh wait <sha> <branch> | drop" >&2; exit 2 ;;
  esac
fi
