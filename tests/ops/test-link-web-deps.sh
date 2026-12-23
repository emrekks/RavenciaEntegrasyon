#!/usr/bin/env bash
# .claude/scripts/link-web-deps.sh where there is no cygpath (Linux): the worktree's node_modules is a symlink to the main
# checkout's install or to the shared one, git does not see it, and removing the worktree leaves the target alone.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "link-web-deps"
if command -v cygpath >/dev/null 2>&1; then echo "  skipped: Windows links with a junction"; exit 0; fi

work="$(cd -- "$(mktemp -d)" && pwd -P)"
trap 'rm -rf -- "$work"' EXIT
main="$work/main"
web="src/MarketplaceHub.Web"
export RAVENCIA_WEB_DEPS_CACHE="$work/cache" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
# npm: "npm ci" installs the lockfile's one package into the current folder.
mkdir -p "$work/bin" "$main/$web" "$main/.claude/scripts"
printf '#!/usr/bin/env bash\nmkdir -p node_modules/a && echo "{}" > node_modules/a/package.json\n' > "$work/bin/npm"
chmod +x "$work/bin/npm"
export PATH="$work/bin:$PATH"

cp "$repository_root/.claude/scripts/link-web-deps.sh" "$main/.claude/scripts/"
cp "$repository_root/.gitignore" "$main/.gitignore"
echo '{"packages":{"":{},"node_modules/a":{}}}' > "$main/$web/package-lock.json"
echo '{}' > "$main/$web/package.json"
git -C "$main" init -q
git -C "$main" add -A
git -C "$main" -c user.name=t -c user.email=t@example.invalid commit -qm init
(cd "$main/$web" && npm ci)

link() {
  status=0
  (cd "$1" && bash .claude/scripts/link-web-deps.sh) >/dev/null 2>&1 || status=$?
}

git -C "$main" worktree add -q --detach "$work/one"
link "$work/one"
assert_eq 0 "$status" "same lockfile as the main checkout: exit 0"
assert_eq "$main/$web/node_modules" "$(readlink "$work/one/$web/node_modules")" "node_modules is a symlink to the main checkout's"
assert_eq "" "$(git -C "$work/one" status --porcelain)" "git does not list the link"
link "$work/one"
assert_eq 0 "$status" "a second run: exit 0"
assert_eq 1 "$(grep -c '/node_modules$' "$main/.git/info/exclude")" "and one exclude line only"
status=0
git -C "$main" worktree remove "$work/one" || status=$?
assert_eq 0 "$status" "git worktree remove accepts the linked worktree"
assert_eq "{}" "$(cat "$main/$web/node_modules/a/package.json")" "and leaves the main checkout's install alone"

rm -rf -- "$main/$web/node_modules"
git -C "$main" worktree add -q --detach "$work/two"
link "$work/two"
hash="$(sha256sum "$main/$web/package-lock.json" | cut -c1-16)"
assert_eq 0 "$status" "no install in the main checkout: exit 0"
assert_eq "$work/cache/$hash/node_modules" "$(readlink "$work/two/$web/node_modules")" "the shared install is made and linked"
git -C "$main" worktree remove "$work/two"
assert_eq "{}" "$(cat "$work/cache/$hash/node_modules/a/package.json")" "and outlives the worktree"

finish "test-link-web-deps"
