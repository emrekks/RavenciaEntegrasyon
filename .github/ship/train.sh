#!/usr/bin/env bash
# The train of the Ship workflow (.github/workflows/ship.yml): ships that wait in the queue together are validated once, pushed
# to main once and deployed once, instead of one Validate (two when main moved) and one Deploy each.
#   train.sh wait <sha> <branch>   after `queue.sh enter`: waits for this ship's turn (queue.sh), then ships it as the train,
#                                  as a ship a train took along, or alone; writes mode (train | carried | alone) to
#                                  $GITHUB_OUTPUT, and sha (the commit now on main) for a train or a ship taken along. Alone,
#                                  the workflow's next steps merge a moved main, validate and push as before.
# While it waits a ship offers itself (the mark ship-train/<ticket>/want/<sha>/<topic>) and watches two things every
# SHIP_TRAIN_CHECK_SECONDS (60): its own branch Validate (red: it stops, so it never rides in a train; it does not wait for a
# green one, the train validates it) and its marks (pushed/<sha>: a train took it to main; solo/<reason>: a train disbanded,
# it ships alone and is never taken along again).
# The ship that gets the lock takes the other waiting ships along (oldest first, at most SHIP_TRAIN_MAX, 10): those that
# offer themselves, are not alone (solo) and whose branch Validate is green, running or not found yet (red ones are left
# behind). One commit with origin/main and every ship's commit as parents (the tree of merging them in turn, git merge-tree:
# nothing is checked out) goes to codex/train-<time>-<run>-<round> and is validated once. While that runs a ship whose own Validate turns
# red, or that stopped (its offer is gone), is dropped and the train is built again without it. A ship whose commit conflicts
# is dropped and ships alone. A red train drops the ships whose own Validate is red and goes again; when none is red, the
# train disbands. Green: main is pushed once (only when main is its ancestor, never forced) and every ship taken along gets
# pushed/<train sha>; each then prints "pushed (train: ...)" and waits for the Deploy and the live images of that commit
# itself, without another Validate. Main moved outside ship, a lost lock or a failed push disbands the train and stops this
# ship, as without a train; no time for another round (SHIP_TRAIN_DEADLINE) disbands it too. This ship's own conflict with
# main or its own red Validate stops it and releases the others, who wait for the lock again and may go in the next train.
# Paused Validates (21 Dec 2026: ten branch Validates starved the train of runners for an hour): once the train's commit is
# pushed, the branch Validates of the ships aboard that still run are cancelled (SHIP_CANCEL_TOKEN), because the train
# validates their commits. The mark paused/<run id>-<attempt> is made before the cancel, so every script reads that cancelled
# attempt as "paused", never as red. A red train starts them again (a full rerun) and waits for all of them, which finds the
# red ships as before; a ship that goes on alone with main unmoved starts its own again. Nothing reaches main on a paused or
# cancelled run. Only ships that carry the mark pausable/1 are paused (an older script would read the cancel as red), and a run
# with a failed job is not (it is about to say red). SHIP_TRAIN_PAUSE=0 (repository variable) switches the pausing off.
# The time (minutes from this ship's request T; the job ends at 350): a round starts at T+175 at the latest (the deadline),
# because after it one Validate (90), Deploy (60) and the live images (15) still have to fit: 340. A red train that paused
# needs the restarted Validates as well, so it pauses only when this round ends by the deadline (now + 90 <= T+175), and the
# wait for the restarted runs ends at the deadline too: whatever follows (another round, or a ship alone) starts by T+175.
# A later round that starts too late for that (a train rebuilt without a dropped ship) starts the runs paused before again at
# once, beside its own Validate: both end by T+265, so a red one there still leaves Deploy and live their 75 min.
# A ship aboard needs no Validate of its own after the push, only Deploy and live (75), so while it is boarded it waits 95 min
# past its queue time (170 + 95 = 265; 265 + 75 = 340). Its request is not older than the driver's, whose last push is at
# T+175+90 = T+265, so it does not run out of time aboard. A ship that gets the lock after its queue time stops.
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
pause_on="${SHIP_TRAIN_PAUSE:-1}"
round_seconds="$((${SHIP_VALIDATE_BUDGET_MINUTES:-90} * 60))"
boarded_extra_seconds="$((${SHIP_BOARDED_EXTRA_MINUTES:-95} * 60))"
queue_extra_seconds=0
# Set by holder for each round: a paused Validate would no longer have the time to run again after it (see "The time" above).
round_late=""

# This ship (names no queue.sh function uses for a local: its wait calls queue_wait_hook from inside).
ship_sha="" ship_branch="" own_ticket="" main_sha=""
solo="" said_solo="" carried_sha="" own_green="" hook_last=0
# The ships taken along, by index: ticket, commit, branch, boarded (marked), dropped.
m_ticket=() m_sha=() m_branch=() m_boarded=() m_pausable=() included=()
names="" train_branch="" train_vid=""
# Validate runs already found (key "<sha> <branch>") and final states.
declare -A vrun=() vfinal=()
# Paused Validate attempts ("<run id>-<attempt>") and how often a rerun of each was asked for.
declare -A vpaused=() vresume=()

reason_text() {
  case "$1" in
    conflict) echo "merging it conflicts" ;;
    validate) echo "the train failed Validate" ;;
    red-branch) echo "its own Validate is red" ;;
    branch-moved) echo "its branch moved" ;;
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

# note_paused <marks>: remembers the paused attempts in a list of marks (either form marks prints).
note_paused() {
  local name
  while IFS= read -r name; do [[ -n "$name" ]] && vpaused[$name]=1; done \
    < <(sed -nE 's#^([0-9-]+/)?paused/([0-9]+-[0-9]+)$#\2#p' <<<"$1")
  return 0
}
# is_paused <run id>-<attempt>: 0 when a train paused that attempt, 1 when not, 2 when the marks could not be read.
is_paused() {
  local all
  [[ -n "${vpaused[$1]:-}" ]] && return 0
  all="$(marks)" || return 2
  note_paused "$all"
  [[ -n "${vpaused[$1]:-}" ]]
}

# validate_state <sha> <branch>: sets vstate to green, red, running, paused (a train cancelled it) or missing (no Validate run
# found yet), and vattempt to "<run id>-<attempt>"; status 1 without an answer (vstate unknown). Called directly, never in
# $(...), so the runs it found and the final states are kept.
vstate="" vattempt=""
validate_state() {
  local key="$1 $2" id line status conclusion attempt
  vstate=unknown vattempt=""
  [[ -n "${vfinal[$key]:-}" ]] && { vstate="${vfinal[$key]}"; return 0; }
  id="${vrun[$key]:-}"
  if [[ -z "$id" ]]; then
    id="$(validate_run_id "$1" "$2")" || { vstate=missing; return 0; }
    vrun[$key]="$id"
  fi
  line="$(run_state "$id")" || return 1
  read -r status conclusion attempt <<<"$line"
  vattempt="$id-$attempt"
  if [[ "$status" != completed ]]; then vstate=running; return 0; fi
  if [[ "$conclusion" == cancelled ]]; then
    is_paused "$vattempt"
    case $? in
      0) vstate=paused; return 0 ;;
      2) return 1 ;;
    esac
  fi
  if [[ "$conclusion" == success ]]; then vfinal[$key]=green; else vfinal[$key]=red; fi
  vstate="${vfinal[$key]}"
}

has_failed_job() { [[ -n "$(failed_jobs "$1")" ]]; }

# pause_validate <sha> <branch> <ticket>: cancels a branch Validate that still runs, because the train validates that commit.
# The mark comes first; without it nothing is cancelled.
pause_validate() {
  [[ "$pause_on" == 1 && -n "${SHIP_CANCEL_TOKEN:-}" ]] || return 0
  [[ -z "$round_late" ]] || return 0
  validate_state "$1" "$2" || return 0
  [[ "$vstate" == running && -z "${vpaused[$vattempt]:-}" ]] || return 0
  has_failed_job "${vattempt%-*}" && return 0
  mark "$3" "paused/$vattempt" || return 0
  vpaused[$vattempt]=1
  if GH_TOKEN="$SHIP_CANCEL_TOKEN" ship_api -X POST "repos/$(ship_repo)/actions/runs/${vattempt%-*}/cancel" >/dev/null 2>&1; then
    echo "train: the branch Validate of $2 paused (run ${vattempt%-*}); the train validates its commit"
  fi
}

# resume_validate <sha> <branch>: right after validate_state said paused, starts that run again in full. 1 when GitHub refused it
# or did not answer, 2 when the branch moved on: a rerun would cancel the newer commit's Validate (one per branch, ci.yml's
# concurrency group), so the old one stays cancelled and its ship is stale.
resume_validate() {
  local tip
  vresume[$vattempt]=$((${vresume[$vattempt]:-0} + 1))
  # Accepted before: GitHub shows the new attempt in a moment.
  [[ "${vresume[$vattempt/ok]:-}" == 1 ]] && return 0
  tip="$(git ls-remote origin "refs/heads/$2" 2>/dev/null)" || return 1
  [[ "${tip%%[[:space:]]*}" == "$1" ]] || return 2
  GH_TOKEN="${SHIP_CANCEL_TOKEN:-}" ship_api -X POST "repos/$(ship_repo)/actions/runs/${vattempt%-*}/rerun" >/dev/null 2>&1 || return 1
  vresume[$vattempt/ok]=1
  echo "train: the branch Validate of $2 started again (run ${vattempt%-*})"
}

# adopt_cancelled: this commit is its branch's tip and its Validate was cancelled before this ship began (a train that then
# stopped, or a hand): it counts as paused, so the train validates the commit or this ship starts that run again.
adopt_cancelled() {
  local id line
  [[ -n "${SHIP_CANCEL_TOKEN:-}" ]] || return 0
  id="$(validate_run_id "$ship_sha" "$ship_branch")" || return 0
  line="$(run_state "$id")" || return 0
  [[ "$line" == "completed cancelled "* ]] || return 0
  mark "$own_ticket" "paused/$id-${line##* }" && vpaused["$id-${line##* }"]=1
  return 0
}

say_moved() { say "not pushed: $ship_branch moved while shipping; ship again"; }

# settle_own: before this ship goes on alone. With main unmoved the next steps wait for the branch's own Validate, so a paused
# one is started again first (a cancel takes a moment to end the run). With main moved the merge gets a Validate of its own.
settle_own() {
  local n status
  git merge-base --is-ancestor origin/main "$ship_sha" 2>/dev/null || return 0
  for ((n = 0; n < ${SHIP_VALIDATE_WAIT_TRIES:-180}; n++)); do
    if validate_state "$ship_sha" "$ship_branch"; then
      case "$vstate" in
        paused)
          status=0
          resume_validate "$ship_sha" "$ship_branch" || status=$?
          if ((status == 2)); then say_moved; return 1; fi
          if ((status == 1 && ${vresume[$vattempt]} >= 5)); then break; fi
          ;;
        # The paused attempt still ends; any other one is the workflow's next step to wait for.
        running) [[ -n "${vpaused[$vattempt]:-}" ]] || return 0 ;;
        *) return 0 ;;
      esac
    fi
    sleep "$train_poll"
  done
  say "not pushed: the paused Validate of $ship_branch could not be started again; ship again"
  return 1
}

# Called by queue.sh's wait on every pass (it looks every SHIP_TRAIN_CHECK_SECONDS): 11 when a train took this ship to main,
# 10 when its own Validate is red.
queue_wait_hook() {
  local now list line
  now="$(date +%s)"
  ((now - hook_last >= check_every)) || return 0
  hook_last="$now"
  if [[ "$train_on" == 1 ]] && list="$(marks "$own_ticket")"; then
    line="$(grep -m1 '^pushed/' <<<"$list")"
    if valid_sha "${line#pushed/}"; then carried_sha="${line#pushed/}"; return 11; fi
    if grep -q '^boarded/' <<<"$list"; then queue_extra_seconds="$boarded_extra_seconds"; else queue_extra_seconds=0; fi
    line="$(grep -m1 '^solo/' <<<"$list")"
    if [[ -n "$line" && -z "$said_solo" ]]; then
      solo=1 said_solo=1
      say "train disbanded ($(reason_text "${line#solo/}")): shipping alone"
    fi
  fi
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

# release: this ship stops; the ships it took along wait for the lock again and may go in the next train.
release() {
  local i list=""
  for i in "${!m_ticket[@]}"; do
    [[ -n "${m_ticket[$i]}" && -n "${m_boarded[$i]:-}" ]] || continue
    unmark "${m_ticket[$i]}" "boarded/$own_ticket"
    list+=" ${m_branch[$i]}"
  done
  drop_train_branch
  [[ -z "$list" ]] || say "train: released$list (this ship stops; they wait for the lock again)"
}

# The train branch goes when the train ends; a Validate still running on it is cancelled (SHIP_CANCEL_TOKEN, the owner's
# token: the workflow's own may only read Actions), so it holds no runner.
drop_train_branch() {
  [[ -n "$train_branch" ]] || return 0
  if [[ -n "$train_vid" && -n "${SHIP_CANCEL_TOKEN:-}" ]] && [[ -z "$(run_conclusion "$train_vid" 2>/dev/null)" ]]; then
    GH_TOKEN="$SHIP_CANCEL_TOKEN" ship_api -X POST "repos/$(ship_repo)/actions/runs/$train_vid/cancel" >/dev/null 2>&1 \
      && echo "train: validate run $train_vid cancelled"
  fi
  git push -q origin --delete "$train_branch" 2>/dev/null
  train_branch="" train_vid=""
}

# The candidates behind this ship: other live tickets that offer themselves, oldest first.
collect() {
  local all others other line want msha topic
  # The marks before the tickets: every mark seen then has its ticket in the list (a ship takes its ticket first).
  all="$(marks)" || return 1
  note_paused "$all"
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
    if [[ "$vstate" == running ]] && has_failed_job "${vattempt%-*}"; then
      echo "train: codex/$topic left behind: a job of its Validate failed"
      continue
    fi
    m_ticket+=("$other") m_sha+=("$msha") m_branch+=("codex/$topic") m_boarded+=("")
    if grep -qxF "$other/pausable/1" <<<"$all"; then m_pausable+=(1); else m_pausable+=(""); fi
  done <<<"$others"
}

# merge_into <sha>: merges the commit into the train being built (current, tree, parents); 1 on a conflict (files names them).
current="" tree="" parents=() files=""
merge_into() {
  local out
  git merge-base --is-ancestor "$1" "$current" && return 0
  if ! out="$(git merge-tree --write-tree --name-only --no-messages "$current" "$1" 2>/dev/null)"; then
    files="$(sed 1d <<<"$out" | head -20 | tr '\n' ' ')"
    return 1
  fi
  tree="$(head -n 1 <<<"$out")"
  current="$(git commit-tree "$tree" -p "$current" -p "$1" -m "train step")" || return 1
  parents+=(-p "$1")
}

# resume_late <sha> <branch>: right after validate_state, in a round that may pause nothing: a run paused earlier starts again now.
# A refusal is tried again on the next look; a branch that moved on is left to bisect.
resume_late() {
  [[ -n "$round_late" && "$vstate" == paused ]] || return 0
  resume_validate "$1" "$2" || return 0
}

# watch_members: 3 when this ship's own Validate is red, 2 when a ship taken along stopped or turned red (dropped), else 0.
watch_members() {
  local i all changed=""
  if validate_state "$ship_sha" "$ship_branch"; then
    [[ "$vstate" == red ]] && return 3
    resume_late "$ship_sha" "$ship_branch"
  fi
  all="$(marks)" || all="?"
  for i in "${included[@]}"; do
    [[ -n "${m_ticket[$i]}" ]] || continue
    if [[ "$all" != "?" ]] && ! grep -q "^${m_ticket[$i]}/want/" <<<"$all"; then forget_member "$i"; changed=1; continue; fi
    validate_state "${m_sha[$i]}" "${m_branch[$i]}" || continue
    resume_late "${m_sha[$i]}" "${m_branch[$i]}"
    if [[ "$vstate" == red ]]; then drop_member "$i" red-branch "its own Validate is red"; changed=1; fi
  done
  [[ -z "$changed" ]] || return 2
  return 0
}

# watch_train <sha> <branch>: the train's Validate. 0 green, 4 red, 3 this ship's own Validate red, 2 a ship dropped, 1 unknown.
watch_train() {
  local n conclusion last=0 now status find="${SHIP_VALIDATE_FIND_TRIES:-20}" wait="${SHIP_VALIDATE_WAIT_TRIES:-180}" found=0
  for ((n = 0; n < find + wait; n++)); do
    if [[ -z "$train_vid" ]]; then
      if train_vid="$(validate_run_id "$1" "$2")"; then echo "validate run: $train_vid"; found="$n"
      else train_vid=""; ((n >= find)) && { say "validate run not found"; return 1; }; fi
    fi
    if [[ -n "$train_vid" ]] && conclusion="$(run_conclusion "$train_vid")" && [[ -n "$conclusion" ]]; then
      if [[ "$conclusion" == success ]]; then say "validate=0 ($conclusion)"; return 0; fi
      say "validate=1 ($conclusion)"
      failed_jobs "$train_vid"
      return 4
    fi
    ((n - found < wait)) || break
    now="$(date +%s)"
    if ((now - last >= check_every)); then
      last="$now"
      watch_members
      status=$?
      ((status == 0)) || return "$status"
    fi
    sleep "$train_poll"
  done
  say "validate result unknown: no answer from GitHub"
  return 1
}

# member_state <sha> <branch>: validate_state for bisect: a paused run is started again and counts as running (as missing once
# GitHub refused that five times, as stale when its branch moved on); no answer counts as running.
member_state() {
  local status=0
  validate_state "$1" "$2" || { vstate=running; return; }
  [[ "$vstate" == paused ]] || return 0
  resume_validate "$1" "$2" || status=$?
  if ((status == 2)); then vstate=stale
  elif ((status == 0 || ${vresume[$vattempt]} < 5)); then vstate=running
  else vstate=missing; fi
}

# bisect: after a red train, starts the paused branch Validates of its ships again and waits for all of them (so the next round
# holds only ships that are green by themselves), at most until the train's deadline. 0 when ships whose own Validate is red
# (or whose branch moved on) were dropped, 3 when this ship's own is red, 4 when its branch moved on, 1 when none is.
bisect() {
  local i n pending dropped=""
  for ((n = 0; n < ${SHIP_VALIDATE_WAIT_TRIES:-180}; n++)); do
    pending=""
    member_state "$ship_sha" "$ship_branch"
    [[ "$vstate" == red ]] && return 3
    [[ "$vstate" == stale ]] && return 4
    [[ "$vstate" == running ]] && pending=1
    for i in "${included[@]}"; do
      [[ -n "${m_ticket[$i]}" ]] || continue
      member_state "${m_sha[$i]}" "${m_branch[$i]}"
      case "$vstate" in
        red) drop_member "$i" red-branch "its own Validate is red"; dropped=1 ;;
        stale) drop_member "$i" branch-moved "its branch moved"; dropped=1 ;;
        running) pending=1 ;;
      esac
    done
    [[ -z "$pending" ]] && break
    [[ "$train_deadline" =~ ^[0-9]+$ ]] && (($(date +%s) > train_deadline)) && break
    sleep "$train_poll"
  done
  [[ -n "$dropped" ]]
}

# holder: this ship holds the lock and takes the waiting ships along. 0 when the train reached main, 1 when this ship goes on
# alone (nobody to take along, or the train disbanded), 3 when it stops (its own conflict or red Validate, main moved outside
# ship, a lost lock, a failed push).
holder() {
  local i tip train_sha status all round=0
  collect || return 1
  ((${#m_ticket[@]})) || return 1
  while true; do
    if [[ "$train_deadline" =~ ^[0-9]+$ ]] && (($(date +%s) > train_deadline)); then
      if [[ -z "$names" ]]; then echo "train: no time left for a train round; shipping alone"; return 1; fi
      disband no-time "no time for another train round"
      return 1
    fi
    round=$((round + 1)) round_late=""
    if [[ "$train_deadline" =~ ^[0-9]+$ ]] && (($(date +%s) + round_seconds > train_deadline)); then round_late=1; fi
    git fetch -q origin main
    tip="$(git rev-parse origin/main)"
    current="$tip" tree="$(git rev-parse "$tip^{tree}")" parents=() included=()
    if ! merge_into "$ship_sha"; then
      release
      say "not pushed: merge conflict with main (${files% }); merge it on the branch and ship again, or ship with SHIP_LOCAL=1 ship.sh"
      return 3
    fi
    for i in "${!m_ticket[@]}"; do
      [[ -n "${m_ticket[$i]}" ]] || continue
      if ! merge_into "${m_sha[$i]}"; then drop_member "$i" conflict "merging ${m_sha[$i]:0:12} conflicts"; continue; fi
      included+=("$i")
    done
    if ((${#included[@]} == 0 || ${#parents[@]} == 0)); then
      release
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
    if ! git push -q origin "$train_sha:refs/heads/$train_branch"; then
      train_branch=""
      disband stopped "the train branch could not be pushed"
      return 1
    fi
    say "train: sha=$train_sha branch=$train_branch"
    pause_validate "$ship_sha" "$ship_branch" "$own_ticket"
    for i in "${included[@]}"; do
      [[ -z "${m_pausable[$i]}" ]] || pause_validate "${m_sha[$i]}" "${m_branch[$i]}" "${m_ticket[$i]}"
    done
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
        if ((status == 4)); then release; say_moved; return 3; fi
        if ((status == 3)); then release; validate "$ship_sha" "$ship_branch"; return 3; fi
        disband validate "the train failed Validate"
        return 1
        ;;
      *) disband stopped "the train's Validate gave no result"; return 1 ;;
    esac
    # A ship that stopped while its train was validated is not pushed: the train goes again without it.
    if all="$(marks)"; then
      status=0
      for i in "${included[@]}"; do
        grep -q "^${m_ticket[$i]}/want/" <<<"$all" || { forget_member "$i"; status=1; }
      done
      ((status == 0)) || { drop_train_branch; continue; }
    fi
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
    mark "${m_ticket[$i]}" "pushed/$train_sha" || echo "train: ${m_branch[$i]} could not be told (GitHub API); it finds its commit on main"
    unmark "${m_ticket[$i]}" "boarded/$own_ticket"
  done
  drop_train_branch
  say "sha=$train_sha"
  say "pushed (train: $names)"
  out_kv mode train
  out_kv sha "$train_sha"
  return 0
}

cmd_wait() {
  local status list line
  ship_sha="$1" ship_branch="$2"
  if ! valid_sha "$ship_sha" || ! valid_topic "${ship_branch#codex/}"; then say "not pushed: bad sha or branch"; return 1; fi
  read -r own_ticket main_sha < "$ticket_file" || { say "not pushed: no ship ticket"; return 1; }
  adopt_cancelled
  # Before the offer, so a train that sees the offer sees this too: this script knows a paused Validate from a red one.
  if [[ "$train_on" == 1 ]]; then mark "$own_ticket" pausable/1 || echo "train: this ship's own Validate will not be paused (GitHub API)"; fi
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
      validate "$ship_sha" "$ship_branch"
      return 1
      ;;
    11) carried "$carried_sha"; return ;;
    *) return "$status" ;;
  esac
  # This ship holds the lock.
  list="$(marks "$own_ticket")" || list=""
  carried_sha="$(sed -n 's#^pushed/##p' <<<"$list" | head -1)"
  valid_sha "$carried_sha" && { carried "$carried_sha"; return; }
  git fetch -q origin main
  if git merge-base --is-ancestor "$ship_sha" origin/main; then
    say "pushed (main already carries $ship_sha)"
    out_kv mode carried
    out_kv sha "$ship_sha"
    return 0
  fi
  # It got the lock in the extra time of a boarded ship, but no train took it: its own Validate no longer fits (see "The time").
  if [[ "${SHIP_QUEUE_DEADLINE:-}" =~ ^[0-9]+$ ]] && ((queue_extra_seconds > 0 && $(date +%s) > SHIP_QUEUE_DEADLINE)); then
    say "not pushed: the train that held this ship ended and no time is left to ship alone; ship again"
    return 1
  fi
  # Marks of a train whose ship ended without an answer.
  while IFS= read -r line; do [[ "$line" == boarded/* ]] && unmark "$own_ticket" "$line"; done <<<"$list"
  grep -q '^solo/' <<<"$list" && solo=1
  note_paused "$list"
  if [[ "$train_on" == 1 && -z "$solo" ]]; then
    holder
    status=$?
    ((status == 0)) && return 0
    ((status == 3)) && return 1
  fi
  settle_own || return 1
  out_kv mode alone
  return 0
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    wait) cmd_wait "${2:?sha}" "${3:?branch}" ;;
    *) echo "usage: train.sh wait <sha> <branch>" >&2; exit 2 ;;
  esac
fi
