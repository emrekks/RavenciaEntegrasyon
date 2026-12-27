#!/usr/bin/env bash
# .claude/scripts/memory-sync.sh, the SessionStart and Stop hooks that read and push the private memory repository: start prints
# DURUM.md and where the decisions are, or says that nothing could be read; push commits and pushes KARARLAR.md and DURUM.md and
# nothing else; start also warns when this checkout's rules are older than main's; push leaves without a network call when there is nothing to do, and never works in another repository's clone. The
# "private repository" is a bare throwaway one in a temporary folder and gh is a stub: no network, no real clone.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/.claude/scripts/memory-sync.sh"
echo "memory sync"

work="$(cd -- "$(mktemp -d)" && pwd -P)"
trap 'rm -rf -- "$work"' EXIT
# The machine's own git settings (signing, autocrlf, hooks) stay out of it.
export HOME="$work/home" GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL="$work/home/.gitconfig"
mkdir -p "$HOME" "$work/bin"
git config --global user.name test
git config --global user.email test@example.invalid
git config --global init.defaultBranch main
unset CLAUDE_CODE_REMOTE RAVENCIA_OZEL_DIR RAVENCIA_OZEL_TEST_ORIGIN

# git that notes its calls, so a network call shows, and gh that clones the throwaway repository or fails.
real_git="$(command -v git)"
export REAL_GIT="$real_git" CALLS="$work/calls.log" STUB_GH_SOURCE=""
cat >"$work/bin/git" <<'SH'
#!/usr/bin/env bash
echo "git $*" >>"$CALLS"
exec "$REAL_GIT" "$@"
SH
cat >"$work/bin/gh" <<'SH'
#!/usr/bin/env bash
echo "gh $*" >>"$CALLS"
[[ -n "$STUB_GH_SOURCE" && "$1 $2" == "repo clone" ]] || exit 1
"$REAL_GIT" clone -q "$STUB_GH_SOURCE" "$4"
SH
chmod +x "$work/bin/git" "$work/bin/gh"

git init -q --bare "$work/origin.git"
git clone -q "$work/origin.git" "$work/seed" 2>/dev/null
printf '# Durum\n\n- canlı: sürüm bir\n' >"$work/seed/DURUM.md"
printf '# Kararlar\n' >"$work/seed/KARARLAR.md"
printf 'plan\n' >"$work/seed/plan.md"
git -C "$work/seed" add -A
git -C "$work/seed" commit -qm init
git -C "$work/seed" push -q origin main

# This repository: a main checkout and a session's worktree in it.
main="$work/code/main"
git init -q "$main"
git -C "$main" commit -q --allow-empty -m init
tree="$main/.claude/worktrees/topic"
git -C "$main" worktree add -q "$tree" -b topic 2>/dev/null
clone="$main/.local-docs/ravencia-ozel"

run() {
  local mode="$1"; shift
  : >"$CALLS"
  status=0
  out="$(env CLAUDE_PROJECT_DIR="$tree" RAVENCIA_OZEL_TEST_ORIGIN="$accepted" PATH="$work/bin:$PATH" "$@" bash "$script" "$mode" 2>&1 </dev/null)" || status=$?
}
network() { grep -cE ' (fetch|pull|push|clone)( |$)' "$CALLS" || true; }
head_of() { git -C "$1" rev-parse "${2:-HEAD}"; }
# The address as git keeps it (Git Bash turns /tmp/... into C:/...).
accepted="$(git -C "$work/seed" remote get-url origin)"

# No clone anywhere: one plain line, exit 0.
run start
assert_eq "0" "$status" "start without a clone: exit 0"
assert_contains "$out" "could not be read" "and says the memory could not be read"
assert_eq "1" "$(wc -l <<<"$out" | tr -d ' ')" "in one line"
assert_eq "1" "$(grep -c '^gh repo clone emrekks/ravencia-ozel ' "$CALLS")" "after one try to clone it"
assert_eq "" "$(ls -A "$main/.local-docs")" "a failed clone leaves nothing behind"
run start CLAUDE_CODE_REMOTE=true
assert_contains "$out" "could not be read" "in a cloud session the same line"
assert_eq "0" "$(network)" "without a try to clone"
run push
assert_eq "0|" "$status|$out" "push without a clone: silent, exit 0"

# The first start on the owner's computer clones it into the main checkout, seen from a worktree.
run start STUB_GH_SOURCE="$work/origin.git"
assert_eq "0" "$status" "first start: exit 0"
assert_dir "$clone/.git" "the clone is made in the main checkout's .local-docs"
assert_contains "$out" "- canlı: sürüm bir" "DURUM.md is printed"
assert_contains "$out" "main/.local-docs/ravencia-ozel" "the clone's path is named"
assert_contains "$out" "ravencia-ozel/KARARLAR.md: read it before deciding or asking" "the decisions file is pointed to"
assert_contains "$out" "pushed automatically at the end of the turn" "and what happens to a change"
assert_not_contains "$out" "# Kararlar" "KARARLAR.md itself is not printed"
assert_not_contains "$out" "not pushed" "nothing is reported as unpushed"

# A later start brings what another session pushed.
printf '# Durum\n\n- canlı: sürüm iki\n' >"$work/seed/DURUM.md"
git -C "$work/seed" commit -qam two
git -C "$work/seed" push -q origin main
run start
assert_contains "$out" "sürüm iki" "start pulls first"
assert_not_contains "$out" "Not pulled" "and has nothing to excuse"

# Nothing changed: no commit, no network call, no word.
before="$(head_of "$clone")"
run push
assert_eq "0|" "$status|$out" "push with nothing changed: silent, exit 0"
assert_eq "$before" "$(head_of "$clone")" "no commit"
assert_eq "0" "$(network)" "no network call"

# Only the two files go, another session's change stays as it is, staged or not.
printf -- '- yeni karar\n' >>"$clone/KARARLAR.md"
printf 'yarım\n' >>"$clone/plan.md"
printf 'taslak\n' >"$clone/taslak.md"
git -C "$clone" add taslak.md
run push
assert_eq "0|" "$status|$out" "push of a decision: silent, exit 0"
assert_eq "$(head_of "$clone")" "$(head_of "$work/origin.git" main)" "the commit is on the origin's main"
assert_eq "KARARLAR.md" "$(git -C "$clone" show --name-only --format= HEAD)" "it holds only the memory file"
assert_eq "Memory: decisions and state" "$(git -C "$clone" log -1 --format=%s)" "with the fixed message"
assert_eq " M plan.md|A  taslak.md" "$(git -C "$clone" status --porcelain | paste -sd '|' -)" "the other files stay dirty and staged"
run start
assert_contains "$out" "Not pulled, so this may be out of date: the clone has uncommitted changes" "start does not pull over them and says so"
git -C "$clone" rm -q --cached taslak.md
rm "$clone/taslak.md"
git -C "$clone" checkout -q -- plan.md

# The origin moved meanwhile: the commit goes on top of it.
printf 'plan 2\n' >"$work/seed/plan.md"
git -C "$work/seed" pull -q --rebase --autostash
git -C "$work/seed" commit -qam plan
git -C "$work/seed" push -q origin main
printf -- '- iş bitti\n' >>"$clone/DURUM.md"
run push
assert_eq "$(head_of "$clone")" "$(head_of "$work/origin.git" main)" "a moved origin: rebased and pushed"
assert_eq "$(head_of "$work/seed")" "$(head_of "$clone" HEAD~1)" "on top of the other session's commit"
assert_not_contains "$(cat "$CALLS")" "force" "never with force"

# A conflict: the clone comes back to its own commit, no half rebase; the next start reports it.
git -C "$work/seed" pull -q --rebase
printf '# Durum\n\nöteki\n' >"$work/seed/DURUM.md"
git -C "$work/seed" commit -qam other
git -C "$work/seed" push -q origin main
printf '# Durum\n\nbizimki\n' >"$clone/DURUM.md"
run push
assert_eq "0|" "$status|$out" "a conflicting push: silent, exit 0"
assert_eq "main|" "$(git -C "$clone" branch --show-current)|$(git -C "$clone" status --porcelain)" "the clone is back on main, clean"
assert_eq "$(head_of "$work/seed")" "$(head_of "$work/origin.git" main)" "the origin keeps the other commit"
run start
assert_contains "$out" "git pull --rebase failed" "start says that it could not pull"
assert_contains "$out" "holds 1 commit(s) that are not pushed" "and that a commit waits"
git -C "$clone" reset -q --hard origin/main

# An origin that does not answer: the commit stays, the next start reports it, the next push sends it.
printf -- '- karar iki\n' >>"$clone/KARARLAR.md"
mv "$work/origin.git" "$work/away.git"
run push
assert_eq "0|" "$status|$out" "a failed push: silent, exit 0"
assert_eq "Memory: decisions and state" "$(git -C "$clone" log -1 --format=%s)" "the commit is kept"
run start
assert_eq "0" "$status" "start without the origin: exit 0"
assert_contains "$out" "holds 1 commit(s) that are not pushed" "the next start mentions the unpushed commit"
assert_contains "$out" "öteki" "and still prints DURUM.md"
mv "$work/away.git" "$work/origin.git"
run push
assert_eq "$(head_of "$clone")" "$(head_of "$work/origin.git" main)" "the next push sends it"

# Another branch is committed to and never pushed; a deleted memory file is no change to record.
git -C "$clone" switch -qc side
printf -- '- yan dal\n' >>"$clone/DURUM.md"
run push
assert_eq "0" "$(network)" "on another branch nothing is pushed"
assert_eq "side" "$(git -C "$clone" branch --show-current)" "and the branch stays"
git -C "$clone" switch -q main
before="$(head_of "$clone")"
rm "$clone/DURUM.md"
run push
assert_eq "$before" "$(head_of "$clone")" "a deleted DURUM.md is not committed"
git -C "$clone" checkout -q -- DURUM.md

# A long DURUM.md is cut and says so, by lines and by the size a hook's output may have.
git clone -q "$work/origin.git" "$work/long"
for i in $(seq 1 200); do echo "satır $i"; done >"$work/long/DURUM.md"
run start RAVENCIA_OZEL_DIR="$work/long"
assert_contains "$out" $'satır 150\n(DURUM.md is cut here: 150 of 200 lines shown' "start stops at 150 lines and says so"
wide="$(printf 'ş%.0s' $(seq 1 300))"
for i in $(seq 1 40); do echo "$i $wide"; done >"$work/long/DURUM.md"
run start RAVENCIA_OZEL_DIR="$work/long"
assert_contains "$out" "of 40 lines shown" "and before 10,000 characters"
if ((${#out} < 10000)); then pass "the whole output fits a hook's limit"; else fail "the output has ${#out} characters"; fi

# The rules of this checkout against main's. The public repository gets an origin, and the session's checkout is $public.
git init -q --bare "$work/public.git"
git clone -q "$work/public.git" "$work/writer" 2>/dev/null
mkdir -p "$work/writer/.claude/scripts"
printf 'rules 1\n' >"$work/writer/CLAUDE.md"
printf '{}\n' >"$work/writer/.claude/settings.json"
printf 'x\n' >"$work/writer/.claude/scripts/memory-sync.sh"
printf 'code 1\n' >"$work/writer/code.txt"
publish() { git -C "$work/writer" add -A && git -C "$work/writer" commit -qm "$1" && git -C "$work/writer" push -q origin main; }
publish rules
public="$work/public"
git clone -q "$work/public.git" "$public"
git -C "$public" checkout -q --detach
git -C "$public" worktree add -q "$work/session" -b session 2>/dev/null
start_in() { local dir="$1"; shift; run start RAVENCIA_OZEL_DIR="$clone" CLAUDE_PROJECT_DIR="$dir" "$@"; }
warning="its rules and hooks are older than main's"

start_in "$public"
assert_not_contains "$out" "$warning" "an up-to-date checkout: no warning"
printf 'code 2\n' >"$work/writer/code.txt"
publish code
start_in "$public"
assert_not_contains "$out" "$warning" "behind, with the same rules: no warning"
printf 'rules 2\n' >"$work/writer/CLAUDE.md"
publish "rules 2"
before="$(head_of "$public")"
start_in "$public" CLAUDE_CODE_REMOTE=true
assert_not_contains "$out" "$warning" "a cloud session: no warning"
assert_eq "0" "$(grep -c -- "-C $public " "$CALLS" || true)" "and this repository is not even asked"
start_in "$public"
assert_eq "0" "$status" "older rules: exit 0"
assert_eq "This checkout is 2 commit(s) behind origin/main and $warning: before working read the current rules with: git show origin/main:CLAUDE.md" \
  "$(head -n 1 <<<"$out")" "older rules are the first line, with the count"
assert_contains "$(sed -n 2p <<<"$out")" "/public\" checkout --detach origin/main" "the second names the main checkout and the command"
assert_contains "$out" "--- DURUM.md ---" "DURUM.md still follows"
assert_eq "$before" "$(head_of "$public")" "the hook itself moves nothing"
start_in "$work/session"
assert_contains "$out" "This checkout is 2 commit(s) behind" "a worktree without commits of its own is told too"
assert_contains "$out" "/public\" checkout --detach" "with the main checkout's path, not its own"
start_in "$public" RAVENCIA_OZEL_DIR="$work/none"
assert_contains "$out" "$warning" "the warning comes without a private clone too"
assert_contains "$out" "could not be read" "next to the line about the memory"
run push RAVENCIA_OZEL_DIR="$clone" CLAUDE_PROJECT_DIR="$public"
assert_eq "|0" "$out|$(network)" "push neither warns nor fetches"
long_state="$work/long/DURUM.md"
for i in $(seq 1 40); do echo "$i $wide"; done >"$long_state"
start_in "$public" RAVENCIA_OZEL_DIR="$work/long"
if [[ "$out" == *"$warning"* && ${#out} -lt 10000 ]]; then pass "warning and a long DURUM.md fit a hook's limit"; else fail "the output has ${#out} characters"; fi
printf 'own rules\n' >"$work/session/CLAUDE.md"
git -C "$work/session" commit -qam own
start_in "$work/session"
assert_not_contains "$out" "$warning" "a branch with its own rules commit: no warning"
printf 'rules 3\n' >"$work/writer/CLAUDE.md"
publish "rules 3"
mv "$work/public.git" "$work/public-away.git"
start_in "$public"
assert_eq "0" "$status" "this repository's origin does not answer: exit 0"
assert_not_contains "$out" "$warning" "and no warning"
assert_contains "$out" "--- DURUM.md ---" "DURUM.md is printed all the same"

# A clone of another repository is never read or written.
git -C "$clone" remote set-url origin "$work/other.git"
printf -- '- karar üç\n' >>"$clone/KARARLAR.md"
before="$(head_of "$clone")"
run push
assert_eq "0|" "$status|$out" "push in another repository's clone: silent, exit 0"
assert_eq "$before|0" "$(head_of "$clone")|$(network)" "no commit and no network call"
run start
assert_contains "$out" "could not be read" "start does not read it either"
assert_not_contains "$out" "DURUM.md ---" "and prints nothing of it"

finish "memory sync"
