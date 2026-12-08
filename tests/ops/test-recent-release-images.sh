#!/usr/bin/env bash
# Audit OPS-007: lib.sh recent_release_images names the images of the last N distinct releases of releases.tsv, so
# fast-deploy.sh keeps N-2. A malformed line or a revision listed twice must not take a slot from an older release.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "recent release images"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
release_log="$work/releases.tsv"

line() { printf '2026-12-0%sT00:00:00Z\t%s\t%s\tmarketplacehub-app:manual-%s\tmarketplacehub-edge:manual-%s\n' "$1" "$2" "$3" "$3" "$3"; }
images() { recent_release_images "$@" | tr '\n' ' '; }

assert_eq "" "$(images)" "no log: nothing"
: > "$release_log"
assert_eq "" "$(images)" "an empty log: nothing"

{ line 1 deploy aaa; line 2 deploy bbb; } > "$release_log"
assert_eq "marketplacehub-app:manual-bbb marketplacehub-edge:manual-bbb marketplacehub-app:manual-aaa marketplacehub-edge:manual-aaa " "$(images)" "fewer than three releases: all of them, newest first"

{ line 1 deploy aaa; line 2 deploy bbb; line 3 deploy-web ccc; line 4 deploy ddd; } > "$release_log"
assert_eq "ddd ccc bbb" "$(images | grep -o 'app:manual-[a-z]*' | sed 's/app:manual-//' | tr '\n' ' ' | sed 's/ $//')" "the last three of four releases"

{ line 1 deploy aaa; line 2 deploy bbb; line 3 deploy ccc; printf 'broken line without tabs\n'; printf 'a\tb\tc\n'; } > "$release_log"
assert_eq "ccc bbb aaa" "$(images | grep -o 'app:manual-[a-z]*' | sed 's/app:manual-//' | tr '\n' ' ' | sed 's/ $//')" "malformed lines do not take a slot"

{ line 1 deploy aaa; line 2 deploy bbb; line 3 deploy ccc; line 4 rollback bbb; line 5 deploy ccc; } > "$release_log"
assert_eq "ccc bbb aaa" "$(images | grep -o 'app:manual-[a-z]*' | sed 's/app:manual-//' | tr '\n' ' ' | sed 's/ $//')" "a revision listed again counts once"

finish "recent release images"
